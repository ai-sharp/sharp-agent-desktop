namespace SharpAgent.Agent;

static class LocalProjectContext
{
    sealed record Repository(string Exe, string Root)
    {
        public Task<(int ExitCode, string Output)> Run(string[] arguments, int limit, CancellationToken ct) =>
            LocalDeveloperTools.GitAsync(Exe, Root, arguments, limit, ct);
    }

    public static async Task<ToolOutcome> RunGitRequestAsync(ToolContext context, string command, CancellationToken ct)
    {
        if (context.SandboxRoot != null) return new("Команды Git недоступны в режиме песочницы.", true);
        if (GitRoot(context) is not { } root) return new("В рабочей папке не найден репозиторий Git.", true);
        if (await OpenRepository(root, ct) is not { } repo)
            return new("Локальная проверка Git недоступна. Проверьте установку Git и настройки фильтров репозитория.", true);
        var (exitCode, output) = await repo.Run(command switch
        {
            "git status" => ["status", "--short", "--branch", "--ignore-submodules=all"],
            "git diff --staged" => ["diff", "--cached", "--no-ext-diff", "--no-textconv", "--no-color", "--ignore-submodules=all"],
            _ => ["diff", "--no-ext-diff", "--no-textconv", "--no-color", "--ignore-submodules=all"],
        }, 12_000, ct);
        return exitCode != 0 ? new("Git не смог получить результат. Проверьте доступ к рабочей папке.", true)
            : new(output.Length == 0 ? "Изменений нет." : "```text\n" + Clip(output.TrimEnd(), 11_800) + "\n```", false);
    }

    static string? GitRoot(ToolContext context)
    {
        for (var dir = new DirectoryInfo(context.WorkingDirectory); dir.Parent != null; dir = dir.Parent)
        {
            var path = dir.FullName;
            if (!dir.Exists || PathHelper.SamePath(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ||
                context.SandboxRoot != null && !PathHelper.IsInside(path, context.SandboxRoot)) break;
            if (Path.Exists(Path.Combine(path, ".git")))
                return PathHelper.FinalPath(path) is var root && PathHelper.SamePath(path, root) ? root : null;
        }
        return null;
    }

    static Repository? FindRepository(string root)
    {
        var gitPath = Path.Combine(root, ".git");
        return Path.Exists(gitPath) && (File.GetAttributes(gitPath) & FileAttributes.ReparsePoint) == 0 &&
            LocalDeveloperTools.GitExecutable(root) is { } git ? new(git, root) : null;
    }

    static async Task<Repository?> OpenRepository(string root, CancellationToken ct)
    {
        var repo = FindRepository(root);
        return repo != null && (await repo.Run(["config", "--name-only", "--get-regexp", @"^filter\..*\.(clean|smudge|process)$"], 4_000, ct)).ExitCode == 1
            ? repo : null;
    }

    static string Clip(string text, int limit) => text.Length <= limit ? text : text[..limit] + "…";
}
