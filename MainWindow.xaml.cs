using System.Windows.Shell;

namespace SharpAgent;

public partial class MainWindow
{
    ToolContext _toolContext = new()
    {
        AppFolder = AppPaths.AppFolder,
        InstallationFolder = !PathHelper.IsInside(AppPaths.AppFolder, AppContext.BaseDirectory) ? Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) : null,
        LogsFolder = AppPaths.LogsFolder,
        ComputerUse = true,
    };
    readonly UiState _state = UiState.Load();
    readonly PathRefs _paths;
    readonly ChatLinks _links;
    readonly MarkdownRenderer _markdown;
    readonly DispatcherTimer _subagentTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer _cacheTimer = new() { Interval = TimeSpan.FromHours(6) };
    AppConfig _config = null!;
    ServerConversation _agent = null!;
    ConfirmationMode _confirmationMode;

    public MainWindow()
    {
        ApplyTheme();
        InitializeComponent();
        PlatformStatus.Text = $"Windows-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";
        ChatTextSize.Extra = _state.LargeChatText ? 1 : 0;
        InputBox.FontSize = 14 + ChatTextSize.Extra;
        _paths = new(() => _toolContext.WorkingDirectory, path =>
        {
            try
            {
                var full = _toolContext.Resolve(path);
                _toolContext.GuardSecrets(full);
                _toolContext.GuardAppFiles(full);
                return true;
            }
            catch (Exception ex) when (ex is ToolException or IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        });
        _links = new(this, _paths, OpenInApp);
        _markdown = new(_links.Markdown with { WorkspaceLink = ServerFileLink });
        ChatScroll.PreviewMouseWheel += ChatScroll_PreviewMouseWheel;
        Action<string, bool> notice = (text, error) => ShowToast(text, error ? ToastKind.Error : ToastKind.Info);
        FileActions.Notify += notice;
        Closed += (_, _) =>
        {
            foreach (var extra in _runs.Values.Where(run => run.Extra != null).ToArray()) extra.Cancellation.Cancel();
            EndTalk();
            StopAppUpdates();
            _localPlaybackStop?.Cancel();
            ReleasePlaybackVoice();
            _voiceDucking.Dispose();
            _voiceInstall?.Cancel();
            _cacheTimer.Stop();
            _recorder?.Cancel();
            CloseOfficePreview();
            _computerOverlay?.Dispose();
            _computerOverlay = null;
            _computerRun = null;
            FileActions.Notify -= notice;
            var compact = _compactChat;
            _compactChat = null;
            compact?.Close();
        };
        _subagentTimer.Tick += (_, _) => UpdateSubagentTimes();
        _cacheTimer.Tick += (_, _) => _ = Task.Run(AppCache.Maintain);
        _playbackIdle.Tick += (_, _) => ReleasePlaybackVoice();
        _voiceTimer.Tick += (_, _) => OnVoiceTick();
        _talkTimer.Tick += (_, _) => OnTalkTick();
        RestoreWindowPlacement();
    }

    // The installed build keeps its data in %LOCALAPPDATA%, not next to the program.
    static string FolderKind => AppPaths.IsInstalled ? Tr("данных", "data") : Tr("программы", "application");

    static Visibility VisibleIf(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    static bool IsShown(UIElement element) => element.Visibility == Visibility.Visible;

    static void SetHint(FrameworkElement element, string hint)
    {
        element.ToolTip = hint;
        AutomationProperties.SetName(element, hint);
    }

    async void Window_Loaded(object s, RoutedEventArgs e)
    {
        if (_agent != null) return;
        _config = AppConfig.Load();
        _server = new(SharpServer.ParseAddress(SharpServer.DefaultAddress));
        _agent = CreateAgent();
        _toolContext = _agent.Context;
        ApplyConfig();
        UpdateConfirmationMode();
        ApplySidebar();
        _ = Task.Run(AppCache.Maintain);
        _cacheTimer.Start();
        if (_config.LoadError != null)
            FolderBanner("env", Tr("Не удалось прочитать файл настроек .env", "Could not read the .env settings file"), Tr("Пока действуют настройки по умолчанию, а сеть отключена, чтобы запросы не прошли мимо выбранного VPN или прокси. Причина: ", "Default settings are in effect. Networking is disabled to keep requests from bypassing your VPN or proxy. Reason: ") + _config.LoadError);
        if (!AppPaths.IsWritable(AppPaths.AppFolder))
            FolderBanner("readonly", Tr($"Папка {FolderKind} недоступна для записи", $"The {FolderKind} folder is read-only"), Tr("Настройки и переписка не сохранятся. ", "Settings and conversations cannot be saved. ") +
                (AppPaths.IsInstalled ? Tr("Проверьте права доступа к этой папке.", "Check the permissions for this folder.") : Tr("Перенесите папку Sharp Agent, например, на Рабочий стол.", "Move the Sharp Agent folder to a location you can write to, such as the Desktop.")));
        UpdateSendButton();
        await ConnectOnStartupAsync();
        _ = CheckAppUpdateAsync();
        void FolderBanner(string key, string title, string text) =>
            ShowBanner(key, Glyphs.Warning, title, text, Tr("Открыть папку", "Open folder"), () => FileActions.OpenFolder(AppPaths.AppFolder), true);
    }

    void Window_Closing(object? s, CancelEventArgs e)
    {
        if (_installingUpdate) return;
        e.Cancel = true;
        SaveState();
        _updateOffered = false;
        ArmAppUpdateOffer();
        Dispatcher.InvokeAsync(() => { if (IsVisible) Hide(); });
    }

    void SaveState()
    {
        _state.Window = CapturePlacement();
        _state.Draft = _agent?.IsTemporary != true && ComposerDraft is { Length: > 0 } draft ? draft.ReplaceLineEndings("\n") : null;
        _state.CurrentChat = Path.GetFileName(_agent?.ChatPath);
        _state.Save();
    }

    void ApplyConfig()
    {
        UiLanguage.Current.Value.Apply(_config.RussianLanguage);
        AppNetwork.Apply(_config.Network);
        _toolContext.SandboxRoot = _config.Sandbox ? AppPaths.AppFolder : null;
        ApplyWorkDir();
        ApplyProvider();
        ModeText.Text = Tr("Сервер", "Server");
        ModeIcon.Text = Glyphs.Laptop;
        SetHint(ModePill, Tr("Выполнение на сервере. Открыть настройки.", "Server execution. Open settings."));
        UpdateSendButton();
    }

    public void ApplyTheme()
    {
        if (!Theme.Apply(Application.Current.Resources, _state.Theme)) return;
        WindowEffects.ApplyFrame(this, ((SolidColorBrush)Theme.Line).Color);
    }

    string? SaveEnv(Dictionary<string, string?> values)
    {
        try
        {
            if (!File.Exists(AppPaths.EnvPath)) File.WriteAllText(AppPaths.EnvPath, AppConfig.EnvTemplate);
            DotEnv.Save(AppPaths.EnvPath, values, AppPaths.ProtectSecrets);
            _config = AppConfig.Load();
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
    }

    void ApplyWorkDir()
    {
        var local = _localProjectEnabled ? _agent?.ProjectFolder : null;
        _toolContext.WorkingDirectory = local ?? _config.WorkingDirectory;
        UpdateSendButton();
        FolderText.Text = local != null ? Path.GetFileName(Path.TrimEndingDirectorySeparator(local))
            : _workspaceTitle.Length > 0 ? _workspaceTitle : Tr("Сервер", "Server");
        SetHint(FolderButton, local ?? Tr($"Рабочее пространство сервера: {FolderText.Text}", $"Server workspace: {FolderText.Text}"));
    }
    async void FolderButton_Click(object s, RoutedEventArgs e)
    {
        if (_agent.CanContinue || ChatFileBusy) return;
        if (!_localProjectEnabled)
        {
            ShowToast(Tr("Для этого аккаунта сервер не включил выбор папки на ПК.", "The server has not enabled local folder selection for this account."));
            return;
        }
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Tr("Выберите папку проекта для работы агента", "Choose a project folder for the agent"),
            InitialDirectory = Directory.Exists(_toolContext.WorkingDirectory) ? _toolContext.WorkingDirectory : null
        };
        if (dialog.ShowDialog(this) != true) return;
        var agent = _agent;
        var previous = agent.ProjectFolder;
        try { agent.ProjectFolder = LocalProjectAccess.Select(_toolContext, dialog.FolderName); await agent.SaveSettingsAsync(); }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException or JsonException)
        { agent.ProjectFolder = previous; ShowToast(ex.Message, ToastKind.Error); return; }
        catch (ToolException ex) { ShowToast(ex.Message, ToastKind.Warning); return; }
        ApplyWorkDir();
        SaveState();
    }

    async void UseServerWorkDir_Click(object s, RoutedEventArgs e)
    {
        if (_agent.CanContinue || ChatFileBusy) return;
        var agent = _agent;
        var previous = agent.ProjectFolder;
        agent.ProjectFolder = null;
        try { await agent.SaveSettingsAsync(); }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException or JsonException)
        { agent.ProjectFolder = previous; ShowToast(ex.Message, ToastKind.Error); return; }
        ApplyWorkDir();
        SaveState();
    }
    void OpenWorkDir_Click(object s, RoutedEventArgs e)
    {
        if (!Directory.Exists(_toolContext.WorkingDirectory))
        {
            ShowToast(Tr("Эта папка больше недоступна.", "This folder is no longer available."), ToastKind.Warning);
            return;
        }
        FileActions.OpenFolder(_toolContext.WorkingDirectory);
    }

    void ModePill_Click(object s, RoutedEventArgs e) => ShowSettings();

    static string ConfirmationLabel(ConfirmationMode mode) => mode switch
    {
        ConfirmationMode.AutoApprove => Tr("Подтверждать за меня", "Approve for me"),
        ConfirmationMode.FullAccess => Tr("Полный доступ", "Full access"),
        _ => Tr("Спрашивать меня", "Ask me"),
    };

    void ConfirmationButton_Click(object s, RoutedEventArgs e) => PickChoice(ConfirmationButton,
        Enum.GetValues<ConfirmationMode>().Select(mode => (mode, ConfirmationLabel(mode))).ToArray(), _confirmationMode, mode =>
        {
            if (mode == _confirmationMode) return;
            if (mode == ConfirmationMode.FullAccess && !DarkDialog.Ask(this, Tr("Включить полный доступ?", "Enable full access?"),
                    Tr("Агент сможет выполнять команды и работать с файлами без запросов на разрешение. При следующем запуске программы запросы снова включатся.",
                        "The agent can run commands and work with files without asking for permission. Prompts return when you restart the app."),
                    Tr("Включить", "Enable"), danger: true)) return;
            _confirmationMode = mode;
            UpdateConfirmationMode();
        });

    void UpdateConfirmationMode()
    {
        bool full = _confirmationMode == ConfirmationMode.FullAccess;
        ConfirmIcon.Text = full ? Glyphs.Warning : Glyphs.Shield;
        ConfirmLabel.Text = ConfirmationLabel(_confirmationMode);
        ConfirmLabel.Paint(ForegroundProperty, full ? "Warning" : "TextDim");
        ConfirmIcon.Paint(ForegroundProperty, full ? "Warning" : "TextDim");
        ConfirmationButton.ToolTip = _confirmationMode switch
        {
            ConfirmationMode.AutoApprove => Tr("Обычные действия подтверждаются автоматически. Для доступа вне проекта и управления компьютером агент спросит разрешение.",
                "Routine actions are approved automatically. The agent asks before accessing paths outside the project or using the computer."),
            ConfirmationMode.FullAccess => Tr("Действия агента выполняются без запросов на разрешение.", "Agent actions run without permission prompts."),
            _ => Tr("Агент показывает запросы на разрешение.", "The agent shows permission prompts."),
        };
        AutomationProperties.SetName(ConfirmationButton, Tr($"Режим подтверждений: {ConfirmLabel.Text}", $"Confirmation mode: {ConfirmLabel.Text}"));
    }

    Task<bool> ConfirmAsync(ConfirmRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SetTaskbar(TaskbarItemProgressState.Paused);
        var owner = ActiveChatWindow;
        WindowEffects.Flash(owner);
        bool allowed = DarkDialog.Ask(owner, request.Title, request.Note ?? "", request.Action, request.CancelAction ?? Tr("Отклонить", "Decline"), request.Danger, request.Subject, true, ct);
        SetTaskbar(TaskbarItemProgressState.Indeterminate);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(allowed);
    }

    enum ComposerAction { Send, Resume, StartTalk, EndTalk }
    ComposerAction _composerAction;

    void Send_Click(object s, RoutedEventArgs e) => UseComposerAction();

    void UseComposerAction()
    {
        if (_composerAction == ComposerAction.EndTalk) EndTalk();
        else if (_composerAction == ComposerAction.StartTalk) _ = StartTalkAsync();
        else if (_composerAction == ComposerAction.Resume) _ = RetryAsync();
        else _ = SendAsync();
    }

    void Stop_Click(object s, RoutedEventArgs e) => StopAgent();

    void StopAgent()
    {
        _talkTasks.Remove(_agent, out var tasks);
        if (_talk is { } session)
        {
            session.Turn?.Cancel();
            ClearTalkRetry(session);
        }
        RestoreQueuedTalkDrafts(_talk, tasks);
        CancelCurrentRun();
    }

    void CancelCurrentRun()
    {
        _cts?.Cancel();
        StopButton.IsEnabled = false;
        UpdateChangesPill();
        UpdateCompactAction();
    }

    void InputBox_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        e.Handled = true;
        _ = SendAsync();
    }

    void InputBox_TextChanged(object s, TextChangedEventArgs e)
    {
        UpdateInputHint();
        if (_compactChat == null) ComposerDraftChanged();
    }

    void UpdateInputHint() => InputHint.Visibility = VisibleIf(InputBox.Text.Length == 0 && IsShown(InputBox));

    bool _composerHasText;

    void ComposerDraftChanged()
    {
        bool hasText = !string.IsNullOrWhiteSpace(ComposerDraft);
        if (_composerHasText != hasText) UpdateSendButton();
    }

    void UpdateSendButton()
    {
        var loading = UpdateComposerLoading();
        _composerHasText = !string.IsNullOrWhiteSpace(ComposerDraft);
        bool running = _cts != null, hasDraft = _composerHasText || _pendingAttachments.Count > 0;
        bool resume = !running && _talk == null && _agent?.CanContinue == true;
        bool endTalk = _talk != null && !hasDraft;
        bool startTalk = !hasDraft && !endTalk && !resume;
        bool showSend = !VoiceShown && (!running || _talk != null);
        SendButton.Visibility = VisibleIf(showSend);
        StopButton.Margin = running && showSend ? new(0, 0, 4, 0) : new(0);
        SendButton.IsEnabled = endTalk || (startTalk ? !_talkClosing && MicButton.IsEnabled
            : (loading == null || _talk != null && !ChatFileBusy) && (hasDraft || resume));
        _composerAction = endTalk ? ComposerAction.EndTalk : resume ? ComposerAction.Resume : startTalk ? ComposerAction.StartTalk : ComposerAction.Send;
        SendButton.Content = resume ? Glyphs.Play : Glyphs.Send;
        SendButton.ContentTemplate = _composerAction switch
        {
            ComposerAction.StartTalk => (DataTemplate)FindResource("TalkStartIcon"),
            ComposerAction.EndTalk => (DataTemplate)FindResource("TalkEndIcon"),
            _ => null,
        };
        var label = endTalk ? Tr("Закончить голосовой разговор", "End voice conversation")
            : resume ? Tr("Продолжить задачу", "Resume task") : startTalk ? Tr("Говорить", "Talk") : Tr("Отправить", "Send");
        SendButton.ToolTip = endTalk ? label + " (Esc)" : startTalk ? label : loading ?? (resume ? Tr("Продолжить задачу (Enter)", "Resume task (Enter)") : Tr("Отправить (Enter). Новая строка — Shift+Enter", "Send (Enter). New line: Shift+Enter"));
        AutomationProperties.SetName(SendButton, label);
        NextActionPanel.Visibility = VisibleIf(_agent?.WorkMode == true && _config.SuggestNextActions && _cts == null && !hasDraft && !VoiceShown && NextActionPanel.Children.Count > 0);
        UpdateCompactAction();
    }

    void UpdateComposerButtons()
    {
        bool voice = VoiceShown, running = _cts != null;
        StopButton.Visibility = VisibleIf(running);
        StopButton.ToolTip = voice || _talk != null ? Tr("Остановить агента", "Stop agent") : Tr("Остановить агента (Esc)", "Stop agent (Esc)");
        MicButton.Visibility = VisibleIf(!voice && !running && _talk == null && !_talkClosing);
        UpdateSendButton();
    }

    async Task SendAsync()
    {
        if (_talk is { } talk)
        {
            if (ChatFileBusy) return;
            var draft = ComposerDraft.Trim().ReplaceLineEndings("\n");
            if (draft.Length == 0 && _pendingAttachments.Count == 0) return;
            if (!talk.Input.Writer.TryWrite(new(draft, _pendingAttachments.ToArray(), true)))
            {
                ShowToast(Tr("Очередь речи заполнена.", "Speech queue is full."), ToastKind.Warning);
                return;
            }
            ComposerDraft = "";
            ClearPendingAttachments();
            return;
        }
        if (ChatSubmitBusy) return;
        if (_cts != null)
        {
            ShowToast(Tr("Агент ещё работает. Дождитесь ответа или остановите его (Esc)", "The agent is still working. Wait for the response or stop it (Esc)."), ToastKind.Warning);
            return;
        }
        var text = ComposerDraft.Trim().ReplaceLineEndings("\n");
        var attachments = _pendingAttachments.ToList();
        if (text.Length == 0 && attachments.Count == 0)
        {
            await RetryAsync();
            return;
        }
        if (_agent.CanContinue)
        {
            ShowToast(Tr("Сначала восстановите незавершённый запрос.", "Resume the unresolved request first."), ToastKind.Warning);
            return;
        }
        if (ModelForRequest() is not { } model) return;
        ComposerDraft = "";
        ClearPendingAttachments();
        await SubmitTaskAsync(text, attachments, model);
    }

    Task SubmitTaskAsync(string text, IReadOnlyList<Attachment> attachments, string model, bool fromVoice = false,
        bool improveDictation = false, string? retryOf = null, ServerConversation.VoicePreparation? voiceDraft = null)
    {
        var history = _agent.HistoryView;
        if (Enumerable.Range(_renderedHistory.Count, Math.Max(0, history.Count - _renderedHistory.Count)).Count(history.IsUser) >= HistoryPageSize)
            RenderCurrentChat();
        ClearSubagents();
        ScrollToLatest();
        return RunAgentAsync((agent, ct) => agent.RunAsync(text, attachments, model, ct, fromVoice, fromVoice ? "none" : CurrentEffort(), _state.FastMode,
            improveDictation, retryOf, voiceDraft),
            () => AddUserBubble(voiceDraft?.Corrected ?? text, attachments, fromVoice, originalTranscript: voiceDraft?.Corrected != null ? text : null));
    }

    string? ModelForRequest()
    {
        if (_server?.Authenticated != true) return null;
        if (CurrentModel() is { } model) return model;
        if (!_loadingModelCatalog)
        {
            if (_selectedProvider.Length == 0) return "";
            OpenProviderSetup(ProviderGroup(_selectedProvider));
            return null;
        }
        ShowToast(Tr("Подождите, загружается список моделей.", "Wait for the model list to load."), ToastKind.Warning);
        return null;
    }
    async Task RetryAsync()
    {
        if (ChatSubmitBusy || _cts != null || !_agent.CanContinue || _server?.Authenticated != true) return;
        ScrollToLatest();
        await RunAgentAsync((agent, ct) => agent.ContinueAsync(ct, resolveUnknown: true), () =>
        {
            RemoveErrorCard();
            HideChangeCards();
            if (_chatView.LastStopNotice != null) ChatPanel.Children.Remove(_chatView.LastStopNotice);
            _chatView.LastStopNotice = null;
        });
    }

    Task RunAgentAsync(Func<ServerConversation, CancellationToken, Task> run, Action prepare)
    {
        var agent = _agent;
        if (agent.ChatPath is { } path) _chatErrors.Remove(path);
        var session = new ChatRun(agent, prepare);
        _runs.Add(agent, session);
        return ExecuteRunAsync(agent, session, run);
    }

    async Task ExecuteRunAsync(ServerConversation agent, ChatRun session, Func<ServerConversation, CancellationToken, Task> run)
    {
        var cts = session.Cancellation;
        using var access = agent.Context.FileAccess.Begin();
        try
        {
            session.Prepare();
            SetRunning(true);
            RenderChatList();
            StartProgress();
            var task = run(agent, cts.Token);
            SyncCompactChat();
            await task;
            if (!ActiveChatWindow.IsActive && _talk == null) WindowEffects.CompletionSound();
            WindowEffects.Flash(ActiveChatWindow);
        }
        catch (OperationCanceledException)
        {
            ReportRunError(agent, Tr("Сервер не ответил за отведённое время. Проверьте подключение к интернету и повторите.", "The server did not respond in time. Check your connection and retry."), ErrorFix.Retry);
        }
        catch (ApiException ex)
        {
            ReportRunError(agent, ex.Message, FixFor(ex));
        }
        catch (NetworkRouteException ex)
        {
            ReportRunError(agent, ex.Message, ErrorFix.Retry);
        }
        catch (HttpRequestException ex)
        {
            ReportRunError(agent, Tr("Нет связи с сервером. Проверьте подключение к интернету и адрес API в настройках.\n",
                "Could not reach the server. Check your internet connection and API address in settings.\n") + ex.Message, ErrorFix.Retry);
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            ReportRunError(agent, Tr("Не удалось выполнить запрос: ", "Could not complete the request: ") + ex.Message, ErrorFix.Retry);
        }
        finally
        {
            FinishTalkTask(agent, session.Voice, cts.IsCancellationRequested);
            cts.Dispose();
            _runs.Remove(agent);
            if (session.DiscardTemporary) _ = agent.DiscardTemporaryAsync();
            if (_computerRun == session) UpdateComputerUseOverlay();
            if (_agent == agent)
            {
                ClearDraft(interrupted: true);
                MarkUnfinishedToolRows();
                FinishProgress(Tr("Выполнение прервано", "Interrupted"));
                FlushTurnFiles();
                SyncCompactChat();
                UpdateContextBanner();
                SetRunning(false);
                if (_compactChat == null && (!IsKeyboardFocusWithin || Keyboard.FocusedElement is not TextBoxBase)) ComposerFocus.Focus();
            }
            if (agent.Session == _server)
            {
                if (agent.ChatPath is { } path)
                {
                    if (agent.CanContinue) _recoverableChats[path] = agent;
                    else _recoverableChats.Remove(path);
                }
                SyncChat(agent, touched: true);
            }
            if (_agent == agent && _talkTasks.ContainsKey(agent)) _ = Dispatcher.InvokeAsync(StartQueuedTalkTask);
        }
    }

    void SetRunning(bool running)
    {
        UpdateChangesPill();
        RenderNextActions();
        UpdateComposerButtons();
        StopButton.IsEnabled = _cts?.IsCancellationRequested != true;
        ModelButton.IsEnabled = !running;
        ConversationModeButton.IsEnabled = WorkModeButton.IsEnabled = !running;
        _subagentTimer.IsEnabled = running;
        if (running) SetTaskbar(TaskbarItemProgressState.Indeterminate);
        else if (Taskbar.ProgressState != TaskbarItemProgressState.Error) SetTaskbar(TaskbarItemProgressState.None);
    }

    void SetTaskbar(TaskbarItemProgressState state)
    {
        bool pauseChanged = (Taskbar.ProgressState == TaskbarItemProgressState.Paused) != (state == TaskbarItemProgressState.Paused);
        Taskbar.ProgressState = state;
        Taskbar.ProgressValue = state is TaskbarItemProgressState.Paused or TaskbarItemProgressState.Error ? 1 : 0;
        if (pauseChanged)
        {
            UpdateChangesPill();
            UpdateWorkStatus();
        }
    }

    void Window_PreviewKeyDown(object s, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_authorization != null || IsShown(SearchLayer)) return;
        if (IsShown(PictureOverlay) && Keyboard.Modifiers == ModifierKeys.None && key is Key.Left or Key.Right)
        {
            MovePicture(key == Key.Left ? -1 : 1);
            e.Handled = true;
            return;
        }
        if (key == Key.Escape)
        {
            if (Keyboard.FocusedElement is TextBox box && ChatList.IsAncestorOf(box)) return;
            if (IsShown(PictureOverlay)) ClosePicture();
            else if (SettingsOpen) CloseSettings();
            else if (IsShown(FlyoutLayer)) CloseFlyout();
            else if (_overlayOpen) CloseOverlay();
            else if (VoiceShown) CancelVoice();
            else if (_talk != null) EndTalk();
            else if (IsShown(SubagentsWorkspace)) CloseSubagents();
            else if (IsShown(QuestionHost)) StopAgent();
            else if (IsShown(PreviewPane)) ClosePreview();
            else if (_cts != null) StopAgent();
            else return;
            e.Handled = true;
            return;
        }
        if (SettingsOpen) return;
        const ModifierKeys ctrl = ModifierKeys.Control, ctrlShift = ModifierKeys.Control | ModifierKeys.Shift, none = ModifierKeys.None;
        Action? action = (Keyboard.Modifiers, key) switch
        {
            (ctrl, Key.N) => StartNewChat,
            (ctrl, Key.H) => ToggleSidebar,
            (ctrl, Key.K) => OpenSearch,
            (ctrl, Key.O) => () => Attach_Click(this, e),
            (ctrlShift, Key.O) => () => OpenWorkDir_Click(this, e),
            (ctrlShift, Key.C) => () => CopyLastAnswer_Click(this, e),
            (ctrl, Key.B) => () => Context_Click(this, e),
            (ctrl, Key.OemComma) => ShowSettings,
            (ctrl, Key.L) => () => InputBox.Focus(),
            (none, Key.F1) => ShowShortcuts,
            (none, Key.F10) => () => More_Click(this, e),
            (none, Key.PageUp or Key.PageDown) when InputBox.LineCount <= 1 && !IsShown(SubagentsWorkspace) &&
                (ReferenceEquals(Keyboard.FocusedElement, InputBox) || Keyboard.FocusedElement is not TextBoxBase) =>
                () => ScrollChatBy((key == Key.PageDown ? 1 : -1) * ChatScroll.ViewportHeight * 0.85),
            _ => null,
        };
        if (action == null) return;
        action();
        e.Handled = true;
    }

    void More_Click(object s, RoutedEventArgs e)
    {
        if (!MoreMenu.Items.OfType<MenuItem>().Any(item => Equals(item.Tag, "server-signout")))
        {
            var signout = FileActions.Item(Tr("Выйти из аккаунта", "Sign out"), null, () => _ = SignOutServerAsync());
            signout.Tag = "server-signout";
            MoreMenu.Items.Add(new Separator());
            MoreMenu.Items.Add(signout);
        }
        MoreMenu.PlacementTarget = MoreButton;
        MoreMenu.IsOpen = true;
    }

    void ShowShortcuts()
    {
        (string Keys, string Action)[] rows =
        [
            ("Enter", Tr("отправить сообщение", "send message")), ("Shift+Enter", Tr("новая строка", "new line")),
            ("Esc", Tr("отменить голосовой ввод, остановить агента, закрыть панель", "cancel voice input, stop the agent, or close the panel")),
            ("Ctrl+N", Tr("новый чат", "new chat")), ("Ctrl+H", Tr("показать или скрыть список чатов", "toggle chat list")), ("F2, Delete", Tr("переименовать, удалить чат в списке", "rename or delete the selected chat")),
            ("Ctrl+K", Tr("поиск по чатам и рабочей папке", "search chats and the working folder")),
            ("Ctrl+O", Tr("прикрепить файлы", "attach files")), ("Ctrl+V", Tr("вставить файлы или скриншот из буфера", "paste files or a screenshot")),
            ("Ctrl+Shift+O", Tr("открыть рабочую папку", "open working folder")), ("Ctrl+Shift+C", Tr("скопировать последний ответ", "copy latest response")), ("Ctrl+B", Tr("контекст и расход токенов", "context and token usage")),
            ("Ctrl+,", Tr("настройки", "settings")), ("Ctrl+L", Tr("перейти в поле ввода", "focus the message box")), ("PageUp, PageDown", Tr("листать переписку", "scroll chat")), ("F10", Tr("другие команды", "more actions")),
        ];
        var grid = new Grid { ColumnDefinitions = { new() { Width = GridLength.Auto }, new() } };
        for (int i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var keys = Theme.KeyBadge(rows[i].Keys);
            keys.Margin = new(0, 0, 16, 8);
            keys.HorizontalAlignment = HorizontalAlignment.Left;
            keys.VerticalAlignment = VerticalAlignment.Top;
            var action = new TextBlock { Text = rows[i].Action, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 8) }.Paint(TextBlock.ForegroundProperty, "TextSoft");
            Grid.SetRow(keys, i);
            Grid.SetRow(action, i);
            Grid.SetColumn(action, 1);
            grid.Children.Add(keys);
            grid.Children.Add(action);
        }
        DarkDialog.Show(this, Tr("Сочетания клавиш", "Keyboard shortcuts"), grid);
    }
}
