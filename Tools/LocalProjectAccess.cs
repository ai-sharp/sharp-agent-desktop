using static SharpAgent.Tools.PathHelper;

namespace SharpAgent.Tools;

static class LocalProjectAccess
{
    const int MaxFile = 256 << 10;
    static readonly HashSet<string> Excluded = new([".git", ".svn", ".vs", ".sharpagent", AppPaths.ProjectDataDirectory, ".secrets", "secrets", "auth", ".ssh", ".aws", ".codex",
        "node_modules", "bin", "obj", ".npmrc", ".pypirc", ".netrc", "credentials.json", "secrets.json", "id_rsa", "id_ed25519"], StringComparer.OrdinalIgnoreCase);

    internal static string Select(ToolContext context, string path)
    {
        var root = FinalPath(context.Resolve(path));
        if (!Directory.Exists(root) || root.StartsWith(@"\\", StringComparison.Ordinal) || IsProtected(root) || root.Split(Path.DirectorySeparatorChar).Any(Hidden))
            throw new ToolException(Tr("Выберите отдельную локальную папку проекта.", "Choose a dedicated local project folder."));
        return root;
    }

    static bool Hidden(string name) => Excluded.Contains(name) || name.StartsWith(".env", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(name).ToLowerInvariant() is ".pem" or ".pfx" or ".p12" or ".key" or ".kdbx";

    static string Guard(ToolContext context, string root, string path)
    {
        var full = context.Resolve(path);
        if (!IsInside(full, root) || !SamePath(FinalPath(full), full) ||
            Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar).Any(Hidden))
            throw new ToolException("Path is outside the accessible project.");
        if (!SamePath(full, root))
        {
            if (context.IsSecretPath(full)) throw new ToolException("Path is outside the accessible project.");
            context.GuardAppFiles(full, protectContainers: false);
        }
        return full;
    }

    internal static object Read(ToolContext context, string root, string kind, string path, int offset)
    {
        if (offset is < 0 or > MaxFile || Path.IsPathRooted(path) || path.Contains(':')) return new { status = "denied" };
        try
        {
            var full = Guard(context, root, Path.Combine(root, path));
            if (kind == "project_list")
            {
                var entries = new DirectoryInfo(full).EnumerateFileSystemInfos().Where(entry =>
                    !Hidden(entry.Name) && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && Allowed(context, root, entry.FullName))
                    .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).Skip(offset).Take(41).ToArray();
                return new { status = "ok", content = string.Join('\n', entries.Take(40).Select(entry => entry.Name + (entry is DirectoryInfo ? "/" : ""))),
                    next_offset = entries.Length > 40 ? offset + 40 : (int?)null };
            }
            using var file = File.OpenRead(full);
            if (FinalName(file.SafeFileHandle) is not { } target || !SamePath(target, full)) return new { status = "denied" };
            if (file.Length > MaxFile) return new { status = "failed", content = "The file exceeds the 256 KiB text limit." };
            using var reader = new StreamReader(file, new UTF8Encoding(false, true));
            var text = reader.ReadToEnd();
            if (text.Contains('\0')) return new { status = "failed", content = "The file is not text." };
            int start = Math.Min(offset, text.Length), end = Math.Min(start + 12000, text.Length);
            if (start > 0 && start < text.Length && char.IsLowSurrogate(text[start])) start++;
            if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
            return new { status = "ok", content = text[start..end], next_offset = end < text.Length ? end : (int?)null };
        }
        catch (ToolException) { return new { status = "denied" }; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return new { status = "failed", content = "Cannot read this text file or directory." }; }
    }

    internal static async Task<object> ExecuteAsync(ToolContext context, string root, string kind, string path, string text, int seconds,
        Func<ConfirmRequest, CancellationToken, Task<bool>> confirm, CancellationToken ct, Action<ToolOutcome>? completed = null)
    {
        try
        {
            string ResolveRelative(string relative)
            {
                if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Contains('%'))
                    throw new ToolException("Use a path relative to the selected Windows project.");
                return Guard(context, root, Path.Combine(root, relative));
            }
            if (kind == "project_patch")
            {
                foreach (var target in PatchTool.Paths(text)) ResolveRelative(target);
                var scoped = new ToolContext
                {
                    WorkingDirectory = root, SandboxRoot = root, AppFolder = context.AppFolder,
                    InstallationFolder = context.InstallationFolder, LogsFolder = context.LogsFolder, FileAccess = context.FileAccess,
                };
                var outcome = await new ToolRegistry(scoped).ExecuteAsync(PatchTool.Name,
                    new JsonObject { ["patch"] = text }.ToJsonString(),
                    request => confirm(request, ct), ct);
                completed?.Invoke(outcome);
                return Result(outcome.IsError ? "failed" : "ok", outcome.Output);
            }
            if (context.SandboxRoot != null)
                return Result("denied", "Windows commands are disabled in sandbox mode.");
            var directory = ResolveRelative(path);
            if (!Directory.Exists(directory)) return Result("failed", "The Windows working directory does not exist.");
            if (!await confirm(new(Tr("Выполнить команду PowerShell на этом ПК?", "Run this PowerShell command on this PC?"),
                    text, Tr("Выполнить", "Run"), Danger: true,
                    Note: directory + "\n" + Tr("Команда получит права вашей учётной записи Windows.", "The command runs with your Windows account permissions.")) { NeedsUserAction = true }, ct))
                return Result("denied", "The user declined the Windows command.");
            ct.ThrowIfCancellationRequested();
            await context.FileAccess.AcquireExclusiveAsync(ct);
            var commandContext = new ToolContext { WorkingDirectory = ResolveRelative(path), AppFolder = context.AppFolder };
            var output = await ShellTools.RunPowerShellAsync(text, commandContext, ct, seconds is > 0 and <= 120 ? seconds : 60, saveLog: false);
            return Result(ToolRegistry.CommandFailed(output) ? "failed" : "ok", output);
        }
        catch (ToolException ex) { return Result("denied", ex.Message); }
        catch (CommandRestrictedException ex) { return Result("failed", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return Result("failed", "The local Windows operation could not be completed."); }

        static object Result(string status, string content) =>
            new { status, content = string.Concat(LocalResearchEngine.Redact(content).EnumerateRunes().Take(10000)) };
    }

    static bool Allowed(ToolContext context, string root, string path)
    {
        try { Guard(context, root, path); return true; }
        catch (ToolException) { return false; }
    }
}
