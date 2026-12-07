namespace SharpAgent;

public partial class MainWindow
{
    sealed class ChatRun(ServerConversation agent, Action prepare)
    {
        public readonly CancellationTokenSource Cancellation = new();
        public readonly ServerHistoryView History = agent.HistoryView;
        public readonly List<Action> Events = [];
        public readonly Action Prepare = prepare;
        public Action? Progress;
        public StringBuilder? Delta;
        public bool DeltaUsesTools;
        public TaskCompletionSource? Activated;
        public FrameworkElement? Question, QuestionFocus;
        public Func<string, bool>? AnswerQuestion;
        public TalkTaskStatus Voice { get; init; } = new();
        public ExtraTask? Extra { get; init; }
        public ConfirmRequest? VoicePermission;
        public bool VoicePermissionAnnounced;
        public bool DiscardTemporary;
        public ComputerRun? Computer;
    }

    sealed class ComputerRun
    {
        public string Status = "";
        public ComputerUseOverlay.ToolActivity? Activity;
        public string? Detail, Reasoning, ToolId;
        public StringBuilder? Draft;
        public object? Stream;
    }

    readonly Dictionary<ServerConversation, ChatRun> _runs = [];
    readonly Dictionary<string, ServerConversation> _recoverableChats = [];
    readonly Dictionary<string, (string Message, ErrorFix Fix)> _chatErrors = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, (string Text, Attachment[] Files)> _chatDrafts = new(StringComparer.OrdinalIgnoreCase);
    ComputerUseOverlay? _computerOverlay;
    ChatRun? _computerRun;
    ChatRun? CurrentRun => _agent != null ? _runs.GetValueOrDefault(_agent) : null;
    CancellationTokenSource? _cts => CurrentRun?.Cancellation;
    bool AnyRunning => _runs.Count > 0;

    ServerConversation CreateAgent(bool temporary = false, bool inheritWorkspace = false)
    {
        var context = new ToolContext
        {
            WorkingDirectory = inheritWorkspace ? _toolContext.WorkingDirectory : _config.WorkingDirectory,
            AppFolder = _toolContext.AppFolder,
            InstallationFolder = _toolContext.InstallationFolder,
            LogsFolder = _toolContext.LogsFolder,
            SandboxRoot = _toolContext.SandboxRoot,
            ComputerUse = _toolContext.ComputerUse,
            GenerateImage = _toolContext.GenerateImage,
            FileAccess = _toolContext.FileAccess,
        };
        var agent = new ServerConversation(_server!, context, ResolveServerModel)
            { IsTemporary = temporary, ProjectFolder = inheritWorkspace ? _agent.ProjectFolder : null,
                Provider = _selectedProvider, Model = _selectedModel };
        var account = _state.ChatAccount;
        if (account != null && _localProjectEnabled)
        {
            agent.LoadProjectGrant = id => _state.LocalProjects?.GetValueOrDefault(account + " " + id);
            agent.SaveProjectGrant = (id, folder) =>
            {
                if (agent.Session != _server || _state.ChatAccount != account) return;
                var grants = _state.LocalProjects ??= new();
                var key = account + " " + id;
                if (folder == null) grants.Remove(key);
                else grants[key] = folder;
                if (!_state.Save()) ShowToast(Tr("Не удалось сохранить разрешение на папку.", "Could not save the folder permission."), ToastKind.Warning);
            };
        }
        agent.ConfirmAsync = (request, ct) => Dispatcher.CheckAccess() ? ConfirmTaskAsync(agent, request, ct)
            : Dispatcher.InvokeAsync(() => ConfirmTaskAsync(agent, request, ct)).Task.Unwrap();
        agent.ClarifyAsync = (question, ct) => AskClarificationAsync(agent, question, ct);
        agent.AssistantText += (text, elapsed, sentAt, localReply) =>
        {
            if (_runs.TryGetValue(agent, out var run))
            {
                if (elapsed != null) run.Voice.Report = VoiceDetail(text);
                if (run.Computer is { } computer && VoiceDetail(text) is { } detail)
                    SetComputerProgress(run, computer.Draft == null ? Tr("Сообщение агента", "Agent message") : computer.Status,
                        detail, streaming: true);
            }
            Publish(agent, () => OnAssistantText(text, elapsed, sentAt, localReply));
        };
        agent.AssistantDelta += (text, usesTools) => PublishDelta(agent, text, usesTools);
        agent.TranscriptCorrected += text => Publish(agent, () =>
        {
            _chatView.UpdateTranscript?.Invoke(text);
            SyncCompactChat();
        });
        agent.ProgressReported += progress =>
        {
            if (_runs.TryGetValue(agent, out var run))
            {
                if (run.Computer is { } computer)
                {
                    if (!string.IsNullOrWhiteSpace(progress.Reasoning)) computer.Reasoning = ComputerStreamPreview(progress.Reasoning);
                    if (!string.IsNullOrWhiteSpace(progress.Commentary))
                    {
                        var message = ComputerStreamPreview(progress.Commentary);
                        var detail = computer.Reasoning == null ? message : message == null ? computer.Reasoning : computer.Reasoning + "\n\n" + message;
                        SetComputerProgress(run, Tr("Сообщение агента", "Agent message"), detail, streaming: true);
                    }
                    else if (computer.Draft == null && !string.IsNullOrWhiteSpace(progress.Reasoning))
                        SetComputerProgress(run, Tr("Рассуждаю…", "Reasoning…"), computer.Reasoning, streaming: true);
                }
            }
            Publish(agent, () => OnModelProgress(progress), progress: string.IsNullOrWhiteSpace(progress.Commentary));
        };
        agent.ToolCallStarted += call =>
        {
            if (_runs.TryGetValue(agent, out var run))
            {
                if (call.Name == "update_plan")
                    run.Voice.PendingPlans[call.Id] = ChatPresentation.PlanItems(ParseObject(call.ArgumentsJson));
                if (ComputerTools.IsControl(call.Name))
                {
                    run.Computer ??= new();
                    ShowComputerTool(run, call);
                    UpdateComputerUseOverlay(run);
                }
            }
            Publish(agent, () => OnToolCallStarted(call));
        };
        agent.ToolCallFinished += result =>
        {
            if (_runs.TryGetValue(agent, out var run))
            {
                if (run.Voice.PendingPlans.Remove(result.Id, out var plan) && !result.IsError)
                {
                    UpdateTalkPlan(agent, run.Voice, plan);
                    if (run.Extra is { } extra) SetExtraPlan(extra, plan);
                }
                if (run.Computer is { ToolId: { } id } computer && id == result.Id)
                {
                    computer.ToolId = null;
                    SetComputerProgress(run, Tr("Действие завершено", "Action finished"), computer.Detail, activity: computer.Activity);
                }
            }
            long finishedAt = Environment.TickCount64;
            Publish(agent, () => OnToolCallFinished(result, finishedAt));
        };
        agent.SubagentChanged += update => Publish(agent, () => OnSubagentChanged(update));
        agent.ThinkingStarted += () =>
        {
            SetComputerPhase(agent, Tr("Думаю…", "Thinking…"));
            Publish(agent, ShowThinking);
        };
        agent.Stopped += text =>
        {
            if (_runs.TryGetValue(agent, out var run)) run.Voice.Failure = VoiceDetail(text, 350) ?? Tr("Работа прервана.", "The task was interrupted.");
            Publish(agent, () => ShowStop(text));
        };
        agent.Retrying += (attempt, total) =>
        {
            SetComputerPhase(agent, Tr($"Переподключение {attempt}/{total}", $"Reconnecting {attempt}/{total}"));
            Publish(agent, () => ShowReconnect(attempt, total));
        };
        agent.ChatTitleChanged += () => SyncChat(agent, touched: false);
        agent.NextActionsChanged += () =>
        {
            if (_agent != agent) return;
            RenderNextActions();
            UpdateSendButton();
        };
        agent.SubmissionAccepted += () => SyncChat(agent, touched: true);
        agent.ChatCreated += () =>
        {
            if (_agent == agent)
            {
                _state.CurrentChat = Path.GetFileName(agent.ChatPath);
                _state.Save();
                UpdateExtraTasksButton();
            }
            SyncChat(agent, touched: false);
        };
        return agent;
    }

    async Task<bool> ConfirmTaskAsync(ServerConversation agent, ConfirmRequest request, CancellationToken ct)
    {
        if (!request.RequiresPrompt(_confirmationMode)) return true;
        var run = _runs[agent];
        run.VoicePermission = request;
        run.VoicePermissionAnnounced = false;
        RefreshComputerProgress(run);
        try
        {
            if (run.Extra == null) await WaitForActiveChatAsync(agent, ct);
            return await ConfirmAsync(request, ct);
        }
        finally
        {
            run.VoicePermission = null;
            RefreshComputerProgress(run);
        }
    }

    ServerConversation? RunningChat(string path) =>
        _runs.Keys.FirstOrDefault(agent => agent.ChatPath is { } file && path == file);

    void UpdateComputerUseOverlay(ChatRun? preferred = null)
    {
        var previous = _computerRun;
        _computerRun = preferred ?? _runs.Values.FirstOrDefault(run => run.Computer != null);
        if (_computerRun is { } active)
        {
            _computerOverlay ??= new(Dispatcher, () =>
            {
                if (_computerRun is not { } run || run.Cancellation.IsCancellationRequested) return;
                if (CurrentRun == run) StopAgent();
                else run.Cancellation.Cancel();
            });
            RefreshComputerProgress(active, immediately: active != previous);
        }
        else
        {
            _computerOverlay?.Dispose();
            _computerOverlay = null;
        }
    }

    string? ComputerStreamPreview(string? text) => VoiceDetail(text) is { Length: >= 8 } preview ? preview : null;

    void ShowComputerTool(ChatRun run, ToolCallEvent call)
    {
        var computer = run.Computer!;
        computer.ToolId = call.Id;
        computer.Draft = null;
        var name = call.Name == "run_command" ? "exec_command" : call.Name;
        var (glyph, label) = Describe(name, call.ArgumentsJson);
        var command = name == "exec_command" ? VoiceDetail(CommandText(call.ArgumentsJson)) : null;
        var subject = DescribeToolSubject(name, call.ArgumentsJson, command, forOverlay: true);
        SetComputerProgress(run, ToolStatus(call) ?? label, computer.Reasoning ?? computer.Detail,
            activity: new(glyph, label, subject.Text, subject.File != null));
    }

    void SetComputerPhase(ServerConversation agent, string status)
    {
        if (!_runs.TryGetValue(agent, out var run) || run.Computer is not { } computer) return;
        computer.ToolId = null;
        computer.Draft = null;
        computer.Reasoning = null;
        SetComputerProgress(run, status);
    }

    void SetComputerProgress(ChatRun run, string status, string? detail = null, bool streaming = false, ComputerUseOverlay.ToolActivity? activity = null)
    {
        var computer = run.Computer!;
        if (status != computer.Status || !streaming) computer.Stream = null;
        if (streaming) computer.Stream ??= new();
        computer.Status = status;
        computer.Activity = activity;
        computer.Detail = detail;
        RefreshComputerProgress(run);
    }

    void RefreshComputerProgress(ChatRun run, bool immediately = false)
    {
        if (_computerRun != run || run.Computer is not { } computer || _computerOverlay is not { } overlay) return;
        if (run.VoicePermission is { } request)
            overlay.SetProgress(Tr("Ожидаю подтверждения…", "Waiting for confirmation…"), text: VoiceDetail(request.Title), immediately: true);
        else if (run.Question != null)
            overlay.SetProgress(Tr("Ожидаю ответа…", "Waiting for your reply…"), computer.Activity, immediately: true);
        else overlay.SetProgress(computer.Status, computer.Activity, computer.Detail, immediately, computer.Stream);
    }

    void SelectChat(ServerConversation agent)
    {
        if (_agent != agent)
        {
            _extraTaskWindow?.Close();
            EndTalk();
            _localPlaybackStop?.Cancel();
        }
        bool leavingTemporary = _agent.IsTemporary && _agent != agent;
        var abandoned = leavingTemporary ? CurrentRun : null;
        if (leavingTemporary)
        {
            _talkTasks.Remove(_agent);
            if (abandoned != null) abandoned.DiscardTemporary = true;
            else _ = _agent.DiscardTemporaryAsync();
        }
        if (!_agent.IsTemporary)
        {
            var previous = _agent.ChatPath ?? "";
            var text = ComposerDraft;
            if (text.Length > 0 || _pendingAttachments.Count > 0)
                _chatDrafts[previous] = (text.ReplaceLineEndings("\n"), _pendingAttachments.ToArray());
            else _chatDrafts.Remove(previous);
        }
        if (_agent != agent)
        {
            _agent = agent;
            _toolContext = agent.Context;
        }
        ApplyWorkDir();
        _selectedProvider = agent.Provider;
        _selectedModel = agent.Model;
        UpdateModelButton();
        abandoned?.Cancellation.Cancel();
        if (leavingTemporary && VoiceShown) CancelVoice();
        var draft = agent.IsTemporary ? default : _chatDrafts.GetValueOrDefault(agent.ChatPath ?? "");
        ComposerDraft = draft.Text ?? "";
        _pendingAttachments.Clear();
        if (draft.Files != null) _pendingAttachments.AddRange(draft.Files);
        RenderPendingAttachments();
        _state.CurrentChat = Path.GetFileName(agent.ChatPath);
        RenderCurrentChat();
        if (_talkTasks.ContainsKey(agent)) _ = Dispatcher.InvokeAsync(StartQueuedTalkTask);
    }

    void PublishDelta(ServerConversation agent, string? text, bool usesTools)
    {
        if (!_runs.TryGetValue(agent, out var run)) return;
        if (run.Computer is { } computer)
        {
            if (text == null) computer.Draft = null;
            else if (text.Length > 0)
            {
                var draft = (computer.Draft ??= new()).Append(text);
                SetComputerProgress(run, Tr("Пишу…", "Writing…"), ComputerStreamPreview(draft.ToString()), streaming: true);
            }
        }
        if (run.Extra != null) return;
        if (text == null)
        {
            Publish(agent, () => OnAssistantDelta(null, false));
            return;
        }
        else
        {
            if (run.Progress is { } latest) run.Events.Add(latest);
            run.Progress = null;
            (run.Delta ??= new()).Append(text);
            run.DeltaUsesTools |= usesTools;
        }
        if (_agent == agent) OnAssistantDelta(text, usesTools);
    }

    void FlushDelta(ChatRun run)
    {
        if (run.Delta is not { } delta) return;
        var text = delta.ToString();
        bool usesTools = run.DeltaUsesTools;
        run.Events.Add(() => OnAssistantDelta(text, usesTools));
        run.Delta = null;
        run.DeltaUsesTools = false;
    }

    void Publish(ServerConversation agent, Action action, bool progress = false)
    {
        if (!_runs.TryGetValue(agent, out var run) || run.Extra != null) return;
        FlushDelta(run);
        if (progress) run.Progress = action;
        else
        {
            if (run.Progress is { } latest) run.Events.Add(latest);
            run.Progress = null;
            run.Events.Add(action);
        }
        if (_agent == agent) action();
    }

    void RestoreRunningChat()
    {
        if (CurrentRun is not { } run) return;
        _suppressAnimation = true;
        try
        {
            run.Prepare();
            StartProgress();
            foreach (var action in run.Events) action();
            run.Progress?.Invoke();
            if (run.Delta is { } delta) OnAssistantDelta(delta.ToString(), run.DeltaUsesTools);
            _draftTimer?.Stop();
            if (_draftText.Length > 0) RenderDraft();
        }
        finally { _suppressAnimation = false; }
        UpdateWorkStatus();
        run.Activated?.TrySetResult();
        run.Activated = null;
    }

    async Task WaitForActiveChatAsync(ServerConversation agent, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (_agent == agent && ActiveChatWindow.IsVisible)
            {
                if (_chatOperation is not { IsCompleted: false } operation) return;
                await operation.WaitAsync(ct);
                continue;
            }
            var run = _runs[agent];
            var ready = run.Activated ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            RenderChatList();
            await ready.Task.WaitAsync(ct);
        }
    }

    void ReportRunError(ServerConversation agent, string message, ErrorFix fix)
    {
        if (agent.Session != _server) return;
        if (_runs.TryGetValue(agent, out var run)) run.Voice.Failure = VoiceDetail(message, 350) ?? Tr("Ошибка выполнения.", "The task encountered an error.");
        if (agent.ChatPath is { } path) _chatErrors[path] = (message, fix);
        if (_agent == agent) AddError(message, fix);
    }
}
