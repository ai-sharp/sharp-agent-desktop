namespace SharpAgent.Agent;

static partial class ProjectFiles
{
    static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".fs", ".vb", ".py", ".js", ".jsx", ".ts", ".tsx", ".mjs", ".java", ".kt", ".go", ".rs",
        ".c", ".cpp", ".cc", ".cxx", ".h", ".hpp", ".swift", ".rb", ".php", ".ps1", ".psm1", ".sql", ".vue", ".svelte", ".xaml",
        ".mts", ".cts", ".cjs", ".scala", ".dart", ".lua", ".zig", ".ktm",
    };
    static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "dist", "build", "target", "vendor", "packages", "__pycache__",
        "coverage", "auth", "history", "temp", "attachments", "publish", "data", "data.migrating",
    };

    public static bool IsSource(string path) => SourceExtensions.Contains(Path.GetExtension(path));

    internal static bool Trackable(string relative) => relative != "." && !Path.IsPathRooted(relative) &&
        !relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]).Any(Skipped);

    static bool Skipped(string name) => SkippedDirectories.Contains(name) || name.StartsWith('.') &&
        name is not (".github" or ".vscode" or ".editorconfig" or ".gitignore" or ".gitattributes" or ".dockerignore");

    public static bool SafeSource(ToolContext context, string root, string relative, out FileInfo file)
    {
        file = null!;
        if (!Trackable(relative) || SensitiveName().IsMatch(Path.GetFileName(relative)))
            return false;
        try
        {
            var path = context.Resolve(Path.Combine(root, relative));
            var canonical = PathHelper.FinalPath(path);
            if (!PathHelper.SamePath(path, canonical) || !PathHelper.IsInside(canonical, root)) return false;
            context.GuardSecrets(canonical);
            file = new FileInfo(canonical);
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or ToolException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    public static IEnumerable<string> Walk(string root, CancellationToken ct)
    {
        Stack<string> pending = new([root]);
        while (pending.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in DirectoryEntries(folder))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || Skipped(entry.Name)) continue;
                if (entry is DirectoryInfo directory) pending.Push(directory.FullName);
                else if (entry is FileInfo && LocalResearchEngine.Supports(entry.Name))
                    yield return Path.GetRelativePath(root, entry.FullName);
            }
        }
    }

    static IEnumerable<FileSystemInfo> DirectoryEntries(string folder)
    {
        using var entries = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", new EnumerationOptions
        { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).GetEnumerator();
        while (true)
        {
            FileSystemInfo entry;
            try { if (!entries.MoveNext()) yield break; entry = entries.Current; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
            yield return entry;
        }
    }

    [GeneratedRegex(@"(?:^|[._-])(?:secret|secrets|credentials|passwd|password|private[-_]?key|api[-_]?key|tokens)(?:[._-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex SensitiveName();
}
