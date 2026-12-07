global using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using SharpAgent.Agent;
using SharpAgent.Api;
using SharpAgent.Core;
using SharpAgent.Tools;

System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
using (var interrupted = new CancellationTokenSource())
{
    interrupted.Cancel();
    try
    {
        SpeechPlayback.Play([0], 24000, interrupted.Token, null, null, false);
        throw new InvalidOperationException("Cancelled speech must not start playback.");
    }
    catch (OperationCanceledException) when (interrupted.IsCancellationRequested) { }
}
const string uploadPath = "sharp-uploads/12345678-1234-1234-1234-123456789abc/note.txt";
Check(SharpServer.UploadedPath(new JsonObject { ["workspace_path"] = uploadPath }) == uploadPath &&
    SharpServer.UploadedPath(new JsonObject { ["path"] = uploadPath }) == uploadPath, "upload uses the server workspace_path and supports the legacy path");
try
{
    SharpServer.UploadedPath(new JsonObject { ["workspace_path"] = "../secret.txt" });
    throw new InvalidOperationException("Unsafe upload path was accepted.");
}
catch (System.Text.Json.JsonException) { }
Check(NetworkSettings.Load(key => key == "AGENT_NETWORK_MODE" ? "broken" : null).Blocked != null,
    "invalid network mode must not fall back to the system route");
var root = Path.Combine(AppContext.BaseDirectory, "checks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
Check(UsageInfo.Read(JsonUtil.ParseObject("""{"input_tokens":120,"output_tokens":30,"cache_read_tokens":50}""")!) == new UsageInfo(120, 30, 50),
    "Hermes usage counters appear in the Desktop totals");
Check(UsageInfo.Read(new()) == new UsageInfo(0, 0, Requests: 0), "missing usage does not count as a zero-token run");
var onlyTotal = UsageInfo.Read(JsonUtil.ParseObject("""{"total_tokens":127}""")!);
Check(onlyTotal.Requests == 1 && onlyTotal.Add(new UsageInfo(10, 5)).TotalTokens == 142,
    "chat totals include runs that only report total_tokens");
Check(ServerConversation.RunElapsed(JsonUtil.ParseObject("""{"created_at":"2026-12-06T09:00:00Z","updated_at":"2026-12-06T09:09:08Z"}""")!) == TimeSpan.FromSeconds(548),
    "server timestamps retain elapsed time for historical answers");
var selectedProject = Path.Combine(root, "agentai");
var desktopProject = Path.Combine(selectedProject, "sharp-agent-desktop");
var desktopData = Path.Combine(desktopProject, "data");
Put(Path.Combine(desktopProject, "README.md"), "source");
Put(Path.Combine(desktopProject, ".env"), "test secret");
Put(Path.Combine(desktopData, "state.json"), "{}");
var projectContext = new ToolContext { WorkingDirectory = selectedProject, AppFolder = desktopData };
JsonNode Project(string operation, string path) => System.Text.Json.JsonSerializer.SerializeToNode(
    LocalProjectAccess.Read(projectContext, selectedProject, operation, path, 0))!;
Check(JsonUtil.Str(Project("project_list", ".")["content"]) == "sharp-agent-desktop/" &&
    JsonUtil.Str(Project("project_list", "sharp-agent-desktop/")["content"]) == "README.md" &&
    JsonUtil.Str(Project("project_read", "sharp-agent-desktop/README.md")["content"]) == "source" &&
    JsonUtil.Str(Project("project_read", "sharp-agent-desktop/.env")["status"]) == "denied" &&
    JsonUtil.Str(Project("project_list", "sharp-agent-desktop/data")["status"]) == "denied" &&
    JsonUtil.Str(Project("project_list", "../")["status"]) == "denied", "the parent project exposes Desktop source but not data or paths outside the selection");
const string patch = "*** Begin Patch\n*** Add File: sharp-agent-desktop/bridge-test.txt\n+hello\n*** End Patch";
ToolOutcome? localOutcome = null;
async Task<JsonNode> LocalOperation(string kind, string path, string content, bool allow) =>
    System.Text.Json.JsonSerializer.SerializeToNode(await LocalProjectAccess.ExecuteAsync(projectContext, selectedProject, kind, path, content, 10,
        (_, _) => Task.FromResult(allow), default, outcome => localOutcome = outcome))!;
var patched = Path.Combine(desktopProject, "bridge-test.txt");
await LocalOperation("project_patch", ".", patch, allow: false);
Check(!File.Exists(patched), "denied project patch leaves the workspace unchanged");
var applied = await LocalOperation("project_patch", ".", patch, allow: true);
Check(JsonUtil.Str(applied["status"]) == "ok" && File.ReadAllText(patched).Trim() == "hello", "approved project patch writes inside selected root");
Check(localOutcome?.Changes?.Any(change => PathHelper.SamePath(change.Path, patched)) == true ||
    localOutcome?.Change is { } recorded && PathHelper.SamePath(recorded.Path, patched),
    "local project patch retains file-change metadata");
var escaped = await LocalOperation("project_patch", ".", patch.Replace("sharp-agent-desktop/bridge-test.txt", "../escaped.txt"), allow: true);
Check(JsonUtil.Str(escaped["status"]) == "denied" && !File.Exists(Path.Combine(root, "escaped.txt")), "project patch rejects crossing the selected boundary");
var command = await LocalOperation("project_command", "sharp-agent-desktop", "Get-Content -LiteralPath 'bridge-test.txt'", allow: true);
Check(JsonUtil.Str(command["status"]) == "ok" && JsonUtil.Str(command["content"])?.Contains("hello") == true, "approved Windows command uses selected working directory and returns its output");
Migration(root);
VoiceReplies();
VoiceLanguage();
await ComputerInventoryAsync(root);
await ComputerLaunchAsync(root);
await VoiceDownloadResumeAsync(root);
await AppUpdateResumeAsync(root);
ReplyLanguages();
await ReadsAsync(root);
ResearchLabels();
await VerificationResultsAsync(root);
await WebResearchChecks.RunAsync();
await SavedOutputsAsync(root);
await CodexWorkflowAsync(root);
await ConcurrentTaskAccessAsync(root);
await LocalWorkflowsAsync(root);
await ContractAndCoverageAsync(root);
WorkspaceMentions(root);

await LocalIntelligenceChecksAsync(root);
await FinalLocalChecks.RunAsync(root);
CacheChecks(root);
if (Environment.GetEnvironmentVariable("SHARP_AGENT_TEST_NATIVE") == "1") await NativeChecks.RunAsync(root);
Console.WriteLine(ProjectVerification.SharpAgentTestsPassed);

static void Migration(string root)
{
    var old = Path.Combine(root, "old");
    var data = Path.Combine(old, "data");
    var stage = data + ".migrating";
    Put(Path.Combine(stage, ".migration-version"), "1");
    Put(Path.Combine(stage, "outdated"), "discarded");
    Put(Path.Combine(old, ".env"), "OPENAI_API_KEY=old-dummy\nOPENAI_API_KEY=new-dummy\nAGENT_LANGUAGE=ru");
    Put(Path.Combine(old, "auth", "chatgpt.json"), """{"client_id":"dummy"}""");
    Put(Path.Combine(old, "history", "chat_test.json"), "{}");
    Put(Path.Combine(old, "history", "logs", "test.log"), "log");
    Put(Path.Combine(old, "history", "changes", "test.bak"), "backup");
    AppPaths.Migrate(old, data, true);
    Check(File.Exists(Path.Combine(old, "auth", "chatgpt.json")), "legacy source kept");
    Check(!Directory.Exists(stage) && !File.Exists(Path.Combine(data, "outdated")), "restart from interrupted stage");
    Check(File.Exists(Path.Combine(data, "history", "chats", "chat_test.json")) &&
        File.Exists(Path.Combine(data, "logs", "tools", "test.log")) &&
        File.Exists(Path.Combine(data, "checkpoints", "test.bak")), "history layout");
    var env = Path.Combine(data, ".env");
    Check(!File.ReadAllText(env).Contains("-dummy") && DotEnv.Parse(env)["OPENAI_API_KEY"] == "new-dummy", "protect duplicate secret values");
    var auth = File.ReadAllText(Path.Combine(data, "auth", "chatgpt.json"));
    Check(!auth.Contains("dummy") && AppPaths.ReadAuth(auth).Contains("dummy"), "protect and read auth");
    Put(Path.Combine(old, "history", "chat_test.json"), "changed");
    AppPaths.Migrate(old, data, true);
    Check(File.ReadAllText(Path.Combine(data, "history", "chats", "chat_test.json")) == "{}", "completed migration is idempotent");
    var partial = Path.Combine(root, "partial");
    Put(Path.Combine(partial, ".env"), "TOKEN=legacy");
    Put(Path.Combine(partial, "data", "state.json"), "{}");
    bool incompleteRejected = false;
    try { AppPaths.Migrate(partial, Path.Combine(partial, "data"), true); }
    catch (IOException) { incompleteRejected = true; }
    Check(incompleteRejected && File.Exists(Path.Combine(partial, ".env")) &&
        File.Exists(Path.Combine(partial, "data", "state.json")), "partial destination is never silently accepted or overwritten");
}

static async Task ReadsAsync(string root)
{
    var working = Path.Combine(root, "project");
    var data = Path.Combine(root, "private", "data");
    var context = new ToolContext { WorkingDirectory = working, AppFolder = data, LogsFolder = Path.Combine(data, "logs") };
    Put(Path.Combine(data, ".env"), "PRIVATE=secret");
    var path = Path.Combine(working, "Проект.cs");
    Put(path, "class Example\n{\n    public int ExampleMethod() => 1;\n}");
    var tools = new ToolRegistry(context);
    var files = new JsonArray(
        new JsonObject { ["path"] = path, ["offset"] = 3, ["limit"] = 1 },
        new JsonObject { ["path"] = path, ["offset"] = 2, ["limit"] = 2 },
        new JsonObject { ["path"] = Path.Combine(data, ".env") });
    var args = new JsonObject { ["files"] = files }.ToJsonString();
    var first = await tools.ExecuteAsync("local_batch", LocalBatch("ranges", args), null, default);
    Check(first.Output.Contains("=> 1;") && !first.Output.Contains("PRIVATE") && first.Output.Contains("Ошибка"), "batch execution and secret guard");
    Check(first.Output.Split("=> 1;").Length == 2, "overlapping line ranges are returned once");
    Put(path, "class Example\n{\n    public int ExampleMethod() => 22;\n}");
    var second = await tools.ExecuteAsync("local_batch", LocalBatch("ranges", args), null, default);
    Check(second.Output.Contains("=> 22;"), "batch reads refresh file snapshots");

}

static void Put(string path, string value)
{
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, value);
}

static string LocalBatch(string operation, string arguments) => new JsonObject
{
    ["operations"] = new JsonArray(new JsonObject { ["name"] = operation, ["arguments"] = JsonNode.Parse(arguments) }),
}.ToJsonString();

static void ResearchLabels()
{
    var names = new[] { "index", "search", "inspect", "related", "duplicates" };
    var labels = names.Select(action => SharpAgent.MainWindow.Describe(LocalResearchEngine.Name, new JsonObject { ["action"] = action }.ToJsonString())).ToArray();
    Check(labels.Select(item => item.Label).Distinct().Count() == names.Length &&
        labels.All(item => item.Glyph == SharpAgent.Ui.Glyphs.Search && !item.Label.Contains(LocalResearchEngine.Name)) &&
        SharpAgent.MainWindow.Describe("unknown_tool").Label != "unknown_tool",
        "chat rows show a readable label for each research action and for unrecognized tools");
}

static async Task CodexWorkflowAsync(string root)
{
    var work = Path.Combine(root, "codex-workflow");
    var context = new ToolContext { WorkingDirectory = work, AppFolder = Path.Combine(root, "codex-data"), LogsFolder = Path.Combine(root, "codex-logs") };
    var registry = new ToolRegistry(context);
    var names = registry.Definitions.Select(item => item?["function"]?["name"]?.ToString()).ToArray();
    Check(names.Contains("exec_command") && names.Contains("apply_patch") &&
        !names.Intersect(["search_text", "read_file", "read_many", "edit_file", "run_command"]).Any(), "old tool schemas removed");
    var source = Path.Combine(work, "source.txt");
    Put(source, "alpha\r\nneedle\r\nomega\r\n");
    Put(Path.Combine(work, "move.txt"), "move");
    Put(Path.Combine(work, "old.txt"), "delete");
    async Task<ToolOutcome> Patch(string patch, bool allow = true) => await registry.ExecuteAsync("apply_patch",
        new JsonObject { ["patch"] = patch }.ToJsonString(), _ => Task.FromResult(allow), default);
    var invalid = await Patch("""
        *** Begin Patch
        *** Add File: should-not-exist
        +text
        *** Update File: source.txt
        @@
        -missing
        +updated
        *** End Patch
        """);
    Check(invalid.IsError && !File.Exists(Path.Combine(work, "should-not-exist")), "invalid multi-file patch leaves the entire workspace unchanged");
    var patch = """
        *** Begin Patch
        *** Update File: source.txt
        @@
         alpha
        -needle
        +marker
         omega
        *** Add File: created.txt
        +created
        *** Update File: move.txt
        *** Move to: nested/moved.txt
        *** Delete File: old.txt
        *** End Patch
        """;
    Check((await Patch(patch, false)).Output.StartsWith("Пользователь отклонил") && File.Exists(Path.Combine(work, "old.txt")), "patch confirms deletions");
    var applied = await Patch(patch);
    Check(applied.Changes?.Length == 5 && File.ReadAllText(source) == "alpha\r\nmarker\r\nomega\r\n" &&
        File.Exists(Path.Combine(work, "nested", "moved.txt")) && !File.Exists(Path.Combine(work, "old.txt")), "multi-file patch preserves CRLF and records every path");
    foreach (var change in applied.Changes!.Reverse()) FileChanges.Restore(context, change);
    Check(File.ReadAllText(source).Contains("needle") && File.Exists(Path.Combine(work, "old.txt")) &&
        File.Exists(Path.Combine(work, "move.txt")) && !File.Exists(Path.Combine(work, "created.txt")), "multi-file changes can be undone");
    var deletion = Path.Combine(work, "delete-fixture", "nested", "file.txt");
    Put(deletion, "fixture");
    new FileInfo(deletion).IsReadOnly = true;
    var declined = await registry.ExecuteAsync("delete_path", """{"path":"delete-fixture"}""", _ => Task.FromResult(false), default);
    Check(declined.IsError && File.Exists(deletion), "declining permanent deletion leaves the folder intact");
    var deleted = await registry.ExecuteAsync("delete_path", """{"path":"delete-fixture"}""", request => Task.FromResult(request.Danger), default);
    Check(deleted.Output.StartsWith("Удалено безвозвратно:") && !Directory.Exists(Path.Combine(work, "delete-fixture")),
        "delete_path permanently deletes a directory with read-only files by default");
    var bundled = await registry.ExecuteAsync("exec_command", """{"command":"rg -n -C 1 needle ."}""", _ => Task.FromResult(true), default);
    Check(CommandLog.ResultOf(bundled.Output) == "код 0" && bundled.Output.Contains("source.txt") && bundled.Output.Contains("omega"), "packaged search returns matching lines and context");
    var resolved = await registry.ExecuteAsync("exec_command", """{"command":"(Get-Command rg).Source"}""", _ => Task.FromResult(true), default);
    Check(resolved.Output.Contains(Path.Combine(AppContext.BaseDirectory, "tools", "ripgrep", "rg.exe"), StringComparison.OrdinalIgnoreCase),
        "the shell finds published ripgrep ahead of any host installation");
    Check(LocalGrep.Run("rg -n -C 1 needle .", work, context, default) is { Code: 0, Output: var fallback } && fallback.Contains("omega"),
        "managed search preserves context");
    var blocked = "Program 'rg.exe' failed to run: This program is blocked by group policy.";
    Check(CommandRestriction.RipgrepLaunchFailure(blocked,
        CommandRestriction.FromOutput(CommandShell.PowerShell, "", blocked, null, 1)) != null &&
        CommandRestriction.RipgrepLaunchFailure(blocked, new("Shell disabled", CommandShell.PowerShell)) == null &&
        CommandRestriction.RipgrepLaunchFailure("rg: source.txt: Access is denied", null) == null,
        "fallback is limited to a failure to launch ripgrep");
    var pending = await registry.ExecuteAsync("exec_command", """{"command":"Start-Sleep -Milliseconds 1400; Write-Output finished","yield_ms":100}""",
        _ => Task.FromResult(true), default);
    var id = ShellTools.Sessions.RunningId(pending.Output);
    Check(id != null && ShellTools.Sessions.RunningId(pending.Output + "\nextra") == null, "only the exact pending response identifies a command session");
    var pollArgs = new JsonObject { ["session_id"] = id, ["yield_ms"] = 100 }.ToJsonString();
    Check(SharpAgent.MainWindow.CommandText("""{"command":"dotnet build"}""") == "dotnet build" &&
        SharpAgent.MainWindow.CommandText("""{"commands":["rg --files","git status"]}""") == "rg --files\ngit status" &&
        SharpAgent.MainWindow.CommandText(pollArgs, "completed command") == "completed command",
        "collapsed tool rows retain single, batch and session command text");
    var finished = await registry.ExecuteAsync("exec_command", pollArgs,
        _ => throw new InvalidOperationException("Polling must not ask for command approval"), default);
    Check(CommandLog.ResultOf(finished.Output) == "код 0" && finished.Output.Contains("finished"), "one poll waits locally for the final result");
    Put(Path.Combine(work, "Wait.proj"), """
        <Project DefaultTargets="Build">
          <Target Name="Build">
            <Exec Command="powershell -NoProfile -Command &quot;Start-Sleep -Milliseconds 600&quot;" />
            <Message Text="verification-finished" Importance="high" />
          </Target>
        </Project>
        """);
    var verification = await registry.ExecuteAsync("exec_command", """{"command":"dotnet build Wait.proj --no-restore --nologo","yield_ms":100}""",
        _ => Task.FromResult(true), default);
    Check(verification.Output.Contains("verification-finished") && CommandLog.ResultOf(verification.Output) == "код 0" &&
        registry.PendingCommandOutput == null, "verification returns the final output even with a short yield");
    var sandbox = new ToolRegistry(new ToolContext { WorkingDirectory = work, AppFolder = context.AppFolder, SandboxRoot = work });
    Check((await sandbox.ExecuteAsync("exec_command", """{"command":"rg --files"}""", null, default)).IsError, "sandbox forbids execution and its fallback");
}

static async Task VerificationResultsAsync(string root)
{
    const string tests = "dotnet run --project Tests/SharpAgent.Tests.csproj";
    const string build = "dotnet build Verify.proj --no-restore";
    const string diff = "git diff --check";
    Check(ProjectVerification.Tests(tests) && ProjectVerification.Tests("dotnet run --no-build --project \"C:\\Work Space\\Tests\\SharpAgent.Tests.csproj\"") &&
        !ProjectVerification.Tests("dotnet run --project SharpAgent.csproj -- --project Tests/SharpAgent.Tests.csproj") &&
        ProjectVerification.TestsExecuted(ProjectVerification.SharpAgentTestsPassed) && !ProjectVerification.TestsExecuted("Passed 1/2"),
        "the executable test suite is recognized from its project and successful output");
    var recipeRoot = Path.Combine(root, "recipe-release");
    Directory.CreateDirectory(Path.Combine(recipeRoot, "Tests"));
    Put(Path.Combine(recipeRoot, "SharpAgent.csproj"), "<Project />");
    Put(Path.Combine(recipeRoot, "Tests", "SharpAgent.Tests.csproj"), "<Project />");
    var detected = ProjectVerification.Detect(new ToolContext { WorkingDirectory = recipeRoot, AppFolder = recipeRoot });
    Check(detected?.Commands.All(command => command.Contains("Release", StringComparison.OrdinalIgnoreCase)) == true &&
        detected.Commands.All(command => !command.Contains("bin\\Debug", StringComparison.OrdinalIgnoreCase)),
        "automatic .NET verification uses the isolated Release configuration");
    Check(ShellTools.VerificationSequence(diff + "; " + build).SequenceEqual([diff, build]) &&
        ShellTools.VerificationSequence("Set-Location child; " + build).Length == 0 &&
        ShellTools.VerificationSequence("dotnet build 'a;b.proj'; " + diff).Length == 0,
        "only simple verification chains may run as individually recorded steps");
    var work = Path.Combine(root, "verification-results");
    Put(Path.Combine(work, "Verify.proj"), "<Project><Target Name=\"Build\" /></Project>");
    if (LocalDeveloperTools.GitExecutable(work) == null) return;
    var registry = new ToolRegistry(new ToolContext { WorkingDirectory = work, AppFolder = work });
    Put(Path.Combine(work, "sample.txt"), "before\n");
    await registry.ExecuteAsync("exec_command", """{"command":"git init --quiet; git add -- sample.txt"}""", null, default);
    Put(Path.Combine(work, "sample.txt"), "after  \n");
    var result = await registry.ExecuteAsync("exec_command", new JsonObject { ["command"] = diff + "; " + build }.ToJsonString(), null, default);
    Check(result.IsWarning && result.CommandResults is { Count: 2 } steps &&
        CommandLog.ResultOf(steps[0]!["output"]!.ToString()) == "код 2" && CommandLog.ResultOf(steps[1]!["output"]!.ToString()) == "код 0",
        "a successful build and a failed diff in the same shell call have separate outcomes: " + result.Output);
}

static async Task SavedOutputsAsync(string root)
{
    var work = Path.Combine(root, "saved-output");
    var file = Path.Combine(work, "sample.txt");
    Put(file, string.Join("\n", Enumerable.Range(0, 170).Select(i => $"row {i:D3} " + new string('x', 90))));
    var context = new ToolContext { WorkingDirectory = work, AppFolder = Path.Combine(root, "saved-output-data") };
    var tools = new ToolRegistry(context);
    var args = new JsonObject { ["path"] = file }.ToJsonString();
    var preview = await tools.ExecuteAsync("local_batch", LocalBatch("read", args), null, default);
    var duplicate = await tools.ExecuteAsync("local_batch", LocalBatch("read", args), null, default);
    Check(preview.Output.StartsWith(ToolOutputStore.ReferencePrefix) && duplicate.Output == preview.Output &&
        preview.Output.Length < 6000 && !preview.Output.Contains("row 080"), "large reads use a stable compact reference");
    var id = preview.Output[ToolOutputStore.ReferencePrefix.Length..].Split(',')[0];
    var page = new JsonObject { ["id"] = id, ["offset"] = 6500, ["limit"] = 4000 }.ToJsonString();
    var result = await tools.ExecuteAsync(ToolOutputStore.Name, page, null, default);
    Check(!result.IsError && result.Output.Contains("row 080"), "read an omitted range without reopening the source");
    File.AppendAllText(file, "\nchanged content");
    Check((await tools.ExecuteAsync("local_batch", LocalBatch("read", args), null, default)).Output != preview.Output &&
        (await tools.ExecuteAsync(ToolOutputStore.Name, page, null, default)).Output == result.Output, "immutable result survives source change");
    var allowed = new ToolRegistry(new ToolContext { WorkingDirectory = work, AppFolder = context.AppFolder, SandboxRoot = root });
    Check((await allowed.ExecuteAsync(ToolOutputStore.Name, page, null, default)).IsError, "sandbox cannot read results created outside it");
    var batch = await tools.ExecuteAsync("local_batch", """
        {"operations":[{"name":"search_files","arguments":{"pattern":"sample.txt"}},{"name":"read","arguments":{"path":"sample.txt"}}]}
        """, null, default);
    Check(!batch.IsError && batch.Output.Contains("sample.txt") && batch.Output.Contains("read"), "mixed local operations return ordered independent results");
    var missing = await tools.ExecuteAsync("local_batch", LocalBatch("read", """{"path":"missing.txt"}"""), null, default);
    Check(missing.IsError && !missing.IsWarning && ToolRegistry.IsErrorOutput(missing.Output) && missing.Output.Contains("missing.txt"),
        "a failed batch reports failure and keeps the missing-file error");
    var partial = await tools.ExecuteAsync("local_batch", """
        {"operations":[{"name":"read","arguments":{"path":"sample.txt"}},{"name":"read","arguments":{"path":"missing.txt"}}]}
        """, null, default);
    Check(!partial.IsError && partial.IsWarning && ToolRegistry.IsPartialBatch(partial.Output) &&
        partial.Output.Contains("row 000") && partial.Output.Contains("missing.txt") && ToolOutputStore.ReferenceOf(partial.Output) != null,
        "a partial batch preserves its status, readable results and saved-output reference in a compact preview");
    var ranges = await tools.ExecuteAsync("local_batch", LocalBatch("ranges", """
        {"files":[{"path":"missing.txt"},{"path":"sample.txt","limit":1}]}
        """), null, default);
    Check(!ranges.IsError && ranges.IsWarning && ranges.Output.Contains("row 000") && ranges.Output.Contains("missing.txt"),
        "a ranges operation with partial results marks the batch with a warning");
    var failedGit = await allowed.ExecuteAsync("local_batch", """{"operations":[{"name":"git_status"}]}""", null, default);
    Check(failedGit.IsError && failedGit.Output.Contains("режиме песочницы"), "an unavailable Git check is a failed batch operation");
    var logs = Path.Combine(root, "saved-command-output");
    context.LogsFolder = logs;
    var command = new JsonObject
    {
        ["command"] = "1..1600 | ForEach-Object { if ($_ -eq 800) { 'midpoint-800' } else { 'z' * 800 } }",
        ["shell"] = "powershell", ["working_directory"] = work,
    };
    var logged = await tools.ExecuteAsync("exec_command", command.ToJsonString(), _ => Task.FromResult(true), default);
    var log = CommandLog.IdOf(logged.Output);
    Check(log != null && !logged.Output.Contains("midpoint-800"), "command preview omits ordinary middle lines");
    var logPage = await tools.ExecuteAsync("read_log", new JsonObject { ["log_id"] = log, ["offset"] = 800, ["limit"] = 1 }.ToJsonString(), null, default);
    Check(!logPage.IsError && logPage.Output.Contains("midpoint-800"), "read_log can retrieve a line formerly lost by capture limits");
}

static async Task ConcurrentTaskAccessAsync(string root)
{
    var access = new ChatFileAccess();
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Task queued;
    using (access.Begin())
    {
        access.Reserve(Path.Combine(root, "parallel-task.txt"));
        queued = Task.Run(async () =>
        {
            using var secondary = access.Begin();
            await access.AcquireExclusiveAsync(stop.Token, () => waiting.TrySetResult());
        });
        await waiting.Task.WaitAsync(stop.Token);
        Check(!queued.IsCompleted, "exclusive access waits while another chat owns a file reservation");
    }
    await queued.WaitAsync(stop.Token);
    using var primary = access.Begin();
    var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var exclusive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var extra = Task.Run(async () =>
    {
        using var secondary = access.Begin();
        reading.SetResult();
        await exclusive.Task;
        try { access.Reserve(Path.Combine(root, "parallel-task.txt")); }
        catch (ToolException) { return true; }
        return false;
    });
    await reading.Task;
    try { await access.AcquireExclusiveAsync(stop.Token); }
    finally { exclusive.SetResult(); }
    Check(await extra, "an extra task can read concurrently but cannot write while the primary task has exclusive access");
}

static async Task LocalWorkflowsAsync(string root)
{
    var workspace = Path.Combine(root, "workflows");
    var data = Path.Combine(root, "workflow-data");
    Directory.CreateDirectory(workspace);
    var context = new ToolContext { AppFolder = data, WorkingDirectory = workspace, LogsFolder = Path.Combine(data, "logs") };
    var registry = new ToolRegistry(context);
    var source = Path.Combine(workspace, "test.ps1");
    Put(source, "Write-Output 'scenario-complete'");
    var registration = new JsonObject
    {
        ["action"] = "register", ["id"] = "test-script", ["source"] = source, ["title"] = "Script test",
        ["version"] = "1", ["permissions"] = "Print only", ["result"] = "Text",
    };
    var denied = await registry.ExecuteAsync(ScriptRegistry.Name, registration.ToJsonString(), null, default);
    Check(denied.IsError, "no silent script registration");
    var changed = await registry.ExecuteAsync(ScriptRegistry.Name, registration.ToJsonString(), _ =>
    {
        Put(source, "Write-Output 'changed'");
        return Task.FromResult(true);
    }, default);
    Check(changed.IsError && changed.Output.Contains("после предпросмотра"), "approval pinned to exact script");
    Put(source, "Write-Output 'scenario-complete'");
    var saved = await registry.ExecuteAsync(ScriptRegistry.Name, registration.ToJsonString(), _ => Task.FromResult(true), default);
    Check(!saved.IsError, "script registry saves approved source");
    var run = new JsonObject { ["action"] = "run", ["id"] = "test-script" }.ToJsonString();
    Check((await registry.ExecuteAsync(ScriptRegistry.Name, run, null, default)).IsError, "no silent script execution");
    if (Environment.GetEnvironmentVariable("SHARP_AGENT_TEST_NATIVE") == "1")
    {
        var executed = await registry.ExecuteAsync(ScriptRegistry.Name, run, _ => Task.FromResult(true), default);
        Check(!executed.IsError && executed.Output.Contains("scenario-complete"), "approved PowerShell script executes: " + executed.Output);
    }
    var known = new JsonObject
    {
        ["action"] = "save", ["category"] = "compile", ["signature"] = "CS1002", ["technology"] = "C#",
        ["version"] = "12", ["fix"] = "Inspect the statement terminator.", ["verification"] = "synthetic fixture", ["limits"] = "project only",
    };
    Check((await registry.ExecuteAsync(AgentKnowledge.Name, known.ToJsonString(), null, default)).IsError, "knowledge save needs approval");
    Check(!(await registry.ExecuteAsync(AgentKnowledge.Name, known.ToJsonString(), _ => Task.FromResult(true), default)).IsError &&
        AgentKnowledge.Relevant(context, "Build failed with CS1002")?.Contains("terminator") == true, "knowledge is searchable in project");
    var fix = Path.Combine(workspace, "Fixture.cs");
    Put(Path.Combine(workspace, "Fixture.csproj"), "<Project />");
    Put(fix, "class Fixture {}");
    known["path"] = fix;
    known["before"] = "class Fixture";
    known["after"] = "class Fixture {}";
    var registered = await registry.ExecuteAsync(AgentKnowledge.Name, known.ToJsonString(), _ => Task.FromResult(true), default);
    Check(!registered.IsError, "verified patch can be registered");
    var apply = new JsonObject { ["action"] = "apply", ["id"] = registered.Output.Split(' ')[^1] }.ToJsonString();
    Put(fix, "class Unrelated {}");
    Check((await registry.ExecuteAsync(AgentKnowledge.Name, apply, _ => Task.FromResult(true), default)).IsError &&
        File.ReadAllText(fix) == "class Unrelated {}", "verified patch rejects different source");
    Put(fix, "class Fixture");
    var diagnostic = new ProjectVerification.Diagnostic(fix, 1, "CS1002", "; expected");
    Check(AgentKnowledge.ApplicableId(context, [diagnostic], workspace) == registered.Output.Split(' ')[^1] &&
        AgentKnowledge.ApplicableId(context, [diagnostic with { File = source }], workspace) == null, "diagnostic selects exactly the matching patch");
    var fixedFile = await registry.ExecuteAsync(AgentKnowledge.Name, apply, _ => Task.FromResult(true), default);
    Check(!fixedFile.IsError && fixedFile.Change != null && File.ReadAllText(fix) == "class Fixture {}", "verified patch preserves rollback");
    var diagnostics = ProjectVerification.Parse("main.cs(10,5): error CS1002: ; expected\nmodule.go:12:4: undefined: value");
    Check(diagnostics.Length == 2 && diagnostics[0] is { Code: "CS1002", Line: 10 }, "structured diagnostics");
    Check(LocalTestTools.Cases("Check(int n, string? name)").Contains("-2147483648"), "boundary case generation");
}

static async Task ContractAndCoverageAsync(string root)
{
    var working = Path.Combine(root, "contract");
    var context = new ToolContext { WorkingDirectory = working, AppFolder = Path.Combine(root, "contract-data") };
    Directory.CreateDirectory(working);
    File.Copy(typeof(ContractFixture).Assembly.Location, Path.Combine(working, "fixture.dll"));
    var registry = new ToolRegistry(context);
    const string generate = """
        {"action":"generate","id":"fixture","contract":{"assembly":"fixture.dll","type":"ContractFixture","method":"Increment",
        "parameters":["int"],"returns":"int","cases":[{"args":[-1],"expected":0},{"args":[2147483647],"throws":"System.OverflowException"}]}}
        """;
    const string run = """{"action":"run","id":"fixture"}""";
    var generated = await registry.ExecuteAsync(LocalTestTools.Name, generate, null, default);
    Check(!generated.IsError && generated.Output.Contains("System.OverflowException"), "executable fixture generated: " + generated.Output);
    Check((await registry.ExecuteAsync(LocalTestTools.Name, run, null, default)).IsError, "contract requires execution approval");
    if (Environment.GetEnvironmentVariable("SHARP_AGENT_TEST_NATIVE") == "1")
    {
        var result = await registry.ExecuteAsync(LocalTestTools.Name, run, _ => Task.FromResult(true), default);
        Check(!result.IsError && !result.IsWarning && result.Output.Contains("Passed 2/2"), "contract fixture is compiled and executed: " + result.Output);
    }
    var reportPath = Path.Combine(working, "TestResults", "coverage.cobertura.xml");
    Put(reportPath, """
        <coverage><packages><package><classes><class name="Example" filename="Example.cs"><methods>
        <method name="Edited"><lines><line number="4" hits="1"/><line number="5" hits="0"/></lines></method>
        <method name="Unrelated"><lines><line number="9" hits="8"/></lines></method>
        </methods></class></classes></package></packages></coverage>
        """);
    var edits = new[] { new ChangedCoverage.Edit(Path.Combine(working, "Example.cs"), new("@@ -4,2 +4,2 @@\n-old\n+new\n context", 1, 1)) };
    var coverage = ChangedCoverage.Latest(context, working, DateTime.UtcNow.AddMinutes(-1), edits);
    Check(coverage?.Contains("Example.Edited: 1/2") == true && coverage.Contains("изменённых покрыто 1/1") &&
        !coverage.Contains("Unrelated") && ChangedCoverage.Latest(context, working, DateTime.UtcNow.AddMinutes(1), edits) == null,
        "fresh Cobertura maps changed lines to their method only");
}

static void WorkspaceMentions(string root)
{
    var project = Directory.CreateDirectory(Path.Combine(root, "neosync")).FullName;
    var spaced = Directory.CreateDirectory(Path.Combine(root, "Другой проект")).FullName;
    var file = Path.Combine(project, "README.md");
    Put(file, "Project");
    var paths = new SharpAgent.Ui.PathRefs(() => root);
    Check(paths.FindWorkspace($"Просмотри проект {project} и скажи, про что он.") == project, "bare workspace path in prose");
    Check(paths.FindWorkspace($"Посмотри «{spaced}», затем проверь `{spaced}`.") == spaced, "quoted workspace paths with spaces are deduplicated");
    Check(paths.FindWorkspace($"Сравни {project} и {spaced}.") == null, "ambiguous workspace paths");
    Check(paths.FindWorkspace($"Открой {file}.") == null && paths.FindWorkspace($"Открой {project}-missing.") == null,
        "files and missing directories are not workspaces");
}

static void VoiceReplies()
{
    const string scripts = "Вот краткий итог.\n```powershell\nWrite-Host 'one'\nSet-Content second.txt 'two'\n```\nОстальное в чате.\n@fixture\nPORT=8000\n~~~text\nНезакрытый блок";
    Check(TalkWords.SpokenReply(scripts) == "Вот краткий итог. Остальное в чате.",
        "voice skips script lines and closed or unclosed code blocks");
}


static void VoiceLanguage()
{
    var settings = new UiState { MixedVoiceInput = true };
    Check(settings.VoiceInputMode == VoiceRecognitionMode.Auto && VoicePackage.RecognizerFolder(settings.VoiceInputMode) == VoicePackage.GigaAmMultilingual,
        "the former mixed mode uses multilingual GigaAM in Auto");
    settings.VoiceInputMode = VoiceRecognitionMode.English;
    Check(!settings.MixedVoiceInput && settings.VoiceInputMode == VoiceRecognitionMode.English, "an explicit recognition language overrides Auto");
    Check(TalkWords.RussianPlaybackText("Проверю Git, API и PostgreSQL.") == "Проверю гит, эй пи ай и Постгрес.",
        "Russian speech keeps foreign names and acronyms in the same voice");
    var conversation = new LanguageDetector.Conversation(ReplyLanguage.English);
    Check(conversation.Resolve("Привет!") == ReplyLanguage.Russian &&
        conversation.Resolve("OK, okay") == ReplyLanguage.Russian &&
        conversation.Resolve("Посмотри build status in Visual Studio") == ReplyLanguage.Russian &&
        conversation.Resolve("Thank you for watching") == ReplyLanguage.Russian &&
        conversation.Resolve("Да, продолжай") == ReplyLanguage.Russian,
        "isolated foreign text and mixed speech preserve the established conversation language");
    Check(conversation.Resolve("Explain how the project works", typed: true) == ReplyLanguage.English &&
        conversation.Resolve("Okay") == ReplyLanguage.Russian &&
        conversation.Resolve("Переведи на английский слово привет") == ReplyLanguage.Russian,
        "a typed request or translation does not change the language of later voice turns");
    Check(conversation.Resolve("Ответь, пожалуйста, по-английски.") == ReplyLanguage.English &&
        conversation.Resolve("Угу") == ReplyLanguage.English &&
        conversation.Resolve("Switch to Russian, please!") == ReplyLanguage.Russian,
        "an explicit language request switches the conversation immediately");
    Check(conversation.Resolve("Can you explain this?") == ReplyLanguage.Russian &&
        conversation.Resolve("I would like more details") == ReplyLanguage.English,
        "sustained switching to another language is still recognized");
    Check(conversation.Resolve("Погоди, а у Bitrix есть API?") == ReplyLanguage.Russian &&
        conversation.Resolve("А где смотреть документацию Bitrix API?") == ReplyLanguage.Russian,
        "a clear Russian request with English product names immediately restores Russian");
    Check(LanguageDetector.SpeechLanguageFor("Переведи привет на английский", ReplyLanguage.Russian) == null,
        "an explicit translation may contain text in the other language");

}

static void ReplyLanguages()
{
    Check(LanguageDetector.Detect("Исправь LoginController и обнови API") == ReplyLanguage.Russian &&
        LanguageDetector.Detect("Review `русский пример` and update the tests") == ReplyLanguage.English &&
        LanguageDetector.Detect("https://example.org/пример") == null, "language detection uses prose rather than code and links");
}

static async Task ComputerInventoryAsync(string root)
{
    var work = Path.Combine(root, "pc-search-project");
    var first = Path.Combine(root, "pc-search-first");
    var second = Path.Combine(root, "pc-search-second");
    var app = Path.Combine(first, "sharp-agent-data");
    var service = Path.Combine(first, "Telematik-Service");
    var server = Path.Combine(second, "Телематик_сервер");
    foreach (var path in new[] { work, service, server, Path.Combine(app, "auth", "Телематик сервис") }) Directory.CreateDirectory(path);
    var context = new ToolContext { WorkingDirectory = work, AppFolder = app };
    var tools = new ToolRegistry(context);
    var results = ComputerInventory.SearchFolders(context, ["Telematik Service", "Телематик сервер", "Телематик сервис"], [first, second], default);
    Check(results.Contains(service) && results.Contains(server) && !results.Contains("sharp-agent-data"),
        "folder name variants match across roots and never expose the application secret directory:\n" + results);
    const string names = """{"names":["Телематик сервис"]}""";
    int requests = 0;
    bool executed = false;
    Task<bool> Decline(ConfirmRequest request)
    {
        Check(request.AlwaysAsk, "outside-project permissions cannot be turned off");
        requests++;
        return Task.FromResult(false);
    }
    Check((await tools.ExecuteAsync(ComputerInventory.FindFolders, names, Decline, default, () => executed = true)).IsError &&
        (await tools.ExecuteAsync(ComputerInventory.ListApps, "{}", Decline, default, () => executed = true)).IsError && requests == 2 && !executed,
        "declining inventory actions stops them before disks or the application list can be scanned");
    var external = new JsonObject { ["path"] = service }.ToJsonString();
    Check((await tools.ExecuteAsync("get_file_info", external, null, default)).IsError &&
        (await tools.ExecuteAsync("get_file_info", external, Decline, default)).IsError && requests == 3 &&
        !(await tools.ExecuteAsync("get_file_info", external, request => Task.FromResult(request.AlwaysAsk && request.Subject == service), default)).IsError,
        "a known external path requires a mandatory approval that shows the path");
    var shellRequests = new List<ConfirmRequest>();
    Task<bool> InspectShellConfirmation(ConfirmRequest request)
    {
        shellRequests.Add(request);
        return Task.FromResult(false);
    }
    await tools.ExecuteAsync("exec_command", """{"command":"Get-Location"}""", InspectShellConfirmation, default);
    Check(shellRequests is [{ AlwaysAsk: false }], "a shell command in the project respects the confirmation toggle");
    shellRequests.Clear();
    var shellArgs = new JsonObject { ["command"] = "Get-Location", ["working_directory"] = service }.ToJsonString();
    await tools.ExecuteAsync("exec_command", shellArgs, InspectShellConfirmation, default);
    Check(shellRequests is [{ AlwaysAsk: true }] && shellRequests[0].Subject == service,
        "a shell command with an explicitly external working directory still requires approval");
    var externalRequest = shellRequests[0];
    var routineRequest = externalRequest with { AlwaysAsk = false };
    Check(routineRequest.RequiresPrompt(ConfirmationMode.Ask) && !routineRequest.RequiresPrompt(ConfirmationMode.AutoApprove) &&
        externalRequest.RequiresPrompt(ConfirmationMode.AutoApprove) && !externalRequest.RequiresPrompt(ConfirmationMode.FullAccess) &&
        (externalRequest with { NeedsUserAction = true }).RequiresPrompt(ConfirmationMode.FullAccess),
        "only user interventions remain in full access; auto approval preserves scoped permission prompts");
    context.SandboxRoot = work;
    Check(tools.Definitions.All(definition => definition?["function"]?["name"]?.ToString() is not (ComputerInventory.FindFolders or ComputerInventory.ListApps)) &&
        (await tools.ExecuteAsync(ComputerInventory.FindFolders, names, Decline, default)).IsError && requests == 3,
        "sandbox never offers or starts whole-PC inventory tools");
}

static async Task ComputerLaunchAsync(string root)
{
    var app = Path.Combine(root, "launch data");
    Directory.CreateDirectory(app);
    var context = new ToolContext { WorkingDirectory = root, AppFolder = app, ComputerUse = true };
    var tools = new ToolRegistry(context);
    var args = new JsonObject { ["action"] = "launch", ["path"] = Path.Combine(root, "missing.exe") };
    Task<ToolOutcome> Launch() => tools.ExecuteAsync(ComputerTools.Name, args.ToJsonString(), request => Task.FromResult(request.AlwaysAsk), default);
    foreach (var arguments in new[] { null, " ", "\"\"" })
    {
        args["arguments"] = arguments;
        var result = await Launch();
        Check(result.IsError && result.Output.StartsWith("Ошибка: не удалось запустить"), "empty launch arguments allow Windows to resolve the program: " + result.Output);
    }
    args["arguments"] = ".";
    var guarded = await Launch();
    Check(guarded.IsError && guarded.Output.StartsWith("Ошибка: Здесь лежат секреты программы"), "an explicit protected directory argument remains blocked");
    args["arguments"] = $"--open \"{Path.Combine(app, "state.json")}\" --view";
    guarded = await Launch();
    Check(guarded.IsError && guarded.Output.StartsWith("Ошибка: Это служебные файлы"), "an explicit protected application file argument remains blocked");
}

static async Task VoiceDownloadResumeAsync(string root)
{
    var bytes = "voice-model"u8.ToArray();
    var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    var path = Path.Combine(root, "voice-download");
    var offsets = new List<long?>();
    using var http = new HttpClient(new DownloadHandler(request =>
    {
        long? offset = request.Headers.Range?.Ranges.Single().From;
        offsets.Add(offset);
        var response = new HttpResponseMessage(offset == null ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(offset == null ? bytes[..4] : bytes[(int)offset.Value..]),
        };
        if (offset != null) response.Content.Headers.ContentRange = new(offset.Value, bytes.Length - 1, bytes.Length);
        return response;
    }));
    await ResumableDownload.FetchAsync(http, "https://example.org/model", path, bytes.Length, hash, null, default);
    Check(offsets.SequenceEqual(new long?[] { null, 4 }) && File.ReadAllBytes(path).SequenceEqual(bytes),
        "voice download retries from the byte saved before an interrupted response");
    File.WriteAllBytes(path, bytes[..6]);
    using var ignoresRange = new HttpClient(new DownloadHandler(_ => new(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
    await ResumableDownload.FetchAsync(ignoresRange, "https://example.org/model", path, bytes.Length, hash, null, default);
    Check(File.ReadAllBytes(path).SequenceEqual(bytes), "a server ignoring the range restarts and verifies the whole file");
    File.WriteAllBytes(path, bytes[..6]);
    await ResumableDownload.FetchAsync(http, "https://example.org/model", path, bytes.Length, hash, null, default);
    Check(offsets[^1] == 6 && File.ReadAllBytes(path).SequenceEqual(bytes), "a fresh download invocation resumes the saved file");
}

static async Task AppUpdateResumeAsync(string root)
{
    var bytes = "fixture-installer"u8.ToArray();
    var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    var release = new JsonObject
    {
        ["tag_name"] = "v2.0.0",
        ["assets"] = new JsonArray(new JsonObject
        {
            ["name"] = "SharpAgent-Setup.exe", ["state"] = "uploaded", ["size"] = (long)bytes.Length,
            ["digest"] = "sha256:" + hash, ["browser_download_url"] = "https://example.org/other.exe",
        }),
    };
    var installed = new Version(1, 9, 2);
    var expected = AppUpdates.FindRelease(release, installed);
    Check(expected is { DownloadUrl: "https://github.com/ai-sharp/sharp-agent-desktop/releases/download/v2.0.0/SharpAgent-Setup.exe" } &&
        AppUpdates.FindRelease(release, new Version(2, 0, 0)) == null, "updates require a newer release and use the fixed repository URL");
    release["prerelease"] = true;
    Check(AppUpdates.FindRelease(release, installed) == null, "prerelease installers are excluded from automatic updates");
    release["prerelease"] = false;
    var folder = Path.Combine(root, "app-update");
    var updates = new AppUpdates(folder, installed);
    using var stop = new CancellationTokenSource();
    var requests = new List<long?>();
    int releaseChecks = 0;
    using var http = new HttpClient(new DownloadHandler(request =>
    {
        if (request.RequestUri?.AbsoluteUri == AppUpdates.LatestUrl)
        {
            releaseChecks++;
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(release.ToJsonString()) };
        }
        Check(request.RequestUri?.AbsoluteUri == expected!.DownloadUrl, "download is scoped to the known installer URL");
        var offset = request.Headers.Range?.Ranges.Single().From;
        requests.Add(offset);
        if (releaseChecks == 1 && offset != null)
        {
            stop.Cancel();
            throw new OperationCanceledException(stop.Token);
        }
        var response = new HttpResponseMessage(offset == null ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(offset == null ? bytes[..4] : bytes[(int)offset.Value..]),
        };
        if (offset != null) response.Content.Headers.ContentRange = new(offset.Value, bytes.Length - 1, bytes.Length);
        return response;
    }));
    try { await updates.PrepareAsync(http, stop.Token); }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    Check(File.ReadAllBytes(Path.Combine(folder, "SharpAgent-Setup.exe.part")).SequenceEqual(bytes[..4]) &&
        !File.Exists(Path.Combine(folder, "SharpAgent-Setup.exe")), "interrupted application exits with a partial installer only");
    Check(await new AppUpdates(folder, installed).PrepareAsync(http, default) == expected && requests.SequenceEqual(new long?[] { null, 4, 4 }),
        "a new application instance resumes the installer at the persisted byte offset");
    using var offline = new HttpClient(new DownloadHandler(_ => throw new InvalidOperationException("A ready update must not contact the network.")));
    Check(await new AppUpdates(folder, installed).PrepareAsync(offline, default) == expected, "a deferred update is offered again even offline");
    var path = Path.Combine(folder, "SharpAgent-Setup.exe");
    File.WriteAllBytes(path, bytes.Select(b => (byte)(b ^ 1)).ToArray());
    Check(await updates.OpenVerifiedAsync(expected!, default) == null, "an altered installer with the expected size is rejected before launch");
}

static async Task LocalIntelligenceChecksAsync(string root)
{
    var working = Path.Combine(root, "research-project");
    var data = Path.Combine(root, "research-data");
    var context = new ToolContext { WorkingDirectory = working, AppFolder = data };
    var path = Path.Combine(working, "notes.md");
    Put(path, "# Project\nUniqueResearchMarker: blue sky\n");
    var tools = new ToolRegistry(context);
    var indexed = await tools.ExecuteAsync(LocalResearchEngine.Name, """{"action":"index"}""", null, default);
    Check(!indexed.IsError, "document index created: " + indexed.Output);
    var found = await tools.ExecuteAsync(LocalResearchEngine.Name, """{"action":"search","query":"UniqueResearchMarker"}""", null, default);
    Check(!found.IsError && found.Output.Contains("notes.md"), "local FTS5 document search");
    var pass = await tools.ExecuteAsync(LocalContractEngine.Name, new JsonObject {
        ["checks"] = new JsonArray(new JsonObject { ["kind"] = "contains", ["path"] = path, ["expected"] = "blue sky" },
                                    new JsonObject { ["kind"] = "exists", ["path"] = path })
    }.ToJsonString(), null, default);
    Check(!pass.IsError && pass.Output.Contains("2/2"), "mandatory contract passes");
    var fail = await tools.ExecuteAsync(LocalContractEngine.Name, new JsonObject {
        ["checks"] = new JsonArray(new JsonObject { ["kind"] = "contains", ["path"] = path, ["expected"] = "not present" })
    }.ToJsonString(), null, default);
    Check(fail.IsError && fail.Output.Contains("0/1"), "mandatory contract failure is an error");
}

static void CacheChecks(string root)
{
    var working = Path.Combine(root, "memory-project");
    var source = Path.Combine(working, "Source.cs");
    Put(source, "class Source {}");
    var cache = Path.Combine(root, "memory-data", "cache");
    var expired = Path.Combine(cache, "expired.txt");
    var excess = Path.Combine(cache, "excess.txt");
    var recent = Path.Combine(cache, "recent.txt");
    Put(expired, "expired");
    Put(excess, "excess");
    Put(recent, "fresh");
    var now = DateTime.UtcNow;
    File.SetLastWriteTimeUtc(expired, now.AddDays(-21));
    File.SetLastWriteTimeUtc(excess, now.AddHours(-1));
    AppCache.Prune(cache, 5, TimeSpan.FromDays(7), nowUtc: now);
    Check(!File.Exists(expired) && !File.Exists(excess) && File.Exists(recent) && File.Exists(source), "cache age, quota and active grace period");

    Put(Path.Combine(working, "SharpAgent.csproj"), "<Project />");
    var scratch = Path.Combine(working, AppPaths.ProjectDataDirectory, "tmp");
    var abandonedRun = VerificationRun();
    var busyRun = VerificationRun();
    var recentRun = VerificationRun();
    var unmarked = Path.Combine(scratch, Guid.NewGuid().ToString("N"));
    var unrelated = Path.Combine(working, "sharp_agent_build_check_old");
    var savedReport = Path.Combine(working, AppPaths.ProjectDataDirectory, "report.json");
    Directory.CreateDirectory(unmarked);
    Directory.CreateDirectory(unrelated);
    Put(savedReport, "{}");
    Put(Path.Combine(recentRun, "recent.log"), "process output");
    using (File.Open(Path.Combine(busyRun, AppCache.VerificationMarker), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        AppCache.CleanupVerificationArtifacts(working, now);
    Check(!Directory.Exists(abandonedRun) && Directory.Exists(busyRun) && Directory.Exists(recentRun) &&
        Directory.Exists(unmarked) && Directory.Exists(unrelated) && File.Exists(savedReport),
        "cleanup only deletes old, marked and unlocked verification runs within the project");

    string VerificationRun()
    {
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(scratch, id);
        var marker = Path.Combine(path, AppCache.VerificationMarker);
        Put(marker, id);
        File.SetLastWriteTimeUtc(marker, now.AddHours(-1));
        return path;
    }
}

static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
}

sealed class DownloadHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(respond(request));
}

public static class ContractFixture
{
    public static int Increment(int value) => checked(value + 1);
}
