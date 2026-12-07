namespace SharpAgent.Agent;

sealed class ServerHistoryView(IReadOnlyList<JsonNode> messages)
{
    internal int Count { get; } = messages.Count;
    internal bool IsUser(int index) => Str(messages[index]["role"]) == "user";
    internal IEnumerable<JsonNode> Range(int start, int end) => messages.Skip(start).Take(end - start);
}

sealed class ServerConversation(SharpServer server, ToolContext context, Func<string, (string Provider, string Model)> resolveModel)
{
    internal const string WorkspaceFiles = "workspace_files";
    internal sealed record LocalReplySource(string RunId, string Text, bool Voice);
    internal sealed record VoicePreparation(string? Corrected, string? Context);
    sealed record Submission(string Id, string Text, IReadOnlyList<Attachment> Attachments, string Provider, string Model, bool Voice,
        string? Effort, bool Fast, string? Project, bool ImproveDictation, string? RetryOf, VoicePreparation? VoiceDraft)
    {
        internal List<string> Uploads { get; } = [];
    }

    readonly List<JsonNode> _history = [];
    readonly Dictionary<string, string> _tools = [];
    readonly HashSet<(string Kind, string Id, int Generation)> _answeredControls = [];
    readonly Dictionary<string, (string Title, DateTimeOffset Started)> _delegates = [];
    readonly StringBuilder _reasoning = new();
    ToolRegistry? _windows;
    string? _title, _activeRun, _cursor, _activeProject;
    DateTimeOffset _started;
    Submission? _pending;
    UsageInfo _usage = new(0, 0, Requests: 0);

    internal SharpServer Session => server;
    internal ToolContext Context => context;
    internal string? ChatPath { get; private set; }
    internal string DisplayTitle => _title ?? Tr("Новый чат", "New chat");
    internal bool IsTemporary { get; set; }
    internal bool WorkMode { get; private set; } = true;
    internal bool CanContinue => _pending != null || _activeRun != null;
    internal bool HasActiveRun => _activeRun != null;
    internal string? ActiveRunId => _activeRun;
    internal SharpServer.VoiceExchange? RecentVoiceContext
    {
        get
        {
            var user = _history.FindLastIndex(message => Str(message["role"]) == "user");
            if (user < 0) return null;
            var question = Str(_history[user]["content"]);
            var answer = _history.Skip(user + 1).LastOrDefault(message => Str(message["role"]) == "assistant");
            return question == null ? null : new(question, Str(answer?["content"]) ?? "");
        }
    }
    internal string? ParentChat { get; set; }
    internal string? LastRunStatus { get; private set; }
    string? _lastRunId;
    int _titleRevision;
    internal string[] NextActions { get; private set; } = [];
    internal string? ProjectFolder { get; set; }
    internal Func<string, string?>? LoadProjectGrant { get; set; }
    internal Action<string, string?>? SaveProjectGrant { get; set; }
    internal string Provider { get; set; } = "";
    internal string Model { get; set; } = "";

    internal async Task SaveSettingsAsync()
    {
        if (ChatPath is not { } id) return;
        var folder = ProjectFolder;
        await server.PatchAsync($"chats/{id}", new { settings = new {
            project_folder = folder ?? "", provider = Provider, model = Model } });
        SaveProjectGrant?.Invoke(id, folder);
    }
    internal IReadOnlyList<JsonNode> History => _history;
    internal ServerHistoryView HistoryView => new(_history);

    internal Func<ConfirmRequest, CancellationToken, Task<bool>>? ConfirmAsync { get; set; }
    internal Func<Clarification, CancellationToken, Task<string>>? ClarifyAsync { get; set; }
    internal event Action? ChatCreated, ChatTitleChanged, ThinkingStarted;
    internal event Action? RunStarted;
    internal event Action? SubmissionAccepted;
    internal event Action<string>? TranscriptCorrected;
    internal event Action? NextActionsChanged;
    internal event Action<string, TimeSpan?, DateTimeOffset, LocalReplySource?>? AssistantText;
    internal event Action<string?, bool>? AssistantDelta;
    internal event Action<ModelProgress>? ProgressReported;
    internal event Action<ToolCallEvent>? ToolCallStarted;
    internal event Action<ToolResultEvent>? ToolCallFinished;
    internal event Action<SubagentUpdate>? SubagentChanged;
    internal event Action<string>? Stopped;
    internal event Action<int, int>? Retrying;

    internal ReplyLanguage ReplyLanguageFor(string? input = null) =>
        LanguageDetector.Detect(input) ?? _history.AsEnumerable().Reverse()
            .Where(item => Str(item["role"]) == "user")
            .Select(item => LanguageDetector.Detect(Str(item["content"]))).FirstOrDefault(language => language != null)
        ?? (UiLanguage.Current.Value.IsRussian ? ReplyLanguage.Russian : ReplyLanguage.English);

    internal string? LastAnswerText() => Str(_history.FindLast(item => Str(item["role"]) == "assistant")?["content"]);
    internal UsageInfo Usage => _usage;

    internal static async Task<List<JsonNode>> ReadRunsAsync(SharpServer server, string chat, CancellationToken ct = default)
    {
        List<JsonNode> history = [];
        for (int offset = 0; offset <= 100000; offset += 100)
        {
            if (await server.GetAsync($"chats/{chat}/runs?offset={offset}", ct) is not JsonArray page) break;
            history.AddRange(page.OfType<JsonObject>());
            if (page.Count < 100) break;
        }
        history.Reverse();
        return history;
    }

    internal async Task OpenAsync(string id)
    {
        if (!Guid.TryParseExact(id, "D", out _)) throw new ApiException(Tr("Чат не найден.", "Chat not found."));
        var chatTask = server.GetAsync($"chats/{id}");
        var runsTask = ReadRunsAsync(server, id);
        await Task.WhenAll(chatTask, runsTask);
        ApplyChat((await chatTask)!);
        JsonNode? latest = null;
        foreach (var run in await runsTask)
        {
            latest = run;
            LastRunStatus = Str(run["status"]);
            _lastRunId = Str(run["id"]);
            _history.Add(UserMessage(run));
            if (Str(run["status"]) is "pending" or "running" or "unknown")
            {
                _activeRun = Str(run["id"]);
                _activeProject = ProjectFolder;
                _started = Date(run["created_at"]) ?? DateTimeOffset.UtcNow;
                continue;
            }
            AddResult(run);
        }
        if (latest != null)
        {
            if (Model.Length == 0)
            {
                Provider = Str(latest["provider"]) ?? "";
                Model = Str(latest["model"]) ?? "";
            }
            ReadMetadata(latest);
        }
    }

    internal async Task ReplaySubagentsAsync(Action<SubagentUpdate> show) =>
        await ReplayPresentationAsync(show);

    internal async Task ReplayPresentationAsync(Action<SubagentUpdate> show, Action<ToolCallEvent>? started = null,
        Action<ToolResultEvent>? finished = null)
    {
        if (HasActiveRun || _lastRunId is not { } id) return;
        var replay = new ServerConversation(server, context, resolveModel);
        replay.SubagentChanged += show;
        replay.ToolCallStarted += started;
        replay.ToolCallFinished += finished;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await server.ReadEventsAsync(id, async (kind, _, data) =>
        {
            if (kind is "subagent.start" or "subagent.complete" ||
                started != null && (kind is "tool.started" or "tool.completed" or "tool.failed"))
                await replay.HandleEventAsync(id, kind, data, timeout.Token);
            return true;
        }, null, timeout.Token);
    }

    void ApplyChat(JsonNode chat)
    {
        ChatPath = Str(chat["id"]);
        _title = Str(chat["title"]);
        IsTemporary = Bool(chat["temporary"]) == true;
        WorkMode = Bool(chat["work_mode"]) != false;
        ProjectFolder = ChatPath is { } id ? LoadProjectGrant?.Invoke(id) : null;
        if (ProjectFolder is { } folder)
        {
            try { ProjectFolder = LocalProjectAccess.Select(context, folder); }
            catch (Exception ex) when (ex is ToolException or IOException or UnauthorizedAccessException or ArgumentException) { ProjectFolder = null; }
        }
        if (chat["settings"] is JsonObject settings)
        {
            // Remote chat settings cannot grant access to this computer.
            Provider = Str(settings["provider"]) ?? "";
            Model = Str(settings["model"]) ?? "";
        }
    }

    internal async Task RenameAsync(string title)
    {
        _titleRevision++;
        try { ApplyChat((await server.PatchAsync($"chats/{ChatPath}", new { title }))!); }
        finally { _titleRevision++; }
    }

    internal async Task SetWorkModeAsync(bool work)
    {
        if (ChatPath != null) ApplyChat((await server.PatchAsync($"chats/{ChatPath}", new { work_mode = work }))!);
        else WorkMode = work;
    }

    internal async Task SaveTemporaryAsync()
    {
        if (ChatPath == null) return;
        ApplyChat((await server.PatchAsync($"chats/{ChatPath}", new { temporary = false }))!);
        ChatTitleChanged?.Invoke();
    }

    internal async Task DiscardTemporaryAsync()
    {
        if (!IsTemporary || _activeRun != null || ChatPath is not { } id || !server.Authenticated) return;
        try { await server.DeleteAsync($"chats/{id}"); }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException) { App.LogError(ex); }
    }

    internal Task RunAsync(string text, IReadOnlyList<Attachment> attachments, string model, CancellationToken ct, bool fromVoice = false,
        string? effort = null, bool fast = false, bool improveDictation = false, string? retryOf = null, VoicePreparation? voiceDraft = null)
    {
        if (CanContinue) throw new ApiException(Tr("В этом чате уже выполняется запрос.", "A request is already running in this chat."));
        var choice = resolveModel(model);
        var project = ProjectFolder is { } folder ? LocalProjectAccess.Select(context, folder) : null;
        _pending = new(Guid.NewGuid().ToString(), text, attachments, choice.Provider, choice.Model, fromVoice, effort, fast, project, improveDictation, retryOf, voiceDraft);
        return ContinueAsync(ct);
    }

    internal async Task ContinueAsync(CancellationToken ct, bool resolveUnknown = false)
    {
        try
        {
            ThinkingStarted?.Invoke();
            if (_activeRun == null && _pending is { } submission)
            {
                if (ChatPath == null)
                {
                    var source = submission.Text.Length > 0 ? submission.Text : submission.Attachments.FirstOrDefault()?.Name ?? DisplayTitle;
                    var title = string.Concat(source.ReplaceLineEndings(" ").Trim().EnumerateRunes().Take(80));
                    var chat = new JsonObject { ["title"] = title, ["temporary"] = IsTemporary, ["work_mode"] = WorkMode };
                    if (ParentChat == null) chat["auto_title"] = true;
                    if (ParentChat != null) chat["parent_chat_id"] = ParentChat;
                    ApplyChat((await server.PostAsync("chats", chat, ct, submission.Id))!);
                    ProjectFolder = submission.Project;
                    Provider = submission.Provider;
                    Model = submission.Model;
                    await SaveSettingsAsync();
                    ChatCreated?.Invoke();
                }
                foreach (var attachment in submission.Attachments.Skip(submission.Uploads.Count))
                {
                    context.GuardSecrets(attachment.Path);
                    context.GuardAppFiles(attachment.Path);
                    submission.Uploads.Add(await server.UploadAsync(attachment, ct));
                }
                var input = submission.Text;
                if (submission.Uploads.Count > 0) input += "\n\n" + AttachmentHeader + string.Join("\n", submission.Uploads);
                var payload = new JsonObject { ["input"] = input, ["model"] = submission.Model, ["provider"] = submission.Provider };
                if (submission.Effort != null || submission.Fast)
                    payload["model_options"] = new JsonObject { ["reasoning_effort"] = submission.Effort, ["fast"] = submission.Fast };
                if (submission.Project != null) payload["local_project"] = true;
                if (submission.Voice) payload["voice"] = true;
                if (submission.ImproveDictation) payload["improve_dictation"] = true;
                if (submission.RetryOf != null) payload["retry_of"] = submission.RetryOf;
                if (submission.VoiceDraft is { } draft)
                {
                    payload["voice_prepared"] = true;
                    payload["corrected_transcript"] = draft.Corrected ?? "";
                    payload["voice_context"] = draft.Context ?? "";
                }
                var run = (await server.PostAsync($"chats/{ChatPath}/runs", payload, ct, submission.Id))!;
                _activeRun = Str(run["id"]) ?? throw new JsonException();
                _lastRunId = _activeRun;
                NextActions = [];
                _activeProject = submission.Project;
                _reasoning.Clear();
                _started = Date(run["created_at"]) ?? DateTimeOffset.UtcNow;
                _history.Add(UserMessage(run, submission.Voice));
                _pending = null;
                SubmissionAccepted?.Invoke();
            }
            if (_activeRun is { } id)
            {
                if (resolveUnknown && LastRunStatus == "unknown")
                {
                    var state = await server.GetAsync($"runs/{id}", ct);
                    if (Str(state?["status"]) == "unknown" && state?["unknown_resolution"] is JsonObject resolution &&
                        Str(resolution["admission_id"]) is { Length: > 0 } admission && int.TryParse(resolution["execution_generation"]?.ToString(), out int generation) &&
                        ConfirmAsync is { } confirm && await confirm(new(
                            Tr("Подтвердить неопределённый исход задачи?", "Acknowledge the uncertain task outcome?"),
                            Tr("Убедитесь, что предыдущая операция больше не выполняется. Запрос не будет автоматически повторён.", "Check that the previous operation is no longer executing. The request will not be replayed automatically."),
                            Tr("Подтвердить исход", "Acknowledge outcome"), Danger: true) { NeedsUserAction = true }, ct))
                        await server.PostAsync($"runs/{id}/resolve-unknown", new { admission_id = admission, execution_generation = generation, confirm = true }, ct);
                }
                await FollowAsync(id, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!server.Authenticated) return;
            var id = _activeRun ?? _pending?.Id;
            if (id != null && ChatPath != null)
            {
                try { await server.PostAsync($"runs/{id}/stop"); }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound && _activeRun == null) { _pending = null; }
            }
            if (_activeRun == null && _pending != null && ChatPath != null && id != null)
            {
                var result = (await server.GetAsync($"runs/{id}"))!;
                _activeRun = id;
                _activeProject = _pending.Project;
                _started = Date(result["created_at"]) ?? DateTimeOffset.UtcNow;
                _history.Add(UserMessage(result, _pending.Voice));
                SubmissionAccepted?.Invoke();
            }
            _pending = null;
            if (_activeRun != null)
            {
                using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await FollowAsync(_activeRun, stopTimeout.Token, stopping: true);
            }
            else Stopped?.Invoke(Tr("Агент остановлен.", "Agent stopped."));
        }
    }

    async Task FollowAsync(string id, CancellationToken ct, bool stopping = false)
    {
        for (int failures = 0; ; )
        {
            try
            {
                var before = (await server.GetAsync($"runs/{id}", ct))!;
                if (Str(before["status"]) == "unknown")
                {
                    LastRunStatus = "unknown";
                    throw new ApiException(StatusText("unknown"));
                }
                if (Str(before["status"]) is not ("pending" or "running"))
                {
                    Finish(before);
                    return;
                }
                if (!stopping && before["pending_controls"] is JsonArray controls)
                    foreach (var control in controls.OfType<JsonObject>())
                        if (Str(control["kind"]) is { } controlKind && (controlKind is "approval" or "clarify"))
                            await HandleEventAsync(id, controlKind + ".request", control, ct);
                await server.ReadEventsAsync(id, async (kind, cursor, data) =>
                {
                    if (!long.TryParse(cursor, out long sequence) || sequence < 0) throw new JsonException("Invalid event cursor.");
                    if (long.TryParse(_cursor, out long previous) && sequence <= previous) return true;
                    if (!stopping) await HandleEventAsync(id, kind, data, ct);
                    _cursor = cursor;
                    failures = 0;
                    return kind is not ("run.completed" or "run.cancelled" or "run.failed" or "run.interrupted" or "run.incomplete" or "run.unknown");
                }, _cursor, ct);
                var result = (await server.GetAsync($"runs/{id}", ct))!;
                if (Str(result["status"]) == "unknown")
                {
                    LastRunStatus = "unknown";
                    throw new ApiException(StatusText("unknown"));
                }
                if (Str(result["status"]) is not ("pending" or "running"))
                {
                    Finish(result);
                    return;
                }
                failures = 0;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && failures < 5 &&
                (ex is HttpRequestException or IOException or JsonException or OperationCanceledException or ApiException { Retryable: true } or ApiException { StatusCode: HttpStatusCode.TooManyRequests }))
            {
                Retrying?.Invoke(++failures, 5);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, failures)), ct);
        }
    }

    async Task HandleEventAsync(string id, string kind, JsonNode? data, CancellationToken ct)
    {
        switch (kind)
        {
            case "run.transcript":
                ApplyTranscript(id, Str(data?["text"]));
                break;
            case "run.started":
                LastRunStatus = "running";
                RunStarted?.Invoke();
                break;
            case "project.request" when _activeProject is { } root && Guid.TryParseExact(Str(data?["id"]), "D", out var actionId):
                var action = await server.PostAsync($"runs/{id}/windows/claim?project={actionId}", ct: ct);
                if (Str(action?["id"]) == actionId.ToString("D") &&
                    Str(action?["kind"]) is ("project_list" or "project_read" or "project_patch" or "project_command") and var operation)
                {
                    var path = Str(action?["path"]) ?? ".";
                    object result;
                    if (operation is "project_list" or "project_read")
                        result = await Task.Run(() => LocalProjectAccess.Read(context, root, operation, path, (int)Long(action?["offset"])), ct);
                    else
                    {
                        if (ConfirmAsync is not { } confirm || Long(action?["lease_ms"]) is not (> 1000 and <= 200_000) ||
                            Str(action?["text"]) is not { Length: > 0 } text) break;
                        using var lease = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        lease.CancelAfter(TimeSpan.FromMilliseconds(Long(action?["lease_ms"]) - 1000));
                        try
                        {
                            result = await LocalProjectAccess.ExecuteAsync(context, root, operation, path, text, (int)Long(action?["seconds"]), confirm, lease.Token, outcome =>
                            {
                                var toolId = "local-" + actionId;
                                ToolCallStarted?.Invoke(new(toolId, PatchTool.Name, "{}"));
                                ToolCallFinished?.Invoke(new(toolId, PatchTool.Name, LocalResearchEngine.Redact(outcome.Output), outcome.IsError, outcome.IsWarning, outcome.Diff)
                                    { Change = outcome.Change, Changes = outcome.Changes });
                            });
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.IsCancellationRequested)
                        { result = new { status = "failed", content = "The Windows operation expired." }; }
                    }
                    try { await server.PostAsync($"runs/{id}/windows/{actionId}", result, ct); }
                    catch (ApiException ex) when (ex.Code == "windows_action_expired") { }
                }
                break;
            case "windows.request" when Guid.TryParseExact(Str(data?["id"]), "D", out var windowsId):
                var windows = await server.PostAsync($"runs/{id}/windows/claim?action={windowsId}", ct: ct);
                if (Str(windows?["id"]) != windowsId.ToString("D") || Str(windows?["kind"]) != "computer" ||
                    windows?["arguments"] is not JsonObject arguments || Long(windows?["lease_ms"]) is not (> 1000 and <= 200_000)) break;
                object computerResult;
                using (var lease = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    lease.CancelAfter(TimeSpan.FromMilliseconds(Long(windows?["lease_ms"]) - 1000));
                    try
                    {
                        if (ConfirmAsync is not { } confirm)
                            computerResult = new { status = "denied", content = "An active Desktop session is required." };
                        else
                        {
                            context.ComputerRun = ct;
                            var outcome = await (_windows ??= new(context)).ExecuteAsync(ComputerTools.Name, arguments.ToJsonString(),
                                request => confirm(request, lease.Token), lease.Token);
                            var image = outcome.Images.FirstOrDefault()?.DataUrl;
                            computerResult = new { status = outcome.IsError ? "failed" : "ok",
                                content = string.Concat(LocalResearchEngine.Redact(outcome.Output).EnumerateRunes().Take(10000)),
                                image = image?[(image.IndexOf(',') + 1)..] };
                        }
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested && lease.IsCancellationRequested)
                    { computerResult = new { status = "failed", content = "The Windows operation expired." }; }
                }
                try { await server.PostAsync($"runs/{id}/windows/{windowsId}", computerResult, ct); }
                catch (ApiException ex) when (ex.Code == "windows_action_expired") { }
                break;
            case "message.delta":
                if (Str(data?["delta"]) is { Length: > 0 } delta) AssistantDelta?.Invoke(delta, false);
                break;
            case "message.interim":
                if ((Str(data?["text"]) ?? Str(data?["content"])) is { Length: > 0 } commentary)
                {
                    _reasoning.Clear();
                    if (Bool(data?["already_streamed"]) == true) AssistantDelta?.Invoke(null, false);
                    ProgressReported?.Invoke(new(Commentary: commentary));
                }
                break;
            case "reasoning.delta":
                if (Str(data?["delta"]) is { Length: > 0 } deltaReasoning)
                    ProgressReported?.Invoke(new(Reasoning: _reasoning.Append(deltaReasoning).ToString()));
                break;
            case "reasoning.available":
                if (Str(data?["text"]) is { Length: > 0 } reasoning)
                {
                    _reasoning.Clear();
                    ProgressReported?.Invoke(new(Reasoning: reasoning));
                }
                break;
            case "tool.started":
                _reasoning.Clear();
                if (Str(data?["tool_call_id"] ?? data?["id"]) is { } tool && Str(data?["name"] ?? data?["tool"]) is { } name)
                {
                    _tools[tool] = name;
                    ToolCallStarted?.Invoke(new(tool, name, (data?["arguments"] ?? data?["args"]) is JsonObject args ? args.ToJsonString() : "{}",
                        Str(data?["preview"])));
                }
                break;
            case "tool.completed":
            case "tool.failed":
                if (Str(data?["tool_call_id"] ?? data?["id"]) is { } key && _tools.Remove(key, out var call))
                {
                    var output = new[] { data?["output"], data?["result"], data?["preview"] }
                        .Select(value => value is JsonObject or JsonArray ? value.ToJsonString() : Str(value))
                        .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
                    ToolCallFinished?.Invoke(new(key, call, output, kind == "tool.failed" || Bool(data?["error"]) == true));
                }
                break;
            case "subagent.start":
                if (Str(data?["subagent_id"] ?? data?["child_session_id"] ?? data?["id"]) is { } child)
                {
                    var title = Str(data?["goal"] ?? data?["title"] ?? data?["task"]) ?? Tr("Субагент", "Subagent");
                    var started = DateTimeOffset.UtcNow;
                    _delegates[child] = (title, started);
                    SubagentChanged?.Invoke(new(child, title, Tr("В работе", "Running"), started) { Model = Str(data?["model"]) });
                }
                break;
            case "subagent.complete":
                if (Str(data?["subagent_id"] ?? data?["child_session_id"] ?? data?["id"]) is { } completed && _delegates.Remove(completed, out var item))
                {
                    bool failed = Bool(data?["failed"]) == true || Str(data?["status"]) is "error" or "failed" or "cancelled" or "interrupted" or "timeout";
                    SubagentChanged?.Invoke(new(completed, item.Title, failed ? Tr("Прервано", "Interrupted") : Tr("Завершено", "Finished"), item.Started,
                        TimeSpan.FromSeconds(Math.Max(0, Double(data?["duration_seconds"]) ?? (DateTimeOffset.UtcNow - item.Started).TotalSeconds)),
                        Str(data?["summary"] ?? data?["output_tail"] ?? data?["output"] ?? data?["result"]), failed) { Model = Str(data?["model"]) });
                }
                break;
            case "approval.request":
            case "clarify.request":
                if (Str(data?["request_id"] ?? data?["prompt_id"]) is not { } request_id ||
                    !int.TryParse(data?["execution_generation"]?.ToString(), out int execution_generation)) break;
                var controlKey = (kind, request_id, execution_generation);
                if (_answeredControls.Contains(controlKey)) break;
                var status = await server.GetAsync($"runs/{id}", ct);
                if (Str(status?["status"]) is not ("pending" or "running") ||
                    status?["pending_controls"] is JsonArray pending && !pending.OfType<JsonObject>().Any(prompt =>
                        Str(prompt["prompt_id"] ?? prompt["request_id"]) == request_id &&
                        Long(prompt["execution_generation"]) == execution_generation)) break;
                try
                {
                    if (kind == "approval.request" && ConfirmAsync != null)
                    {
                        bool allow = await ConfirmAsync(new(Tr("Разрешить действие на сервере?", "Allow action on the server?"),
                            Str(data?["command"] ?? data?["description"]) ?? "", Tr("Разрешить", "Allow")) { NeedsUserAction = true }, ct);
                        await server.PostAsync($"runs/{id}/approval", new { request_id, execution_generation, choice = allow ? "once" : "deny" }, ct);
                        _answeredControls.Add(controlKey);
                    }
                    else if (kind == "clarify.request" && ClarifyAsync != null)
                    {
                        var choices = data?["choices"] is JsonArray values ? values.Select(Str).OfType<string>().ToArray() : [];
                        var answer = await ClarifyAsync(new(Str(data?["question"]) ?? Tr("Уточните запрос", "Clarify the request"), choices), ct);
                        await server.PostAsync($"runs/{id}/clarify", new { request_id, execution_generation, answer }, ct);
                        _answeredControls.Add(controlKey);
                    }
                }
                catch (ApiException ex) when (ex.Code is "approval_expired" or "approval_unavailable") { _answeredControls.Add(controlKey); }
                break;
        }
    }

    void Finish(JsonNode run)
    {
        ApplyTranscript(Str(run["id"]), Str(run["corrected_transcript"]));
        _activeRun = _cursor = _activeProject = null;
        _tools.Clear();
        _answeredControls.Clear();
        foreach (var (child, info) in _delegates)
            SubagentChanged?.Invoke(new(child, info.Title, Tr("Прервано", "Interrupted"), info.Started,
                DateTimeOffset.UtcNow - info.Started, Failed: true));
        _delegates.Clear();
        var status = LastRunStatus = Str(run["status"]);
        var output = AddResult(run);
        ReadMetadata(run);
        if (output != null || status == "completed")
        {
            var completed = Date(run["updated_at"]) ?? DateTimeOffset.UtcNow;
            AssistantText?.Invoke(output ?? "", RunElapsed(run) ?? DateTimeOffset.UtcNow - _started, completed, LocalSource(run));
        }
        if (status != "completed") Stopped?.Invoke(StatusText(status));
    }

    void ApplyTranscript(string? id, string? text)
    {
        if (id == null || string.IsNullOrWhiteSpace(text) || _history.LastOrDefault(message =>
            Str(message[ChatPresentation.MetaField]?["run_id"]) == id) is not { } user ||
            Str(user["content"]) == text) return;
        user[ChatPresentation.MetaField]!["original_transcript"] ??= Str(user["content"]);
        user["content"] = text;
        TranscriptCorrected?.Invoke(text);
    }

    void ReadMetadata(JsonNode run)
    {
        _lastRunId = Str(run["id"]);
        NextActions = ReadNextActions(run);
        if (_lastRunId != null && (Bool(run["metadata_pending"]) == true || Bool(run["metadata_ready"]) == true))
            _ = RefreshMetadataAsync(_lastRunId);
    }

    static string[] ReadNextActions(JsonNode data) =>
        data["next_actions"] is JsonArray items ? items.Select(Str).OfType<string>().Take(3).ToArray() : [];

    async Task RefreshMetadataAsync(string run)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            while (_lastRunId == run && server.Authenticated)
            {
                var revision = _titleRevision;
                if (await server.GetAsync($"runs/{run}/metadata", timeout.Token) is not JsonObject data || _lastRunId != run) return;
                if (Bool(data["metadata_pending"]) == true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(4), timeout.Token);
                    continue;
                }
                if (_titleRevision == revision && Str(data["title"]) is { Length: > 0 } title && title != _title)
                {
                    _title = title;
                    ChatTitleChanged?.Invoke();
                }
                NextActions = ReadNextActions(data);
                NextActionsChanged?.Invoke();
                return;
            }
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or JsonException or OperationCanceledException) { }
    }

    string? AddResult(JsonNode run)
    {
        if (run["usage"] is JsonObject usage) _usage = _usage.Add(UsageInfo.Read(usage));
        var output = Str(run["output"]);
        if (output is { Length: > 0 })
        {
            var message = Message("assistant", output, Date(run["updated_at"]) ?? Date(run["created_at"]));
            if (RunElapsed(run) is { } elapsed) message[ChatPresentation.MetaField]!["elapsed_ms"] = (long)elapsed.TotalMilliseconds;
            if (LocalSource(run) is { } source)
                message[ChatPresentation.MetaField]!["local_reply"] = new JsonObject
                {
                    ["id"] = source.RunId, ["input"] = source.Text, ["voice"] = source.Voice,
                };
            _history.Add(message);
        }
        if (Str(run["status"]) is { } status && status != "completed")
            _history.Add(new JsonObject { [ChatPresentation.MetaField] = new JsonObject { ["status"] = status } });
        return output;
    }

    static LocalReplySource? LocalSource(JsonNode run) =>
        Bool(run["local_reply"]) == true && Str(run["id"]) is { } id && Str(run["input"]) is { } input
            ? new(id, input, Bool(run["voice"]) == true) : null;

    internal static LocalReplySource? SavedLocalSource(JsonNode message) =>
        message[ChatPresentation.MetaField]?["local_reply"] is JsonObject source &&
        Str(source["id"]) is { } id && Str(source["input"]) is { } input
            ? new(id, input, Bool(source["voice"]) == true) : null;

    internal static string StatusText(string? status) => status switch
    {
        "cancelled" => Tr("Агент остановлен.", "Agent stopped."),
        "unknown" => Tr("Сервер уточняет состояние запроса.", "The server is checking the request status."),
        _ => Tr($"Сервер завершил запрос со статусом {status}.", $"The server ended the request with status {status}."),
    };

    const string AttachmentHeader = "Attached workspace files:\n";
    static int AttachmentStart(string input, out string[] files)
    {
        int marker = input.LastIndexOf("\n\n" + AttachmentHeader, StringComparison.Ordinal);
        files = marker < 0 ? [] : input[(marker + 2 + AttachmentHeader.Length)..].Split('\n');
        return marker >= 0 && files.All(file => file.StartsWith("sharp-uploads/", StringComparison.Ordinal) && SharpServer.FileInWorkspace(file) != null)
            ? marker : -1;
    }

    static JsonObject UserMessage(JsonNode run, bool voice = false)
    {
        var input = Str(run["input"]) ?? "";
        int marker = AttachmentStart(input, out var files);
        var original = marker < 0 ? input : input[..marker];
        var corrected = Str(run["corrected_transcript"]) is { Length: > 0 } text ? text : null;
        var message = Message("user", corrected ?? original, Date(run["created_at"]), voice || Bool(run["voice"]) == true);
        message[ChatPresentation.MetaField]!["run_id"] = Str(run["id"]);
        if (corrected != null) message[ChatPresentation.MetaField]!["original_transcript"] = original;
        if (marker >= 0) message[WorkspaceFiles] = new JsonArray(files.Select(file => (JsonNode?)JsonValue.Create(file)).ToArray());
        return message;
    }

    internal static string DisplayInput(string input) =>
        AttachmentStart(input, out var files) is var marker && marker >= 0 ? input[..marker] + "\n" + string.Join("\n", files) : input;

    static DateTimeOffset? Date(JsonNode? value) => DateTimeOffset.TryParse(Str(value), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
    internal static TimeSpan? RunElapsed(JsonNode run) =>
        Date(run["created_at"]) is { } started && Date(run["updated_at"]) is { } finished && finished >= started ? finished - started : null;

    static JsonObject Message(string role, string content, DateTimeOffset? date, bool voice = false) => new()
    {
        ["role"] = role, ["content"] = content,
        [ChatPresentation.MetaField] = new JsonObject { ["sent_at"] = date?.ToString("O"), ["voice"] = voice },
    };
}
