using System.Windows.Media.Effects;

namespace SharpAgent;

public partial class MainWindow
{
    const double DefaultSidebarWidth = 240, MinSidebarWidth = 208, MaxSidebarWidth = 480, RailWidth = 50, DockedMinWidth = 900;

    readonly List<ChatSummary> _chats = [];
    bool _overlayOpen, _renderPending, _loadingChats, _chatsLoaded;
    Grid? _renaming;
    double _sidebarDragOffset;
    double? _sidebarWidthBeforeDrag;

    bool Narrow => ActualWidth > 0 && ActualWidth < DockedMinWidth;
    bool SidebarExpanded => Narrow ? _overlayOpen : !_state.SidebarCollapsed;

    void ApplySidebar()
    {
        bool expanded = SidebarExpanded, overlay = expanded && Narrow;
        UpdateSidebarWidth();
        Grid.SetColumnSpan(Sidebar, overlay ? 2 : 1);
        Sidebar.Effect = overlay ? new DropShadowEffect { BlurRadius = 24, ShadowDepth = 0, Opacity = 0.6 } : null;
        SidebarShade.Visibility = VisibleIf(overlay);
        ChatListScroll.Visibility = SidebarResize.Visibility = VisibleIf(expanded);
        DockPanel.SetDock(SearchButton, expanded ? Dock.Right : Dock.Bottom);
        // Labels hide without leaving the layout, so the icons of the rail stay exactly where they were.
        foreach (var label in new UIElement[] { NewChatLabel, SettingsLabel, MoreLabel })
            label.Visibility = expanded ? Visibility.Visible : Visibility.Hidden;
        SetHint(SidebarToggle, expanded ? Tr("Скрыть список чатов (Ctrl+H)", "Hide chat list (Ctrl+H)") : Tr("Показать список чатов (Ctrl+H)", "Show chat list (Ctrl+H)"));
        UpdateLayoutWidths();
    }

    double ClampSidebarWidth(double width)
    {
        double available = RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : Width;
        return Math.Clamp(width, MinSidebarWidth, Math.Max(MinSidebarWidth, Math.Min(MaxSidebarWidth, available - (Narrow ? RailWidth : ChatMinWidth))));
    }

    void UpdateSidebarWidth()
    {
        double width = SidebarExpanded
            ? ClampSidebarWidth(_state.SidebarWidth is { } saved && double.IsFinite(saved) ? saved : DefaultSidebarWidth)
            : RailWidth;
        Sidebar.Width = width;
        SidebarColumn.Width = new(Narrow ? RailWidth : width);
        SettingsNavColumn.Width = new(SidebarExpanded ? width : DefaultSidebarWidth);
    }

    bool ResizeSidebar(double requested)
    {
        if (!SidebarExpanded) return false;
        double width = ClampSidebarWidth(requested);
        if (Math.Abs(width - Sidebar.Width) < .1) return false;
        _state.SidebarWidth = width;
        UpdateSidebarWidth();
        return true;
    }

    void SidebarResize_DragStarted(object s, DragStartedEventArgs e)
    {
        _sidebarWidthBeforeDrag = _state.SidebarWidth;
        _sidebarDragOffset = Sidebar.Width - Mouse.GetPosition(RootGrid).X;
    }

    void SidebarResize_DragDelta(object s, DragDeltaEventArgs e) => ResizeSidebar(Mouse.GetPosition(RootGrid).X + _sidebarDragOffset);

    void SidebarResize_DragCompleted(object s, DragCompletedEventArgs e)
    {
        if (e.Canceled)
        {
            _state.SidebarWidth = _sidebarWidthBeforeDrag;
            UpdateSidebarWidth();
        }
        else if (_state.SidebarWidth != _sidebarWidthBeforeDrag) _state.Save();
    }

    void SidebarResize_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;
        if (ResizeSidebar(Sidebar.Width + (e.Key == Key.Left ? -16 : 16))) _state.Save();
        e.Handled = true;
    }

    void SidebarToggle_Click(object s, RoutedEventArgs e) => ToggleSidebar();

    void SidebarShade_MouseLeftButtonDown(object s, MouseButtonEventArgs e) => CloseOverlay();

    void ToggleSidebar()
    {
        if (SettingsOpen) return;
        bool expand = !SidebarExpanded;
        if (Narrow) _overlayOpen = expand;
        else
        {
            _state.SidebarCollapsed = !expand;
            _state.Save();
        }
        ApplySidebar();
        if (expand)
        {
            if (AtChatListEnd()) _ = LoadChatsAsync();
            Dispatcher.InvokeAsync(FocusChatList, DispatcherPriority.Input);
        }
    }

    void CloseOverlay()
    {
        if (!_overlayOpen) return;
        _overlayOpen = false;
        ApplySidebar();
    }

    void FocusChatList()
    {
        var buttons = ChatList.Children.OfType<Grid>().Select(row => row.Children[0] as Button).ToList();
        (buttons.Find(button => button?.Tag is "current") ?? buttons.FirstOrDefault())?.Focus();
    }

    Task? _chatOperation;
    bool ChatFileBusy => _chatOperation != null;

    bool WaitForChatFile(bool busy)
    {
        if (busy) ShowToast(Tr("Подождите: чат или вложения ещё обрабатываются", "Wait for the chat or attachments to finish processing"));
        return busy;
    }

    async Task RunChatOperationAsync(Func<Task> operation, bool showSkeleton = false)
    {
        if (WaitForChatFile(ChatFileBusy)) return;
        var task = _chatOperation = Dispatcher.InvokeAsync(operation, showSkeleton ? DispatcherPriority.Background : DispatcherPriority.Normal).Task.Unwrap();
        if (showSkeleton) SetChatLoading(true);
        UpdateSendButton();
        try
        {
            await task;
            if (showSkeleton) await Dispatcher.Yield(DispatcherPriority.Background);
        }
        finally
        {
            _chatOperation = null;
            if (showSkeleton) SetChatLoading(false);
            UpdateSendButton();
            if (_talkTasks.ContainsKey(_agent)) _ = Dispatcher.InvokeAsync(StartQueuedTalkTask);
        }
    }

    void SetChatLoading(bool loading)
    {
        ChatTranscript.Visibility = loading ? Visibility.Hidden : Visibility.Visible;
        ChatSkeleton.Visibility = VisibleIf(loading);
        UpdateComposerPlacement();
    }

    Task OpenStartupChatAsync() => RunChatOperationAsync(async () =>
    {
        await LoadChatsAsync();
        if (_state.CurrentChat is { } id && _chats.Any(chat => chat.Path == id)) await OpenChatAsync(id);
        else RenderCurrentChat();
        ComposerDraft = _state.Draft ?? "";
    }, showSkeleton: true);

    async Task LoadChatsAsync()
    {
        if (_loadingChats || _chatsLoaded || _server is not { Authenticated: true } server) return;
        _loadingChats = true;
        try
        {
            var chats = await server.GetAsync("chats") as JsonArray ?? [];
            if (server != _server) return;
            _chats.Clear();
            _chats.AddRange(chats.OfType<JsonObject>().Where(chat => Guid.TryParseExact(Str(chat["id"]), "D", out _))
                .Select(chat => new ChatSummary(Str(chat["id"])!, Str(chat["title"]) ?? "",
                    DateTimeOffset.TryParse(Str(chat["updated_at"] ?? chat["created_at"]), out var date) ? date.LocalDateTime : DateTime.Now)));
            _chatsLoaded = true;
            HideBanner("chat-list");
            RenderChatList();
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or JsonException or OperationCanceledException)
        {
            if (server == _server)
                ShowBanner("chat-list", Glyphs.Warning, Tr("Не удалось загрузить список чатов", "Could not load the chat list"),
                    ex.Message, Tr("Повторить", "Retry"), () => _ = LoadChatsAsync(), true);
        }
        finally { _loadingChats = false; }
    }
    bool AtChatListEnd() => ChatListScroll.IsVisible && ChatListScroll.ScrollableHeight - ChatListScroll.VerticalOffset <= 100;

    void ChatListScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_agent != null && ReferenceEquals(e.OriginalSource, sender) && AtChatListEnd()) _ = LoadChatsAsync();
    }

    void SyncChat(ServerConversation agent, bool touched)
    {
        if (agent.Session != _server) return;
        if (agent.ChatPath is { } path)
        {
            int index = _chats.FindIndex(c => c.Path == path);
            var updated = touched ? DateTime.Now : index >= 0 ? _chats[index].Updated : DateTime.Now;
            if (index >= 0) _chats.RemoveAt(index);
            if (!agent.IsTemporary && agent.ParentChat == null && agent.History.Count > 0)
                _chats.Add(new(path, agent.DisplayTitle, updated));
        }
        if (_agent == agent) UpdateChatTitle();
        RenderChatList();
    }

    void UpdateChatTitle()
    {
        var text = _agent.IsTemporary ? Tr("Временный чат", "Temporary chat") :
            _agent.ChatPath != null || _agent.History.Count > 0 ? _agent.DisplayTitle.ReplaceLineEndings(" ") : "";
        ChatTitleText.Text = text.Length == 0 ? Tr("Новый чат", "New chat") : text.Length > 80 ? text[..80] + "…" : text;
        ChatTitleText.ToolTip = text.Length > 40 ? (text.Length > 400 ? text[..400] + "…" : text) : null;
        ChatMenuButton.Visibility = VisibleIf(text.Length > 0 && _agent.ChatPath != null);
        Title = text.Length == 0 ? "Sharp Agent" : ChatTitleText.Text + " — Sharp Agent";
    }

    // The title chevron opens the current chat row's own menu.
    void ChatMenu_Click(object s, RoutedEventArgs e)
    {
        if (_agent.ChatPath is not { } path || ChatRowOf(path)?.Children[0] is not Button { ContextMenu: { } menu }) return;
        menu.PlacementTarget = ChatMenuButton;
        menu.IsOpen = true;
    }

    bool IsCurrent(string path) => _agent.ChatPath is { } current && path == current;

    void RenderChatList()
    {
        _renderPending = _renaming != null;
        if (_renderPending) return;
        var focused = (Keyboard.FocusedElement as FrameworkElement)?.Parent is Grid { Tag: ChatSummary chat } ? chat.Path : null;
        ChatList.Children.Clear();
        if (_chats.Count == 0)
        {
            ChatList.Children.Add(new TextBlock
            {
                Text = Tr("Здесь появятся ваши чаты.", "Your chats will appear here."), FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new(8, 12, 8, 0),
            }.Paint(ForegroundProperty, "TextMuted"));
            return;
        }
        AppendChatRows(_chats.OrderByDescending(c => c.Updated).ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase), null);
        if (focused != null) FocusChatRow(focused);
    }

    void AppendChatRows(IEnumerable<ChatSummary> chats, string? group)
    {
        foreach (var chat in chats)
        {
            var name = GroupOf(chat.Updated);
            if (name != group)
            {
                ChatList.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, Margin = new(8, group == null ? 12 : 20, 8, 8) }
                    .Paint(ForegroundProperty, "TextMuted"));
                group = name;
            }
            ChatList.Children.Add(ChatRow(chat));
        }
    }

    static string GroupOf(DateTime time) => (DateTime.Today - time.Date).TotalDays switch
    {
        < 1 => Tr("Сегодня", "Today"),
        < 2 => Tr("Вчера", "Yesterday"),
        < 7 => Tr("Последние 7 дней", "Last 7 days"),
        < 30 => Tr("Последние 30 дней", "Last 30 days"),
        _ => UiLanguage.Culture.TextInfo.ToTitleCase(time.ToString(time.Year == DateTime.Today.Year ? "MMMM" : "MMMM yyyy", UiLanguage.Culture)),
    };

    Grid ChatRow(ChatSummary chat)
    {
        bool current = IsCurrent(chat.Path);
        var running = RunningChat(chat.Path) is { } runner ? _runs[runner] : null;
        bool waiting = running is { Activated: not null } or { Question: not null };
        var status = running == null ? "" : waiting ? Tr(", ждёт ответа", ", waiting for input") : Tr(", агент работает", ", agent running");
        var title = new TextBlock { Text = chat.Title, TextTrimming = TextTrimming.CharacterEllipsis };
        object content = title;
        if (running != null)
        {
            var indicator = waiting
                ? new TextBlock { Text = "●", FontSize = 9, Width = 12, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                    .Paint(ForegroundProperty, "Warning")
                : MakeSpinner(12, alwaysAnimate: true);
            indicator.Margin = new(0, 0, 7, 0);
            content = new DockPanel { Children = { indicator, title } };
        }
        var row = new Grid { Tag = chat };
        var delete = FileActions.Item(Tr("Удалить чат", "Delete chat"), Glyphs.Delete, () => _ = DeleteChatAsync(chat), "Delete");
        delete.Tag = "danger";
        var menu = new ContextMenu
        {
            Items =
            {
                FileActions.Item(Tr("Переименовать", "Rename"), Glyphs.Rename, () => BeginRename(chat, row), "F2"),
                delete,
            },
        };
        var open = new Button
        {
            Style = Theme.Style("ChatItem"), Content = content,
            Tag = current ? "current" : null, ToolTip = chat.Title.Length > 30 || running != null ? chat.Title + status : null, ContextMenu = menu,
        };
        AutomationProperties.SetName(open, chat.Title + (current ? Tr(", открыт", ", open") : "") + status);
        open.Click += (_, _) => OpenChatFromUser(chat.Path);
        var more = Theme.IconButton(Glyphs.More, Tr("Действия с чатом", "Chat actions"), 24);
        more.Focusable = false;
        more.HorizontalAlignment = HorizontalAlignment.Right;
        more.Margin = new(0, 0, 3, 1);
        more.Click += (_, _) =>
        {
            menu.PlacementTarget = more;
            menu.IsOpen = true;
        };
        void ShowMore()
        {
            more.Visibility = current || row.IsMouseOver || row.IsKeyboardFocusWithin || menu.IsOpen ? Visibility.Visible : Visibility.Hidden;
            // The title gives way to the "…" button only while that button shows.
            open.Padding = new(8, 0, more.Visibility == Visibility.Visible ? 30 : 8, 0);
        }
        row.MouseEnter += (_, _) => ShowMore();
        row.MouseLeave += (_, _) => ShowMore();
        row.IsKeyboardFocusWithinChanged += (_, _) => ShowMore();
        menu.Closed += (_, _) => ShowMore();
        row.Children.Add(open);
        row.Children.Add(more);
        ShowMore();
        return row;
    }

    void ChatList_PreviewKeyDown(object s, KeyEventArgs e)
    {
        if (e.OriginalSource is not Button { Parent: Grid { Tag: ChatSummary chat } row }) return;
        if (e.Key == Key.F2) BeginRename(chat, row);
        else if (e.Key == Key.Delete && !e.IsRepeat) _ = DeleteChatAsync(chat);
        else return;
        e.Handled = true;
    }

    async void OpenChatFromUser(string path)
    {
        if (WaitForChatFile(ChatFileBusy)) return;
        if (!IsCurrent(path))
        {
            CloseOverlay();
            await RunChatOperationAsync(() => OpenChatAsync(path), showSkeleton: true);
        }
        else CloseOverlay();
        InputBox.Focus();
    }

    async Task OpenChatAsync(string path)
    {
        var running = RunningChat(path);
        var recoverable = _recoverableChats.GetValueOrDefault(path);
        var agent = running ?? recoverable ?? CreateAgent();
        var server = _server;
        try
        {
            if (running == null && recoverable == null) await agent.OpenAsync(path);
            if (server != _server) return;
            HideBanner("chat");
            SelectChat(agent);
            _ = RestoreExtraTasksAsync(agent);
            if (running == null && agent.HasActiveRun && agent.LastRunStatus != "unknown") _ = RunAgentAsync((chat, ct) => chat.ContinueAsync(ct), () => { });
            else if (running == null) _ = RestoreSubagentsAsync(agent);
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or JsonException or OperationCanceledException)
        {
            if (server == _server)
                ShowBanner("chat", Glyphs.Warning, Tr("Не удалось открыть чат", "Could not open chat"), ex.Message, Tr("Повторить", "Retry"), () => OpenChatFromUser(path), true);
        }
    }
    void NewChat_Click(object s, RoutedEventArgs e) => StartNewChat();

    void StartNewChat()
    {
        if (SettingsOpen || WaitForChatFile(ChatFileBusy)) return;
        CloseOverlay();
        if (_agent.History.Count > 0 || _agent.ChatPath != null || !_agent.WorkMode || _agent.IsTemporary)
        {
            HideBanner("chat");
            SelectChat(CreateAgent());
        }
        InputBox.Focus();
    }

    Task DeleteChatAsync(ChatSummary chat) => RunChatOperationAsync(async () =>
    {
        if (RunningChat(chat.Path) != null)
        {
            ShowToast(Tr("Агент работает в этом чате. Откройте чат и остановите задачу перед удалением.", "The agent is running in this chat. Open it and stop the task before deleting the chat."), ToastKind.Warning);
            return;
        }
        try { await _server!.DeleteAsync("chats/" + chat.Path); }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException)
        {
            ShowToast(Tr("Не удалось удалить чат: ", "Could not delete chat: ") + ex.Message, ToastKind.Error);
            return;
        }
        _recoverableChats.Remove(chat.Path);
        if (_state.ChatAccount is { } account) _state.LocalProjects?.Remove(account + " " + chat.Path);
        _state.Save();
        _chats.RemoveAll(c => c.Path == chat.Path);
        _chatErrors.Remove(chat.Path);
        _chatDrafts.Remove(chat.Path);
        if (IsCurrent(chat.Path))
        {
            ComposerDraft = "";
            ClearPendingAttachments();
            SelectChat(CreateAgent());
        }
        else RenderChatList();
        ShowToast(Tr("Чат удалён", "Chat deleted"), ToastKind.Success);
    });

    void BeginRename(ChatSummary chat, Grid row)
    {
        if (_renaming != null || WaitForChatFile(ChatFileBusy)) return;
        if (!SidebarExpanded)
        {
            // Started from the title menu: show the list first, after its own focus move.
            ToggleSidebar();
            if (SidebarExpanded)
                Dispatcher.InvokeAsync(() => { if (ChatRowOf(chat.Path) is { } shown) BeginRename(chat, shown); }, DispatcherPriority.Background);
            return;
        }
        var box = new TextBox { Style = Theme.Style("FieldTextBox"), Text = chat.Title, Height = 30, Padding = new(7, 0, 7, 0) };
        ContextMenuService.SetIsEnabled(box, false);
        AutomationProperties.SetName(box, Tr("Новое название чата", "New chat title"));
        void Finish(bool commit, bool refocus)
        {
            if (_renaming != row) return;
            _renaming = null;
            row.Children.Remove(box);
            var title = box.Text.Trim();
            if (commit && title.Length > 0 && title != chat.Title) _ = RunChatOperationAsync(() => RenameChatAsync(chat, title));
            if (_renderPending) RenderChatList();
            if (refocus) FocusChatRow(chat.Path);
        }
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            e.Handled = true;
            Finish(e.Key == Key.Enter, true);
        };
        box.LostKeyboardFocus += (_, _) => Finish(true, false);
        _renaming = row;
        row.Children.Add(box);
        box.Focus();
        box.SelectAll();
    }

    Grid? ChatRowOf(string path) => ChatList.Children.OfType<Grid>().FirstOrDefault(r => r.Tag is ChatSummary c && c.Path == path);

    void FocusChatRow(string path) => (ChatRowOf(path)?.Children[0] as Button)?.Focus();

    async Task RenameChatAsync(ChatSummary chat, string title)
    {
        try
        {
            if ((IsCurrent(chat.Path) ? _agent : RunningChat(chat.Path)) is { } agent) await agent.RenameAsync(title);
            else await _server!.PatchAsync("chats/" + chat.Path, new { title });
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or JsonException or OperationCanceledException)
        {
            ShowToast(Tr("Не удалось переименовать чат: ", "Could not rename chat: ") + ex.Message, ToastKind.Error);
            return;
        }
        int index = _chats.FindIndex(c => c.Path == chat.Path);
        if (index >= 0) _chats[index] = _chats[index] with { Title = title };
        SyncChat(_agent, touched: false);
    }
}
