namespace SharpAgent.Agent;

static class LocalDeveloperTools
{
    public static string? GitExecutable(string root) => (Environment.GetEnvironmentVariable("Path") ?? "").Split(Path.PathSeparator)
        .Select(part => part.Trim().Trim('"')).Where(Path.IsPathFullyQualified).Select(path => Path.Combine(path, "git.exe"))
        .FirstOrDefault(git => File.Exists(git) && !PathHelper.IsInside(PathHelper.FinalPath(git), root));

    public static Task<(int ExitCode, string Output)> GitAsync(string git, string root, IReadOnlyList<string> arguments, int limit,
        CancellationToken ct)
    {
        string[] options = ["--no-pager", "-c", "core.fsmonitor=false", "-c", "core.hooksPath=NUL", "-c", "core.quotePath=false",
            "--literal-pathspecs", "--work-tree=" + root];
        return RunAsync(git, root, [.. options, .. arguments], 4, limit, ct);
    }

    static async Task<(int ExitCode, string Output)> RunAsync(string exe, string root, IReadOnlyList<string> arguments,
        int seconds, int limit, CancellationToken ct)
    {
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in arguments) start.ArgumentList.Add(arg);
        var env = start.Environment;
        foreach (var key in env.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray()) env.Remove(key);
        env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["GIT_CONFIG_GLOBAL"] = "NUL";
        env["GIT_OPTIONAL_LOCKS"] = "0";
        env["GIT_NO_LAZY_FETCH"] = "1";
        env["GIT_ALLOW_PROTOCOL"] = "none";
        env["GIT_TERMINAL_PROMPT"] = "0";
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return (-1, "");
            process.StandardInput.Close();
            using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
            time.CancelAfter(TimeSpan.FromSeconds(seconds));
            var output = ReadOutputAsync(process.StandardOutput, limit, time.Token);
            try
            {
                var error = ReadOutputAsync(process.StandardError, 0, time.Token);
                await Task.WhenAll(process.WaitForExitAsync(time.Token), output, error);
                return (process.ExitCode, output.Result);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException) { }
                ct.ThrowIfCancellationRequested();
                return (-1, "");
            }
        }
        catch (Win32Exception) { return (-1, ""); }
    }

    static async Task<string> ReadOutputAsync(StreamReader reader, int limit, CancellationToken ct)
    {
        var buffer = new char[4096];
        var text = new StringBuilder();
        while (await reader.ReadAsync(buffer.AsMemory(), ct) is > 0 and var read) text.Append(buffer, 0, Math.Min(read, limit - text.Length));
        return text.ToString();
    }
}
