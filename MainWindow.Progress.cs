using System.Windows.Documents;
using System.Windows.Shell;
using Glyphs = SharpAgent.Ui.Glyphs;

namespace SharpAgent;

public partial class MainWindow
{
    sealed class ProgressSection
    {
        readonly Shimmer _label = new() { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        readonly DockPanel _header = new() { MinHeight = 25 };
        readonly TextBlock? _glyph;
        TextBlock? _error, _reconnectGlyph;
        int _errors;
        bool _expandAfterReconnect;
        public readonly StackPanel Items = new();
        public readonly Expander View = new() { Style = Theme.Style("ProgressSection") };
        public PlanCard? Plan;
        public bool IsRunning => _label.IsActive;
        public Shimmer Label => _label;
        public string? ReconnectStatus { get; private set; }

        public ProgressSection(string title, string? glyph = null)
        {
            if (glyph != null) _header.Children.Add(_glyph = GlyphText(glyph, 16, "TextMuted", new(0, 0, 8, 0)));
            _label.AlwaysAnimate = glyph == null;
            _header.Children.Add(_label);
            View.Header = _header;
            // Children sit 34 in, with a guide line under the centre of the group glyph.
            View.Content = glyph == null ? Items : new Border
            {
                BorderThickness = new(1, 0, 0, 0), Margin = new(7, 0, 0, 0), Padding = new(26, 0, 0, 0), Child = Items,
            }.Paint(BorderBrushProperty, "Line");
            SetTitle(title, animate: false);
        }

        public void SetTitle(string title, string? label = null, bool animate = true)
        {
            _label.SetAnimatedText(label ?? title, animate);
            AutomationProperties.SetName(View, title);
        }

        public void SetReconnectStatus(string? status)
        {
            if (ReconnectStatus == status) return;
            if (ReconnectStatus == null)
            {
                _expandAfterReconnect = View.IsExpanded && Items.Children.Count == 0;
                if (_expandAfterReconnect) View.IsExpanded = false;
                _reconnectGlyph ??= GlyphText(Glyphs.Wifi, 14, "TextMuted", new(0, 0, 8, 0));
                _header.Children.Insert(0, _reconnectGlyph);
                _label.Base = "Text";
            }
            else if (status == null)
            {
                _header.Children.Remove(_reconnectGlyph!);
                _label.Base = "TextMuted";
                if (_expandAfterReconnect && IsRunning) View.IsExpanded = true;
            }
            ReconnectStatus = status;
        }

        public void ShowError(string text)
        {
            if (_error == null)
            {
                _error = new TextBlock { Margin = new(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }.Paint(ForegroundProperty, "DangerText");
                _header.Children.Add(_error);
            }
            _error.Text = ++_errors > 1 ? Tr($"Ошибок: {_errors} · {text}", $"Errors: {_errors} · {text}") : text;
        }

        public static ProgressSection Collapsed(string title, string glyph, Panel parent)
        {
            var group = new ProgressSection(title, glyph);
            parent.Children.Add(group.View);
            return group;
        }

        public static ProgressSection AddGroupedTool(ref ProgressSection? group, Panel parent, UIElement item, string name)
        {
            var (glyph, title) = ComputerTools.IsControl(name)
                ? (Glyphs.Laptop, Tr("Использование компьютера", "Computer use"))
                : Describe(name);
            group ??= Collapsed(title, glyph, parent);
            group.Items.Children.Add(item);
            group.SetTitle($"{title} · {group.Items.Children.Count}");
            return group;
        }

        public void AddAction(string glyph, string title, UIElement item)
        {
            Items.Children.Add(item);
            if (_glyph != null) _glyph.Text = glyph;
            SetTitle(title, animate: false);
        }

        public void Start()
        {
            _label.IsActive = View.IsExpanded = true;
            Plan?.Update(IsRunning);
        }

        public void SetPlan(List<ChatPresentation.PlanItem> items, bool animate)
        {
            if (items.Count == 0) return;
            if (Plan == null)
            {
                Plan = new();
                Items.Children.Insert(0, Plan.View);
            }
            Plan.Update(IsRunning, items, animate: IsRunning && animate);
        }

        public void Finish(string title)
        {
            SetTitle(title, animate: false);
            _label.IsActive = false;
            SetReconnectStatus(null);
            View.IsExpanded = false;
            Plan?.Update(IsRunning);
        }
    }

    sealed class PlanCard
    {
        readonly ProgressSection _section = new("", Glyphs.Check) { View = { IsExpanded = true }, Label = { AlwaysAnimate = true } };
        readonly ProgressBar _meter = new() { Style = Theme.Style("Meter"), Margin = new(0, 8, 0, 6) };
        readonly StackPanel _tasks = new();
        List<ChatPresentation.PlanItem> _items = [];
        bool _showingSpinner;
        public FrameworkElement View => _section.View;

        public PlanCard()
        {
            _section.Items.Children.Add(_meter);
            _section.Items.Children.Add(_tasks);
        }

        public void Update(bool running, List<ChatPresentation.PlanItem>? items = null, bool animate = false)
        {
            items ??= _items;
            int current = items.FindIndex(item => item.Status == "in_progress");
            if (current < 0) current = items.FindIndex(item => !item.Done);
            bool showingSpinner = running && current >= 0;
            if (_showingSpinner == showingSpinner && _items.SequenceEqual(items)) return;
            _items = items;
            _showingSpinner = _section.Label.IsActive = showingSpinner;
            int done = items.Count(item => item.Done);
            var step = current >= 0 ? items[current].Step : Tr("План выполнен", "Plan complete");
            var summary = Tr($"План. Выполнено {done} из {items.Count}", $"Plan. {done} of {items.Count} completed");
            _section.SetTitle(summary, $"{done}/{items.Count} · {step}", animate);
            AutomationProperties.SetName(_meter, summary);
            _meter.Maximum = items.Count;
            _meter.Value = done;
            _tasks.Children.Clear();
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                bool active = _showingSpinner && i == current;
                FrameworkElement mark = active ? MakeSpinner(16, alwaysAnimate: true) : new CheckBox
                {
                    Style = Theme.Style("PlanCheck"), IsChecked = item.Done,
                };
                mark.VerticalAlignment = VerticalAlignment.Top;
                mark.Margin = new(0, 2, 8, 0);
                AutomationProperties.SetName(mark, item.Step);
                var text = new TextBlock
                {
                    Text = item.Step, TextWrapping = TextWrapping.Wrap, TextDecorations = item.Done ? TextDecorations.Strikethrough : null,
                };
                text.SetResourceReference(TextBlock.ForegroundProperty, active ? "Text" : "TextMuted");
                if (active) AutomationProperties.SetItemStatus(text, Tr("В работе", "In progress"));
                _tasks.Children.Add(new DockPanel { Margin = new(0, 6, 0, 6), Children = { mark, text } });
            }
        }
    }

    const int ToolStatusGraceMs = 900;
    readonly StringBuilder _draftText = new();
    DispatcherTimer? _draftTimer;
    DispatcherTimer? _modelProgressTimer;
    DispatcherTimer? _workStatusTimer;
    ModelProgress? _pendingModelProgress;
    RichTextBox? _draftView;
    bool _draftIsProgress, _preparingAnswer;

    sealed record ComposerLoad(string Label, string? Remaining = null, double Percent = 0, bool IsIndeterminate = true, bool IsIndexing = false);
    bool ChatSubmitBusy => ChatFileBusy;

    string? UpdateComposerLoading()
    {
        ComposerLoad? load = _chatOperation != null ? new(Tr("Загрузка данных чата…", "Loading chat data…")) : null;
        var status = IsShown(ChatSkeleton) ? null : load;
        if (!Equals(ComposerLoadingStatus.Content, status)) ComposerLoadingStatus.Content = status;
        return load?.Label;
    }
    ProgressSection EnsureProgress()
    {
        if (_chatView.Progress is { } progress) return progress;
        progress = _chatView.Progress = new(Tr("Ход работы", "Progress"));
        progress.View.Margin = new(0, 6, 0, 0);
        AppendToChat(progress.View);
        return progress;
    }

    void StartProgress()
    {
        ResetProgressStep();
        _chatView.ActiveTools.Clear();
        _chatView.FinishedToolStatus = null;
        EnsureProgress().Start();
        SetProgressHint(Tr("Подготовка запроса…", "Preparing request…"));
        UpdateWorkStatus();
        _lastErrorCard = null;
        _compactChat?.ShowError(null);
        _compactChat?.ShowDraft(null);
    }

    void SetProgressHint(string? text)
    {
        if (text != null && _cts != null && !_suppressAnimation) _compactChat?.SetStatus(text, animate: true);
        if (_chatView.ProgressHint != null)
        {
            _chatView.Progress?.Items.Children.Remove(_chatView.ProgressHint);
            _chatView.ProgressHint = null;
        }
        if (text == null) return;
        _chatView.ProgressHint = new TextBlock { Text = text, Margin = new(0, 6, 0, 6) }.Paint(ForegroundProperty, "TextMuted");
        EnsureProgress().Items.Children.Add(_chatView.ProgressHint);
    }

    void FinishProgress(string title)
    {
        FlushModelProgress();
        if (_chatView.Progress is not { } progress) return;
        ReleaseStickyProgress();
        SetProgressHint(null);
        if (progress.Items.Children.Count == 0) SetProgressHint(Tr("Нет подробностей по этому запросу", "No details for this request"));
        progress.Finish(title);
        _chatView.ActiveTools.Clear();
        _chatView.FinishedToolStatus = null;
        _workStatusTimer?.Stop();
        ResetProgressStep();
    }

    void ResetProgressStep()
    {
        FlushModelProgress();
        _chatView.Actions = null;
        _chatView.ReasoningRow = null;
        _chatView.ReconnectRow = null;
    }

    void UpdateWorkStatus()
    {
        _workStatusTimer?.Stop();
        if (_chatView.Progress is not { IsRunning: true } progress) return;
        long now = Environment.TickCount64, delay = 0;
        bool reconnecting = progress.ReconnectStatus != null;
        bool confirming = CurrentRun?.Question != null || Taskbar.ProgressState == TaskbarItemProgressState.Paused;
        var status = progress.ReconnectStatus ?? (confirming ? Tr("Ожидаю подтверждения…", "Waiting for confirmation…") : null)
            ?? _chatView.ActiveTools.Values.FirstOrDefault();
        if (status == null && _chatView.FinishedToolStatus is { } finished && finished.Until > now)
        {
            status = finished.Status;
            delay = finished.Until - now;
        }
        else if (_chatView.FinishedToolStatus is { } previous && previous.Until <= now) _chatView.FinishedToolStatus = null;
        status ??= _preparingAnswer ? Tr("Рассуждаю…", "Reasoning…") : Tr("Думаю…", "Thinking…");
        if (delay > 0 && !_suppressAnimation)
        {
            var interval = TimeSpan.FromMilliseconds(delay);
            _workStatusTimer ??= new DispatcherTimer(interval, DispatcherPriority.Background, (_, _) => UpdateWorkStatus(), Dispatcher);
            _workStatusTimer.Interval = interval;
            _workStatusTimer.Start();
        }
        bool animate = !_suppressAnimation && !reconnecting && !confirming;
        if (!animate || progress.Label.TargetText != status) progress.SetTitle(status, animate: animate);
        _compactChat?.SetStatus(status, reconnecting ? "Text" : "TextMuted", animate);
    }

    void ShowReconnect(int attempt, int total)
    {
        FlushModelProgress();
        var status = Tr($"Переподключение {attempt}/{total}", $"Reconnecting {attempt}/{total}");
        if (_chatView.ReconnectRow == null)
        {
            var label = new TextBlock { VerticalAlignment = VerticalAlignment.Center }.Paint(ForegroundProperty, "TextMuted");
            AddProgressItem(new DockPanel
            {
                MinHeight = 25,
                Children = { GlyphText(Glyphs.Wifi, 14, "TextMuted", new(0, 0, 8, 0)), label },
            });
            _chatView.ReconnectRow = label;
        }
        _chatView.ReconnectRow.Text = status;
        EnsureProgress().SetReconnectStatus(status);
        UpdateWorkStatus();
    }

    void ClearReconnect()
    {
        _chatView.ReconnectRow = null;
        if (_chatView.Progress is not { ReconnectStatus: not null } progress) return;
        progress.SetReconnectStatus(null);
        UpdateWorkStatus();
    }

    void ShowThinking()
    {
        ResetProgressStep();
        _chatView.Progress?.SetReconnectStatus(null);
        SetProgressHint(null);
        UpdateWorkStatus();
    }

    void OnModelProgress(ModelProgress progress)
    {
        if (!string.IsNullOrWhiteSpace(progress.Commentary))
        {
            FlushModelProgress();
            ClearReconnect();
            AddProgressItem(ProgressText(progress.Commentary, Tr("Промежуточное сообщение", "Interim message")));
        }
        if (string.IsNullOrWhiteSpace(progress.Reasoning)) return;
        ClearReconnect();
        _pendingModelProgress = progress;
        if (_suppressAnimation)
        {
            FlushModelProgress();
            return;
        }
        _modelProgressTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => FlushModelProgress(), Dispatcher);
        _modelProgressTimer.Start();
    }

    void FlushModelProgress()
    {
        _modelProgressTimer?.Stop();
        if (_pendingModelProgress is not { } progress) return;
        _pendingModelProgress = null;
        if (progress.Reasoning is not { Length: > 0 } markdown) return;
        if (_chatView.ReasoningRow is not { } row)
        {
            row = ProgressText(markdown, Tr("Рассуждения модели", "Model reasoning"));
            AddProgressItem(row);
            _chatView.ReasoningRow = row;
        }
        else if (!row.Selection.IsEmpty || row.IsMouseCaptureWithin) row.Tag = ChatDocument(markdown, "TextSoft");
        else
        {
            row.Tag = null;
            row.Document = ChatDocument(markdown, "TextSoft");
        }
    }

    void OnAssistantDelta(string? text, bool usesTools)
    {
        if (text == null)
        {
            ClearDraft();
            UpdateWorkStatus();
            return;
        }
        if (text.Length > 0 || usesTools) ClearReconnect();
        _draftText.Append(text);
        _draftIsProgress |= usesTools;
        bool preparing = !_draftIsProgress && (_preparingAnswer || !string.IsNullOrWhiteSpace(text));
        if (_preparingAnswer != preparing)
        {
            _preparingAnswer = preparing;
            UpdateWorkStatus();
        }
        _draftTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) =>
        {
            _draftTimer?.Stop();
            RenderDraft();
        }, Dispatcher);
        _draftTimer.Start();
    }

    void RenderDraft()
    {
        var text = _draftText.ToString().TrimStart();
        _compactChat?.ShowDraft(_draftIsProgress ? null : text);
        if (text.Length == 0) return;
        var document = ChatDocument(text, _draftIsProgress ? "TextSoft" : "Text");
        if (_draftView == null)
        {
            _draftView = ReadOnlyChatText(document, Tr("Ответ агента", "Agent response"));
            _draftView.Margin = new(-5, 2, -5, 6);
            _draftView.ContextMenu = (ContextMenu)Application.Current.Resources["ReadOnlyTextMenu"];
            if (!_draftIsProgress) AppendToChat(_draftView);
        }
        else if (!_draftView.Selection.IsEmpty || _draftView.IsMouseCaptureWithin) _draftView.Tag = document;
        else
        {
            _draftView.Tag = null;
            _draftView.Document = document;
        }
        if (_draftIsProgress && _draftView.Parent != EnsureProgress().Items)
        {
            ChatPanel.Children.Remove(_draftView);
            AutomationProperties.SetName(_draftView, Tr("Промежуточное сообщение", "Interim message"));
            AddProgressItem(_draftView);
        }
    }

    void ClearDraft(bool interrupted = false)
    {
        _draftTimer?.Stop();
        var partial = interrupted && !_draftIsProgress ? _draftText.ToString() : null;
        if (interrupted && _draftText.Length > 0)
        {
            _draftIsProgress = true;
            RenderDraft();
            if (_draftView != null) AutomationProperties.SetName(_draftView, Tr("Незавершённый ответ", "Incomplete response"));
        }
        else if (_draftView?.Parent is Panel parent) parent.Children.Remove(_draftView);
        _draftText.Clear();
        _draftView = null;
        _draftIsProgress = false;
        _preparingAnswer = false;
        _compactChat?.ShowDraft(partial);
    }

    void OnAssistantText(string markdown, TimeSpan? elapsed, DateTimeOffset sentAt, ServerConversation.LocalReplySource? localReply)
    {
        ClearReconnect();
        FlushModelProgress();
        ClearDraft();
        if (elapsed != null)
        {
            ShowFinalAnswer(markdown, elapsed, sentAt, localReply);
            if (!string.IsNullOrWhiteSpace(markdown)) WarmReadAloud(markdown);
            SyncCompactChat();
            _compactChat?.SetStatus(string.IsNullOrWhiteSpace(markdown) ? Tr("Запрос завершён", "Request complete") : Tr("Ответ готов", "Response ready"), "Success");
        }
        else if (!string.IsNullOrWhiteSpace(markdown)) AddProgressItem(ProgressText(markdown, Tr("Промежуточное сообщение", "Interim message")));
    }

    void ShowFinalAnswer(string markdown, TimeSpan? elapsed, DateTimeOffset? sentAt, ServerConversation.LocalReplySource? localReply)
    {
        EnsureProgress();
        FinishProgress(elapsed is { } time ? Tr("Выполнил за ", "Completed in ") + Tokens.Duration(time) : Tr("Выполнено", "Completed"));
        _chatView.Progress = null;
        _chatView.ProgressHint = null;
        if (!string.IsNullOrWhiteSpace(markdown)) AddAssistantMessage(markdown, sentAt, localReply);
    }

    RichTextBox ProgressText(string markdown, string label)
    {
        var text = ChatText(markdown, "TextSoft", label);
        text.Margin = text.Margin with { Top = 6, Bottom = 6 };
        return text;
    }

    void AddProgressItem(UIElement item)
    {
        SetProgressHint(null);
        _chatView.Actions = null;
        _chatView.ReasoningRow = null;
        _chatView.ReconnectRow = null;
        EnsureProgress().Items.Children.Add(item);
    }

    void CompletePlan(string id, string argumentsJson, string output, bool isError)
    {
        if (isError)
        {
            CompleteToolRow(AddToolRow(id, "update_plan", argumentsJson), output, true);
            return;
        }
        var items = ChatPresentation.PlanItems(ParseObject(argumentsJson));
        if (items.Count == 0) return;
        SetProgressHint(null);
        EnsureProgress().SetPlan(items, animate: !_suppressAnimation);
    }

    ProgressSection AddProgressTool(string glyph, string title, UIElement item)
    {
        SetProgressHint(null);
        _chatView.ReasoningRow = null;
        var group = _chatView.Actions ??= ProgressSection.Collapsed(title, glyph, EnsureProgress().Items);
        group.AddAction(glyph, title, item);
        return group;
    }

}
