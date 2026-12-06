namespace SharpAgent.Core;

sealed class TalkAudio(SherpaOnnx.VoiceActivityDetector vad)
{
    internal const int EndOfPhraseMs = 1500;
    const int Rate = VoiceRecorder.SampleRate, EchoTailMs = 250, QuietDelayMs = EndOfPhraseMs + 200;
    readonly float[] _recent = new float[32 * Rate];
    long _written, _previousEnd;
    long _lastSpeech = Environment.TickCount64;
    long _speechStartedAt, _cueEchoUntil;
    bool _speaking, _awaitingInterruption, _discardingCue;
    Playback? _playback;

    internal bool IsQuiet => Environment.TickCount64 - Volatile.Read(ref _lastSpeech) >= QuietDelayMs;

    sealed record Playback(float[] Samples, long Started, long Stopped = long.MaxValue);

    internal void BeginPlayback(short[] pcm, int rate, bool isCue)
    {
        if (isCue)
        {
            Volatile.Write(ref _cueEchoUntil, long.MaxValue);
            return;
        }
        var reference = new float[(int)((long)pcm.Length * Rate / rate)];
        for (int i = 0; i < reference.Length; i++)
        {
            double source = (double)i * rate / Rate;
            int at = (int)source;
            float fraction = (float)(source - at);
            reference[i] = (pcm[at] * (1 - fraction) + pcm[Math.Min(at + 1, pcm.Length - 1)] * fraction) / 32768f;
        }
        Volatile.Write(ref _playback, new(reference, Environment.TickCount64));
    }

    internal void EndPlayback(bool isCue)
    {
        if (isCue) Volatile.Write(ref _cueEchoUntil, Environment.TickCount64 + EchoTailMs);
        else if (Volatile.Read(ref _playback) is { } playback)
            Volatile.Write(ref _playback, playback with { Stopped = Environment.TickCount64 });
    }

    internal void ResetInput()
    {
        vad.Reset();
        _written = _previousEnd = 0;
        _speaking = _awaitingInterruption = false;
        Volatile.Write(ref _lastSpeech, Environment.TickCount64 - QuietDelayMs);
    }

    internal void Accept(float[] samples, Action speechStarted, Action<float[]> phraseReady)
    {
        long now = Environment.TickCount64;
        if (now < Volatile.Read(ref _cueEchoUntil))
        {
            if (!_discardingCue) ResetInput();
            _discardingCue = true;
            return;
        }
        _discardingCue = false;
        var playback = Volatile.Read(ref _playback);
        bool echoWindow = playback != null && now - EchoTailMs < playback.Stopped;
        if (echoWindow && playback != null)
            RemoveEcho(samples, playback.Samples, (int)((now - playback.Started) * Rate / 1000) - samples.Length);
        foreach (var sample in samples) _recent[_written++ % _recent.Length] = sample;
        vad.AcceptWaveform(samples);
        bool speaking = vad.IsSpeechDetected();
        if (speaking)
        {
            if (!_speaking)
            {
                _speechStartedAt = now;
                _awaitingInterruption = echoWindow;
                if (!echoWindow) speechStarted();
            }
            else if (_awaitingInterruption && now - _speechStartedAt >= 300)
            {
                _awaitingInterruption = false;
                speechStarted();
            }
            if (!_awaitingInterruption) Volatile.Write(ref _lastSpeech, now);
        }
        _speaking = speaking;
        while (!vad.IsEmpty())
        {
            var segment = vad.Front();
            vad.Pop();
            long segmentStart = _written - unchecked((uint)_written - (uint)segment.Start);
            long start = Math.Max(Math.Max(_previousEnd, _written - _recent.Length), segmentStart - Rate / 3);
            long end = Math.Min(_written, segmentStart + segment.Samples.Length);
            if (end <= start) continue;
            if (_awaitingInterruption) { _previousEnd = end; continue; }
            var phrase = new float[end - start];
            for (int i = 0; i < phrase.Length; i++) phrase[i] = _recent[(start + i) % _recent.Length];
            _previousEnd = end;
            phraseReady(phrase);
        }
    }

    internal static void RemoveEcho(float[] samples, float[] reference, int expected)
    {
        const int stride = 12;
        float inputEnergy = 0;
        for (int i = 0; i < samples.Length; i += stride) inputEnergy += samples[i] * samples[i];
        if (inputEnergy < 0.00001f) return;
        int from = Math.Max(-samples.Length / 2, expected - Rate / 4);
        int to = Math.Min(reference.Length - samples.Length / 2, expected + Rate / 20);
        float best = 0.28f, gain = 0;
        int offset = 0;
        for (int lag = from; lag <= to; lag++)
        {
            float cross = 0, energy = 0;
            for (int i = 0; i < samples.Length; i += stride)
            {
                int at = lag + i;
                if ((uint)at >= (uint)reference.Length) continue;
                float value = reference[at];
                cross += samples[i] * value;
                energy += value * value;
            }
            if (energy < 0.00001f) continue;
            float score = cross * cross / (inputEnergy * energy);
            if (score <= best) continue;
            best = score;
            gain = cross / energy;
            offset = lag;
        }
        for (int i = Math.Max(0, -offset); gain != 0 && i < samples.Length && offset + i < reference.Length; i++)
            samples[i] -= reference[offset + i] * gain;
    }
}
