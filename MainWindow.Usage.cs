
namespace SharpAgent;

public partial class MainWindow
{
    private void UpdateUsageFlyout()
    {
        if (!IsShown(FlyoutLayer)) return;
        if (UsagePanel.IsKeyboardFocusWithin) UsageCard.Focus();
        BuildUsagePanel();
    }

    private void Context_Click(object sender, RoutedEventArgs e)
    {
        if (_agent == null || SettingsOpen) return;
        if (IsShown(FlyoutLayer))
        {
            CloseFlyout();
            return;
        }
        BuildUsagePanel();
        FlyoutLayer.Visibility = Visibility.Visible;
        if (InputManager.Current.MostRecentInputDevice is KeyboardDevice)
            Dispatcher.InvokeAsync(() =>
            {
                if (IsShown(FlyoutLayer) && !UsageCard.MoveFocus(new(FocusNavigationDirection.First))) UsageCard.Focus();
            }, DispatcherPriority.Input);
    }

    void CloseFlyout()
    {
        if (!IsShown(FlyoutLayer)) return;
        bool hadFocus = FlyoutLayer.IsKeyboardFocusWithin;
        FlyoutLayer.Visibility = Visibility.Collapsed;
        if (hadFocus) ContextButton.Focus();
    }

    void FlyoutLayer_MouseDown(object s, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, FlyoutLayer)) CloseFlyout();
    }

    void UpdateContextBanner()
    {
        var usage = _agent.Usage;
        ContextStatusText.Text = usage.Requests > 0 || _agent.History.Count == 0
            ? Tr($"Токены чата · {Tokens.Format(usage.TotalTokens)}", $"Chat tokens · {Tokens.Format(usage.TotalTokens)}")
            : Tr("Токены чата · нет данных", "Chat tokens · unavailable");
        UpdateUsageFlyout();
    }
    private void BuildUsagePanel()
    {
        UsagePanel.Children.Clear();
        AddHeader(Tr("Контекст и расход токенов", "Context and token usage"));
        var totals = _agent.Usage;
        AddUsage(Row(Tr("Этот чат", "This chat"), totals.Requests > 0
            ? totals.TotalTokens.ToString("N0", UiLanguage.Culture) + Tr(" токенов", " tokens")
            : Tr("Нет данных о расходе", "Usage unavailable")));
        if (totals.Requests > 0)
            AddUsage(Caption(Tr($"Вход: {Tokens.Format(totals.PromptTokens)} · Выход: {Tokens.Format(totals.CompletionTokens)} · Запусков с данными: {totals.Requests}",
                $"Input: {Tokens.Format(totals.PromptTokens)} · Output: {Tokens.Format(totals.CompletionTokens)} · Runs with usage: {totals.Requests}"), 2));
        if (totals.CachedTokens > 0)
            AddUsage(Caption(Tr($"Вход из кэша: {Tokens.Format(totals.CachedTokens)}", $"Cached input: {Tokens.Format(totals.CachedTokens)}"), 2));
        if (totals.ReasoningTokens > 0)
            AddUsage(Caption(Tr($"Из выхода на рассуждение: {Tokens.Format(totals.ReasoningTokens)}", $"Reasoning output: {Tokens.Format(totals.ReasoningTokens)}"), 2));
        if (_agent.History.Count > 0)
            AddUsage(Caption(Tr("Сервер не передаёт заполнение окна контекста.", "The server does not report context window occupancy."), 4));
    }

    void AddUsage(params UIElement[] elements)
    {
        foreach (var element in elements) UsagePanel.Children.Add(element);
    }

    void AddHeader(string caption) => AddUsage(new TextBlock
    {
        Text = caption, FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 10),
    }.Paint(ForegroundProperty, "Text"));
    private static TextBlock Caption(string text, double top = 0, double bottom = 0) => new TextBlock
    {
        Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, top, 0, bottom),
    }.Paint(TextBlock.ForegroundProperty, "TextDim");

    private static Grid Row(string label, string value, double topMargin = 0, bool warning = false)
    {
        var right = new TextBlock { Text = value, Margin = new Thickness(12, 0, 0, 0) }.Paint(TextBlock.ForegroundProperty, warning ? "Warning" : "Text");
        Grid.SetColumn(right, 1);
        return new()
        {
            Margin = new Thickness(0, topMargin, 0, 8), Background = Brushes.Transparent,
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children = { new TextBlock { Text = label }.Paint(TextBlock.ForegroundProperty, "TextSoft"), right },
        };
    }


}
