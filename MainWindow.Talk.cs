using System.Threading.Channels;

namespace SharpAgent;

public partial class MainWindow
{
    const double TalkThinkingScale = 0.68, TalkListeningScale = 0.82, TalkDockedScale = 0.72;
    sealed record TalkInput(string Text, IReadOnlyList<Attachment> Attachments, bool Typed, ReplyLanguage? Language = null, float[]? Samples = null,
        bool Announcement = false, Func<bool>? StillRelevant = null, string? TaskText = null, int MicrophoneVersion = 0,
        bool SpokenAnswer = false, bool ImproveDictation = false, ServerConversation.VoicePreparation? VoiceDraft = null);

    sealed class TalkTaskStatus
    {
        internal readonly Dictionary<string, List<ChatPresentation.PlanItem>> PendingPlans = [];
        internal readonly long Started = Environment.TickCount64;
        internal bool WaitingAnnounced;
        internal string? Step, Report, Failure;
    }

    sealed class TalkSession(ReplyLanguage fallbackLanguage)
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly Channel<TalkInput> Input = Channel.CreateBounded<TalkInput>(new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.Wait });
        internal readonly LinkedList<TalkInput> Announcements = [];
        internal readonly Queue<SharpServer.VoiceExchange> Recent = [];
        internal ServerConversation? RecentChat;
        internal (ServerConversation Agent, TalkTaskStatus Task)? LatestTask;
        internal bool PlaybackStarted;
        internal ReplyLanguage SpokenLanguage = fallbackLanguage;
        internal TalkInput? UnhandledDraft;
        internal Action? RetryAction;
        internal volatile CancellationTokenSource? Turn;
        internal CancellationTokenSource? Playback;
        internal TaskCompletionSource MicrophoneChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int MicrophoneVersion;
        internal bool MicrophoneMuted, SpeakerMuted, Recognizing;
        internal TalkAudio? Capture;
        internal readonly LanguageDetector.Conversation Language = new(fallbackLanguage);
    }

    readonly Dictionary<ServerConversation, Queue<TalkInput>> _talkTasks = [];
    readonly DispatcherTimer _talkTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    TalkSession? _talk;
    VoiceRecorder? _talkRecorder;
    CancellationTokenSource? _voiceInstall;
    bool _talkClosing, _talkDocked;
    double _talkScaleTarget = 1;

    void ShowVoicePackageStatus()
    {
        if (_voiceInstall != null) return;
        var mode = _settingsVoiceInputMode;
        bool automatic = mode == VoiceRecognitionMode.Auto, ready = VoicePackage.Ready(mode);
        VoicePackageButton.IsEnabled = !ready;
        VoicePackageButton.Content = automatic ? Tr("Скачать GigaAM Multilingual", "Download GigaAM Multilingual")
            : VoicePackage.SpeechReady && !ready ? Tr("Обновить голосовой пакет", "Update voice package")
            : Tr("Скачать голосовой пакет", "Download voice package");
        PreviewVoiceButton.IsEnabled = VoicePackage.SpeechReady;
        var languages = automatic ? "GigaAM Multilingual" : mode == VoiceRecognitionMode.Groq ? Tr("Локальная озвучка", "Local playback")
            : Tr("Русский и английский", "Russian and English");
        int size = VoicePackage.DownloadMb(mode);
        VoicePackageStatus.Text = ready ? Tr($"Пакет установлен · {languages}", $"Installed · {languages}")
            : Tr($"{languages} · загрузка {size} МБ", $"{languages} · {size} MB download");
    }

    async void VoicePackage_Click(object sender, RoutedEventArgs e)
    {
        var mode = _settingsVoiceInputMode;
        if (_voiceInstall != null || VoicePackage.Ready(mode)) return;
        using var install = _voiceInstall = new();
        VoicePackageButton.IsEnabled = false;
        VoicePackageStatus.Text = Tr("Загрузка…", "Downloading…");
        try
        {
            await VoicePackage.InstallAsync(mode, new Progress<(int Percent, int Attempt)>(status =>
            {
                if (_voiceInstall != install) return;
                var label = Tr($"Загрузка и проверка… {status.Percent}%", $"Downloading and verifying… {status.Percent}%");
                VoicePackageStatus.Text = status.Attempt == 1 ? label : label + Tr($" · попытка {status.Attempt} из {ResumableDownload.Attempts}",
                    $" · attempt {status.Attempt} of {ResumableDownload.Attempts}");
            }), install.Token);
        }
        catch (OperationCanceledException) when (install.IsCancellationRequested) { }
        catch (Exception ex)
        {
            App.LogError(ex);
            ShowToast(Tr("Не удалось установить голосовой пакет: ", "Could not install the voice package: ") + ex.Message, ToastKind.Error);
        }
        finally
        {
            _voiceInstall = null;
            ShowVoicePackageStatus();
        }
    }

    async Task StartTalkAsync()
    {
        if (_talk != null || _talkClosing || VoiceShown || !MicButton.IsEnabled) return;
        var mode = _state.VoiceInputMode;
        bool useGroq = mode == VoiceRecognitionMode.Groq;
        if (useGroq && !RequireGroqVoiceKey()) return;
        if (!VoicePackage.SpeechReady || !(useGroq ? VoicePackage.DetectionReady : VoicePackage.RecognitionReady(mode)))
        {
            ShowToast(Tr("Для разговора нужен локальный голосовой пакет.", "Voice conversation needs the local voice package."),
                ToastKind.Info, Tr("Настройки", "Settings"), () => OpenSettings(VoicePackageButton));
            return;
        }
        var russianVoice = _state.RussianVoice;
        var englishVoice = _state.EnglishVoice;
        var session = _talk = new(mode switch
        {
            VoiceRecognitionMode.Russian => ReplyLanguage.Russian,
            VoiceRecognitionMode.English => ReplyLanguage.English,
            _ => _agent.ReplyLanguageFor(),
        });
        _localPlaybackStop?.Cancel();
        var ct = session.Stop.Token;
        TalkPanel.Visibility = Visibility.Visible;
        UpdateChangesPill();
        UpdateTalkDock(animate: false);
        SetTalkScale(TalkThinkingScale, Tr("Подготовка голоса…", "Preparing voice…"));
        UpdateTalkAudioButtons();
        UpdateComposerButtons();
        try
        {
            await _localPlayback;
            ReleasePlaybackVoice();
            using var engine = await Task.Run(() => new LocalVoice(!useGroq, mode, russianVoice, englishVoice), ct);
            using var vad = await Task.Run(() => LocalVoice.Detector(TalkAudio.EndOfPhraseMs / 1000f), ct);
            var capture = session.Capture = new(vad);
            using var microphone = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var recording = RecordTalkAsync(session, capture, microphone.Token);
            _talkTimer.Start();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    SetTalkListening(session);
                    var pending = session.Input.Reader.WaitToReadAsync(ct).AsTask();
                    if (await Task.WhenAny(pending, recording) == recording) await recording;
                    if (!await pending || !session.Input.Reader.TryRead(out var input)) continue;
                    using var turn = session.Turn = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    session.PlaybackStarted = false;
                    try
                    {
                        if (input.Announcement)
                        {
                            if (input.StillRelevant?.Invoke() == false) continue;
                            if ((session.MicrophoneMuted || capture.IsQuiet) && !session.Input.Reader.TryPeek(out _))
                                await SpeakTalkLineAsync(engine, input.Text, input.Language ?? session.SpokenLanguage, turn.Token, input.SpokenAnswer);
                            else session.Announcements.AddFirst(input);
                            continue;
                        }
                        if (input.Samples is { } samples)
                        {
                            if (session.MicrophoneMuted || input.MicrophoneVersion != session.MicrophoneVersion) continue;
                            SetTalkScale(TalkThinkingScale, Tr("Распознаю речь…", "Transcribing…"));
                            string text;
                            session.Recognizing = true;
                            try
                            {
                                text = !useGroq ? await Task.Run(() => engine.Recognize(samples), turn.Token)
                                    : await _server!.TranscribeAsync(VoiceRecorder.EncodeWave(samples), turn.Token);
                            }
                            catch (Exception ex) when (useGroq && !turn.IsCancellationRequested &&
                                ex is ApiException or HttpRequestException or OperationCanceledException)
                            {
                                bool badKey = ex is ApiException { StatusCode: HttpStatusCode.Unauthorized };
                                ShowToast(ex is ApiException ? ex.Message.Split('\n')[0]
                                    : Tr("Не удалось связаться с сервером. Проверьте подключение и повторите фразу.",
                                        "Could not reach the server. Check your connection and say the phrase again."), ToastKind.Warning,
                                    badKey ? Tr("Указать ключ", "Enter API key") : null, badKey ? ShowVoiceKeySettings : null);
                                continue;
                            }
                            finally { session.Recognizing = false; }
                            if (string.IsNullOrWhiteSpace(text)) continue;
                            input = new(text, [], false, ImproveDictation: _state.ImproveTalkDictation && RedactVoiceText(text) == text);
                        }
                        if (_talk != session) continue;
                        session.UnhandledDraft = input;
                        turn.Token.ThrowIfCancellationRequested();
                        await HandleTalkInputAsync(session, engine, input, turn.Token);
                        session.UnhandledDraft = null;
                    }
                    catch (OperationCanceledException) when (turn.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        if (input is { SpokenAnswer: true } && !session.PlaybackStarted && input.StillRelevant?.Invoke() != false)
                            session.Announcements.AddFirst(input);
                        if (session.UnhandledDraft is { } draft) RestoreTalkDraft(draft);
                        session.UnhandledDraft = null;
                    }
                    finally { session.Turn = null; }
                }
            }
            finally
            {
                microphone.Cancel();
                _talkTimer.Stop();
                TalkWave.Clear();
                _compactChat?.TalkWave.Clear();
                await recording;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (MicrophoneException ex) { ShowMicrophoneProblem(ex); }
        catch (Exception ex)
        {
            App.LogError(ex);
            ShowToast(Tr("Голосовой разговор прерван: ", "Voice conversation stopped: ") + ex.Message, ToastKind.Error);
        }
        finally
        {
            if (_talk == session) EndTalk();
            session.Stop.Dispose();
            _talkClosing = false;
            UpdateComposerButtons();
        }
    }

    async Task RecordTalkAsync(TalkSession session, TalkAudio capture, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var changed = session.MicrophoneChanged.Task.WaitAsync(ct);
                if (session.MicrophoneMuted)
                {
                    await changed;
                    continue;
                }
                int version = session.MicrophoneVersion;
                void Interrupt()
                {
                    if (session.Playback != null && session.Turn is { } speaking)
                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            if (session.MicrophoneVersion == version && session.Turn == speaking) speaking.Cancel();
                        }, DispatcherPriority.Input);
                }
                void Phrase(float[] samples)
                {
                    if (!session.Input.Writer.TryWrite(new("", [], false, Samples: samples, MicrophoneVersion: version)))
                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            if (_talk == session) ShowToast(Tr("Очередь речи заполнена. Повторите последнюю фразу.", "Speech queue is full. Please repeat the last phrase."), ToastKind.Warning);
                        });
                }
                var recorder = _talkRecorder = await Task.Run(() => VoiceRecorder.Start(samples =>
                {
                    if (Volatile.Read(ref session.MicrophoneVersion) == version) capture.Accept(samples, Interrupt, Phrase);
                }), ct);
                try
                {
                    if (await Task.WhenAny(changed, recorder.Completion) == recorder.Completion)
                    {
                        await recorder.Completion;
                        ct.ThrowIfCancellationRequested();
                        throw VoiceRecorder.SilenceProblem();
                    }
                    await changed;
                }
                finally
                {
                    recorder.Cancel();
                    _talkRecorder = null;
                    await recorder.Completion;
                    capture.ResetInput();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    void TalkPanel_Click(object sender, RoutedEventArgs e) => _talk?.Turn?.Cancel();

    void TalkSpeaker_Click(object sender, RoutedEventArgs e)
    {
        if (_talk is not { } session) return;
        session.SpeakerMuted = !session.SpeakerMuted;
        if (session.SpeakerMuted) session.Playback?.Cancel();
        UpdateTalkAudioButtons();
    }

    void TalkMicrophone_Click(object sender, RoutedEventArgs e)
    {
        if (_talk is not { } session) return;
        session.MicrophoneMuted = !session.MicrophoneMuted;
        Interlocked.Increment(ref session.MicrophoneVersion);
        if (session.MicrophoneMuted && session.Recognizing) session.Turn?.Cancel();
        var changed = session.MicrophoneChanged;
        session.MicrophoneChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.SetResult();
        TalkWave.Clear();
        _compactChat?.TalkWave.Clear();
        if (session.Turn == null) SetTalkListening(session);
        UpdateTalkAudioButtons();
    }

    void UpdateTalkAudioButtons()
    {
        var session = _talk;
        bool speakerMuted = session?.SpeakerMuted == true, micMuted = session?.MicrophoneMuted == true;
        var speakerHint = speakerMuted ? Tr("Включить озвучку", "Unmute agent audio") : Tr("Выключить озвучку", "Mute agent audio");
        var micHint = micMuted ? Tr("Включить микрофон", "Unmute microphone") : Tr("Выключить микрофон", "Mute microphone");
        Update(TalkSpeakerButton, speakerMuted, speakerMuted ? "\uE74F" : "\uE995", speakerHint);
        Update(TalkMicrophoneButton, micMuted, micMuted ? "\uEC54" : "\uE720", micHint);
        if (_compactChat is { } compact)
        {
            Update(compact.TalkSpeakerButton, speakerMuted, (string)TalkSpeakerButton.Content, speakerHint);
            Update(compact.TalkMicrophoneButton, micMuted, (string)TalkMicrophoneButton.Content, micHint);
        }
        void Update(ToggleButton button, bool muted, string glyph, string hint)
        {
            button.Visibility = VisibleIf(session != null);
            button.IsChecked = muted;
            button.Content = glyph;
            button.ToolTip = hint;
            AutomationProperties.SetName(button, hint);
        }
    }

    void EndTalk()
    {
        if (_talk is not { } session) return;
        _talk = null;
        _talkClosing = true;
        session.Stop.Cancel();
        session.Input.Writer.TryComplete();
        ClearTalkRetry(session);
        RestoreQueuedTalkDrafts(session, null);
        if (session.UnhandledDraft is { } draft) RestoreTalkDraft(draft);
        session.UnhandledDraft = null;
        TalkPanel.Visibility = Visibility.Collapsed;
        UpdateChangesPill();
        UpdateTalkDock(animate: false);
        UpdateTalkAudioButtons();
        UpdateComposerButtons();
    }

    void OnTalkTick()
    {
        while (_talkRecorder?.Levels.TryDequeue(out var level) == true)
        {
            if (TalkWave.IsThinking || _talk?.MicrophoneMuted != false) continue;
            TalkWave.Push(level);
            _compactChat?.TalkWave.Push(level);
        }
        if (_talk != null)
            foreach (var (agent, run) in _runs)
                if (run.VoicePermission is { } request && !run.VoicePermissionAnnounced && (run.Extra?.Owner ?? agent) == _agent &&
                    (request.AlwaysAsk || TalkInBackground()))
                {
                    run.VoicePermissionAnnounced = true;
                    var action = VoiceDetail(request.Title.TrimEnd('?', '.'), 160);
                    var subject = request.AlwaysAsk ? null : VoiceDetail(request.Subject, 140);
                    var detail = (action == null ? "" : " " + action + ".") + (subject == null ? "" : " " + subject);
                    AnnounceTalkTask(agent, "Мне нужно твоё разрешение." + detail, "I need your permission." + detail,
                        () => ReferenceEquals(run.VoicePermission, request) && !run.Cancellation.IsCancellationRequested);
                }
        if (_talk is { Turn: null, SpeakerMuted: false, Announcements.Count: 0 } talking &&
            CurrentRun is { Question: null, VoicePermission: null } active && !active.Voice.WaitingAnnounced &&
            Environment.TickCount64 - active.Voice.Started >= 15_000 && (talking.MicrophoneMuted || talking.Capture?.IsQuiet == true))
        {
            active.Voice.WaitingAnnounced = true;
            AnnounceTalkTask(_agent, "Я ещё работаю над задачей.", "I’m still working on it.", () => CurrentRun == active);
        }
        if (_talk is { Turn: null, Announcements.First: { } announcement } session &&
            (session.MicrophoneMuted || session.Capture?.IsQuiet == true) &&
            !session.Input.Reader.TryPeek(out _) && session.Input.Writer.TryWrite(announcement.Value))
            session.Announcements.RemoveFirst();
    }

    void SetTalkListening(TalkSession session) => SetTalkScale(TalkListeningScale, session.MicrophoneMuted
        ? Tr("Микрофон выключен", "Microphone muted") : Tr("Слушаю…", "Listening…"));

    void SetTalkScale(double target, string status)
    {
        var compact = _compactChat;
        TalkWave.IsThinking = target == TalkThinkingScale;
        AutomationProperties.SetItemStatus(TalkPanel, status);
        if (compact != null)
        {
            compact.TalkWave.IsThinking = TalkWave.IsThinking;
            AutomationProperties.SetItemStatus(compact.TalkPanel, status);
        }
        if (Math.Abs(_talkScaleTarget - target) < 0.012) return;
        _talkScaleTarget = target;
        Animate(TalkScale);
        if (compact != null) Animate(compact.TalkScale);
        void Animate(ScaleTransform scale)
        {
            AnimateTalkTransform(scale, ScaleTransform.ScaleXProperty, target, Theme.AnimationsEnabled);
            AnimateTalkTransform(scale, ScaleTransform.ScaleYProperty, target, Theme.AnimationsEnabled);
        }
    }

    void ComposerHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) UpdateTalkDock(animate: false);
    }

    void UpdateTalkDock(bool animate = true)
    {
        double remaining = ChatScroll.ScrollableHeight - ChatScroll.VerticalOffset;
        bool docked = IsShown(TalkPanel) && (!IsShown(ChatPanel) || !_autoScroll && remaining >= (_talkDocked ? 130 : 150));
        if (animate && docked == _talkDocked) return;
        _talkDocked = docked;
        double scale = docked ? TalkDockedScale : 1;
        double offset = docked ? Math.Max(0, (ComposerHost.ActualWidth - TalkPanel.Width * scale) / 2 - ComposerPanel.Margin.Right) : 0;
        animate &= Theme.AnimationsEnabled;
        AnimateTalkTransform(TalkDockScale, ScaleTransform.ScaleXProperty, scale, animate);
        AnimateTalkTransform(TalkDockScale, ScaleTransform.ScaleYProperty, scale, animate);
        AnimateTalkTransform(TalkDockOffset, TranslateTransform.XProperty, offset, animate);
        AnimateTalkTransform(ScrollDownTalkOffset, TranslateTransform.YProperty,
            docked ? TalkPanel.Height + TalkPanel.Margin.Bottom : 0, animate);
    }

    static void AnimateTalkTransform(Animatable transform, DependencyProperty property, double target, bool animate)
    {
        double current = (double)transform.GetValue(property);
        transform.BeginAnimation(property, null);
        transform.SetValue(property, target);
        if (animate && current != target)
            transform.BeginAnimation(property, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(280))
                { DecelerationRatio = 0.8, FillBehavior = FillBehavior.Stop });
    }

    void RestoreTalkDraft(TalkInput input)
    {
        if (input.Announcement || input.Samples != null) return;
        if (input.Text.Length > 0)
            ComposerDraft = ComposerDraft.Length == 0 ? input.Text : input.Text + "\n\n" + ComposerDraft;
        if (input.Attachments.Count == 0) return;
        _pendingAttachments.InsertRange(0, input.Attachments);
        RenderPendingAttachments();
    }

    void RestoreQueuedTalkDrafts(TalkSession? session, Queue<TalkInput>? tasks)
    {
        var pending = new Stack<TalkInput>();
        if (tasks != null)
            foreach (var task in tasks) pending.Push(task);
        if (session != null)
            while (session.Input.Reader.TryRead(out var input)) pending.Push(input);
        foreach (var input in pending) RestoreTalkDraft(input);
    }

    string? VoiceDetail(string? text, int? limit = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var safe = string.Join("\n", RedactVoiceText(text).ReplaceLineEndings("\n").Split('\n').Select(line => limit == null ? line : line.Trim())
            .Where(line => (limit == null || line.Length > 0) &&
                !Regex.IsMatch(line, @"(?i)(?:\[redacted\]|\.env\b|\bauth[\\/]|https?://[^\s/]+@|\b(?:authorization|bearer|password|passwd|token|secret|api[_ -]?key|private[_ -]?key)\b)"))).Trim();
        return safe.Length == 0 ? null : limit is { } max ? ChatPresentation.Clip(safe, max) : safe;
    }

    string RedactVoiceText(string text)
    {
        var redacted = LocalResearchEngine.Redact(text);
        foreach (var provider in Enum.GetValues<AgentProvider>())
            if (_config.ApiKeyFor(provider) is { } key) redacted = redacted.Replace(key, "[redacted]", StringComparison.Ordinal);
        return redacted;
    }

    void UpdateTalkPlan(ServerConversation agent, TalkTaskStatus task, List<ChatPresentation.PlanItem> items)
    {
        var step = items.FirstOrDefault(item => item.Status == "in_progress").Step ?? items.FirstOrDefault(item => !item.Done).Step;
        var previous = task.Step;
        task.Step = VoiceDetail(step, 250);
        if (previous != null && task.Step is { } next && next != previous)
            AnnounceTalkTask(agent, $"Следующий шаг плана. {next}", $"Next step in the plan. {next}");
    }

    void FinishTalkTask(ServerConversation agent, TalkTaskStatus task, bool cancelled)
    {
        if (cancelled) return;
        if (_talk is { } session && agent == _agent) session.LatestTask = (agent, task);
        if (task.Failure != null) AnnounceTalkTask(agent, "Задача прервалась. Подробности в чате.", "The task was interrupted. See the chat for details.");
        else AnnounceTalkTask(agent, "Агент закончил работу. Итог в чате.", "The agent has finished. See the chat for the result.", answer: task.Report);
    }

    bool TalkInBackground() => !ActiveChatWindow.IsVisible || ActiveChatWindow.WindowState == WindowState.Minimized ||
        !Application.Current.Windows.OfType<Window>().Any(window => window.IsActive);

    void AnnounceTalkTask(ServerConversation agent, string russian, string english, Func<bool>? stillRelevant = null, string? answer = null)
    {
        var extra = _runs.GetValueOrDefault(agent)?.Extra;
        if ((extra?.Owner ?? agent) != _agent || _talk is not { } session) return;
        var language = answer == null ? session.SpokenLanguage : agent.ReplyLanguageFor(answer);
        var text = answer ?? (language == ReplyLanguage.Russian ? russian : english);
        if (extra != null)
            text = (language == ReplyLanguage.Russian ? "Дополнительная задача. " : "Additional task. ") + extra.Title + ". " + text;
        var input = new TalkInput(text, [], false, language, Announcement: true, StillRelevant: stillRelevant, SpokenAnswer: answer != null);
        if (session.Announcements.Count >= 16) session.Announcements.RemoveLast();
        if (stillRelevant == null) session.Announcements.AddLast(input);
        else session.Announcements.AddFirst(input);
    }

    async Task HandleTalkInputAsync(TalkSession session, LocalVoice engine, TalkInput input, CancellationToken ct)
    {
        ClearTalkRetry(session);
        var language = session.SpokenLanguage = session.Language.Resolve(input.Text, input.Typed);
        if (input.Typed || input.Attachments.Count != 0 || _server is not { } server)
        {
            QueueTalkTask(input);
            session.UnhandledDraft = null;
            return;
        }
        var owner = _agent;
        if (session.RecentChat != owner)
        {
            session.RecentChat = owner;
            session.Recent.Clear();
        }
        var active = CurrentRun;
        var recent = session.Recent.ToArray();
        var context = recent;
        if (owner.RecentVoiceContext is { } past)
            context = [new(VoiceDetail(past.User, 350) ?? "", VoiceDetail(past.Assistant, 350) ?? ""), .. recent.TakeLast(2)];
        var classification = server.LiveVoiceAsync(input.Text, active != null, input.ImproveDictation, context, ct);
        SetTalkScale(TalkThinkingScale, Tr("Слушаю запрос…", "Processing speech…"));
        if (await Task.WhenAny(classification, Task.Delay(900, ct)) != classification && !ct.IsCancellationRequested)
            await SpeakTalkCueAsync(session, engine, language == ReplyLanguage.Russian ? "Ага, секунду." : "One moment.", language, ct);
        var turn = await classification;
        ct.ThrowIfCancellationRequested();
        if (_talk != session || _agent != owner) return;
        if (session.MicrophoneMuted)
        {
            RestoreTalkDraft(input);
            session.UnhandledDraft = null;
            return;
        }
        var spoken = turn.Reply;
        switch (turn.Intent)
        {
            case "status":
                spoken = TalkStatus(session, owner, language);
                break;
            case "pause":
                if (string.IsNullOrWhiteSpace(spoken)) spoken = language == ReplyLanguage.Russian ? "Хорошо, я слушаю." : "Sure, I’m listening.";
                break;
            case "social" or "clarify":
                if (turn.Intent == "social" && string.Equals(spoken?.TrimEnd('.', '!', '?', '…'),
                    input.Text.Trim().TrimEnd('.', '!', '?', '…'), StringComparison.OrdinalIgnoreCase))
                    spoken = language == ReplyLanguage.Russian ? "Я на связи. Слушаю тебя." : "I’m here and listening.";
                break;
            case "new_task":
                var newContext = context.Length == 0 ? null : JsonSerializer.Serialize(context);
                session.Recent.Clear();
                QueueTalkTask(input with { VoiceDraft = new(turn.Edited, newContext) }, separate: active != null);
                session.UnhandledDraft = null;
                return;
            default:
                if (ReferenceEquals(active, CurrentRun) && active?.AnswerQuestion?.Invoke(VoiceHandoff(input.Text, turn.Edited)) == true)
                    spoken = language == ReplyLanguage.Russian ? "Принял ответ." : "Got your answer.";
                else if (turn.Intent == "steer" || (turn.Intent == "agent" && active != null))
                {
                    if (ReferenceEquals(active, CurrentRun) && active != null)
                    {
                        _ = DeliverVoiceGuidanceAsync(session, owner, active, VoiceHandoff(input.Text, turn.Edited));
                        spoken = language == ReplyLanguage.Russian ? "Передаю уточнение." : "Passing that clarification along.";
                    }
                    else
                    {
                        RestoreTalkDraft(input);
                        spoken = language == ReplyLanguage.Russian ? "Задача уже завершилась. Уточнение сохранено в поле ввода." : "The task has finished. Your clarification is saved in the composer.";
                    }
                }
                else if (turn.Intent.Length == 0 && CurrentRun != null)
                {
                    RestoreTalkDraft(input);
                    spoken = language == ReplyLanguage.Russian ? "Не удалось определить намерение. Фраза сохранена в поле ввода." : "I couldn’t determine the intent. Your phrase is saved in the composer.";
                }
                else
                {
                    var liveContext = context.Length == 0 ? null : JsonSerializer.Serialize(context);
                    session.Recent.Clear();
                    QueueTalkTask(turn.Intent.Length == 0 ? input : input with { VoiceDraft = new(turn.Edited, liveContext) });
                    return;
                }
                break;
        }
        session.UnhandledDraft = null;
        if (string.IsNullOrWhiteSpace(spoken)) return;
        session.Recent.Enqueue(new(ChatPresentation.Clip(turn.Edited ?? input.Text, 350), ChatPresentation.Clip(spoken, 350)));
        if (session.Recent.Count > 3) session.Recent.Dequeue();
        await SpeakTalkLineAsync(engine, spoken, language, ct);
    }

    static string VoiceHandoff(string original, string? corrected) => string.IsNullOrWhiteSpace(corrected) ? original
        : $"Original transcript: {original}\nPossible correction: {corrected}";

    string TalkStatus(TalkSession session, ServerConversation owner, ReplyLanguage language)
    {
        string Say(string ru, string en) => language == ReplyLanguage.Russian ? ru : en;
        if (CurrentRun is { } run)
        {
            if (run.Question != null) return Say("Жду ответа на уточнение.", "I’m waiting for your clarification.");
            if (run.VoicePermission != null) return Say("Жду подтверждения действия.", "I’m waiting for your approval.");
            return run.Voice.Step is { } step ? Say("Сейчас выполняется шаг: ", "Current step: ") + step
                : Say("Задача ещё выполняется.", "The task is still running.");
        }
        if (session.LatestTask is { } latest && latest.Agent == owner)
            return latest.Task.Failure != null ? Say("Последняя задача прервалась.", "The last task was interrupted.")
                : Say("Последняя задача завершена. Итог в чате.", "The last task finished. The result is in the chat.");
        return Say("Сейчас нет выполняющейся задачи.", "There is no running task.");
    }

    async Task DeliverVoiceGuidanceAsync(TalkSession session, ServerConversation owner, ChatRun active, string text)
    {
        try
        {
            for (int attempt = 0; attempt < 8 && _talk == session && _runs.GetValueOrDefault(owner) == active; attempt++)
            {
                if (owner.ActiveRunId is { } id)
                {
                    try
                    {
                        await owner.Session.PostAsync($"runs/{id}/steer", new { text }, session.Stop.Token);
                        AnnounceTalkTask(owner, "Уточнение передано.", "I passed on the clarification.");
                        return;
                    }
                    catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Conflict) { }
                }
                await Task.Delay(TimeSpan.FromSeconds(1), session.Stop.Token);
            }
        }
        catch (OperationCanceledException) when (session.Stop.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException or JsonException)
        { App.LogError(ex); }
        if (_talk == session && _agent == owner)
        {
            RestoreTalkDraft(new(text, [], false));
            AnnounceTalkTask(owner, "Не удалось передать уточнение. Оно сохранено в поле ввода.", "I couldn’t pass the clarification. It is saved in the composer.");
        }
    }

    void ClearTalkRetry(TalkSession session)
    {
        if (session.RetryAction is { } retry && ReferenceEquals(_toastAction, retry)) HideToast();
        session.RetryAction = null;
    }

    async Task SpeakTalkLineAsync(LocalVoice engine, string line, ReplyLanguage language, CancellationToken ct, bool spokenAnswer = false)
    {
        if (_talk is not { SpeakerMuted: false } session) return;
        using var stop = session.Playback = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            if (spokenAnswer)
            {
                var preparation = SpokenAnswerAsync(line, stop.Token);
                if (await Task.WhenAny(preparation, Task.Delay(1100, stop.Token)) != preparation && !stop.IsCancellationRequested)
                    await SpeakTalkCueAsync(session, engine, language == ReplyLanguage.Russian ? "Есть результат, сейчас расскажу." : "I have the result. One moment.", language, stop.Token);
                line = await preparation;
            }
            await engine.SpeakAsync(line, language, _state.VoiceSpeed, stop.Token, session.Capture, TalkPlaybackStarted(session, stop.Token));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !ct.IsCancellationRequested) { }
        finally
        {
            session.Playback = null;
            if (_state.DuckOtherApps) _voiceDucking.Stop();
        }
    }

    async Task SpeakTalkCueAsync(TalkSession session, LocalVoice engine, string text, ReplyLanguage language, CancellationToken ct)
    {
        if (session.SpeakerMuted || session.Capture?.IsQuiet != true) return;
        var audio = await engine.SynthesizeAsync(text, language, _state.VoiceSpeed, ct);
        if (!session.SpeakerMuted && session.Capture.IsQuiet)
            await LocalVoice.PlayAsync(audio, ct, session.Capture, null, isCue: true);
    }

    Action TalkPlaybackStarted(TalkSession session, CancellationToken ct) => () =>
    {
        session.PlaybackStarted = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_talk != session || ct.IsCancellationRequested) return;
            if (_state.DuckOtherApps) _voiceDucking.Start();
            SetTalkScale(0.9, Tr("Говорю…", "Speaking…"));
        });
    };

    void QueueTalkTask(TalkInput input, bool separate = false)
    {
        if (separate && _agent.ChatPath != null)
        {
            if (ModelForRequest() is { } model) _ = RunExtraTaskAsync(input, model);
            else RestoreTalkDraft(input);
            return;
        }
        if (!_talkTasks.TryGetValue(_agent, out var tasks)) _talkTasks[_agent] = tasks = new();
        if (tasks.Count >= 16)
        {
            RestoreTalkDraft(input);
            ShowToast(Tr("Очередь задач заполнена. Запрос сохранён в поле ввода.", "Task queue is full. Your request is saved in the composer."), ToastKind.Warning);
            return;
        }
        tasks.Enqueue(input);
        if (_cts != null) ShowToast(Tr("Задача добавлена в очередь", "Task queued"));
        StartQueuedTalkTask();
    }

    void StartQueuedTalkTask()
    {
        if (_cts != null || ChatFileBusy || _agent.CanContinue || !_talkTasks.TryGetValue(_agent, out var tasks)) return;
        var input = tasks.Dequeue();
        if (tasks.Count == 0) _talkTasks.Remove(_agent);
        var text = input.TaskText ?? input.Text;
        if (ModelForRequest() is { } model)
            _ = SubmitTaskAsync(text, input.Attachments, model, fromVoice: true, improveDictation: input.ImproveDictation, voiceDraft: input.VoiceDraft);
        else
        {
            RestoreTalkDraft(input);
            if (tasks.Count > 0) _ = Dispatcher.InvokeAsync(StartQueuedTalkTask);
        }
    }
}
