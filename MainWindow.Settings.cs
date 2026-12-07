using Glyphs = SharpAgent.Ui.Glyphs;

namespace SharpAgent;

public partial class MainWindow
{
    enum ToastKind { Info, Success, Warning, Error }

    sealed record BannerInfo(string Glyph, string Title, string Text, string ActionText, Action Action, bool Warning);

    readonly Dictionary<string, BannerInfo> _banners = new();
    static (string? Value, string Label)[] Themes => [(null, Tr("Тёмная", "Dark")), ("light", Tr("Светлая", "Light")), ("system", Tr("Как в Windows", "Follow Windows"))];
    string? _settingsTheme;
    FrameworkElement? _settingsPage;
    bool _settingsRussian;
    bool _settingsLargeChatText;
    DispatcherTimer? _toastTimer;
    Action? _toastAction;


    void ShowToast(string text, ToastKind kind = ToastKind.Info, string? actionText = null, Action? action = null)
    {
        _compactChat?.ShowToast(text,
            kind switch { ToastKind.Success => "Success", ToastKind.Warning => "Warning", ToastKind.Error => "DangerText", _ => "TextMuted" },
            action != null ? actionText : null);
        ToastText.Text = text;
        (ToastIcon.Text, var brush) = kind switch
        {
            ToastKind.Success => (Glyphs.Check, "Success"),
            ToastKind.Warning => (Glyphs.Warning, "Warning"),
            ToastKind.Error => (Glyphs.Warning, "DangerText"),
            _ => (Glyphs.Info, "AccentText"),
        };
        ToastIcon.SetResourceReference(TextBlock.ForegroundProperty, brush);
        _toastAction = action;
        ToastAction.Content = actionText;
        ToastAction.Visibility = VisibleIf(action != null && actionText != null);
        AutomationProperties.SetLiveSetting(ToastText, kind == ToastKind.Error ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite);
        ToastHost.Visibility = Visibility.Visible;
        if (_toastTimer == null) (_toastTimer = new()).Tick += (_, _) => HideToast();
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(2 + text.Length / 15.0, 3, 12) + (action != null ? 4 : 0));
        _toastTimer.Start();
    }

    void HideToast()
    {
        _toastTimer?.Stop();
        _toastAction = null;
        ToastHost.Visibility = Visibility.Collapsed;
        _compactChat?.HideToast();
    }

    void ToastHost_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        HideToast();
    }

    void ToastAction_Click(object sender, RoutedEventArgs e)
    {
        var action = _toastAction;
        HideToast();
        action?.Invoke();
    }

    void ShowBanner(string key, string glyph, string title, string text, string actionText, Action action, bool warning = false)
    {
        _banners[key] = new(glyph, title, text, actionText, action, warning);
        RenderBanner();
    }

    void HideBanner(string key)
    {
        if (_banners.Remove(key)) RenderBanner();
    }

    BannerInfo? TopBanner => _banners.Values.OrderByDescending(b => b.Warning).FirstOrDefault();

    void RenderBanner()
    {
        var banner = TopBanner;
        Banner.Visibility = VisibleIf(banner != null);
        if (banner == null) return;
        BannerIcon.Text = banner.Glyph;
        BannerTitle.Text = banner.Title;
        BannerText.Text = banner.Text;
        BannerAction.Content = banner.ActionText;
        BannerIcon.Paint(TextBlock.ForegroundProperty, banner.Warning ? "Warning" : "AccentText");
    }

    void BannerAction_Click(object sender, RoutedEventArgs e) => TopBanner?.Action();

    void OpenSettings_Click(object sender, RoutedEventArgs e) => ShowSettings();

    void ShowSettings() => OpenSettings(null);

    void ShowKeySettings() => OpenSettings(ProviderButton);
    void OpenSettings(Control? focus)
    {
        if (WaitForChatFile(ChatFileBusy)) return;
        if (AnyRunning)
        {
            ShowToast(Tr("Остановите агента, чтобы изменить настройки", "Stop active tasks before changing settings"), ToastKind.Warning);
            return;
        }
        if (SettingsOpen) return;
        EndTalk();
        _compactChat?.Close();
        _localPlaybackStop?.Cancel();
        _settingsVoiceSpeed = VoiceSpeeds.Any(speed => speed.Value == _state.VoiceSpeed) ? _state.VoiceSpeed : 1;
        ShowChoice(VoiceSpeedButton, VoiceSpeeds, _settingsVoiceSpeed);
        DuckOtherAppsToggle.IsChecked = _state.DuckOtherApps;
        ImproveTalkDictationToggle.IsChecked = _state.ImproveTalkDictation;
        _settingsVoiceInputMode = _state.VoiceInputMode;
        _settingsRussianVoice = LocalVoice.RussianVoice(_state.RussianVoice);
        _settingsEnglishVoice = LocalVoice.EnglishVoice(_state.EnglishVoice);
        ShowVoiceOptions();
        ShowVoicePackageStatus();
        CloseFlyout();
        CloseOverlay();
        SettingsError.Visibility = Visibility.Collapsed;
        _settingsTheme = _state.Theme;
        ShowChoice(ThemeButton, Themes, _settingsTheme);
        _settingsRussian = _config.RussianLanguage;
        ShowChoice(LanguageButton, Languages, _settingsRussian);
        _settingsLargeChatText = _state.LargeChatText;
        ShowChoice(TextSizeButton, TextSizes, _settingsLargeChatText);
        LoadNetworkSettings(_config.Network, _config.VpnProfiles);
        ClearInvalidFields();
        SetTestResult("", null);
        ShowSettingsPage(focus ?? _settingsPage ?? SettingsGeneral);
        WorkArea.Visibility = Sidebar.Visibility = Visibility.Hidden;
        SettingsPage.Visibility = Visibility.Visible;
        Dispatcher.InvokeAsync(() =>
        {
            if (!SettingsOpen) return;
            focus?.BringIntoView();
            (focus ?? SettingsNav.Children.OfType<Button>().First(nav => Equals(nav.Tag, "current"))).Focus();
        }, DispatcherPriority.Input);
    }

    bool SettingsOpen => IsShown(SettingsPage);

    void ShowSettingsPage(FrameworkElement target)
    {
        var page = _settingsPage = SettingsFields.Children.OfType<FrameworkElement>().First(page => page == target || page.IsAncestorOf(target));
        foreach (var child in SettingsFields.Children.OfType<FrameworkElement>()) child.Visibility = VisibleIf(child == page);
        foreach (var nav in SettingsNav.Children.OfType<Button>().Where(nav => nav.CommandParameter != null))
            nav.Tag = Equals(nav.CommandParameter, page.Name) ? "current" : null;
        SettingsScroll.ScrollToTop();
    }

    void SettingsNav_Click(object sender, RoutedEventArgs e)
    {
        var nav = (Button)sender;
        ShowSettingsPage((FrameworkElement)FindName((string)nav.CommandParameter));
        nav.Focus();
    }

    // Dropdown rows show the current choice; their menu marks it with ✓.
    static void ShowChoice<T>(Button button, (T Value, string Label)[] choices, T value) =>
        button.Content = Array.Find(choices, choice => Equals(choice.Value, value)).Label ?? choices[0].Label;

    static void PickChoice<T>(Button button, (T Value, string Label)[] choices, T current, Action<T> choose)
    {
        var menu = new ContextMenu { PlacementTarget = button, MaxHeight = 320, MinWidth = button.ActualWidth };
        foreach (var (value, label) in choices)
        {
            var item = FileActions.Item(label.Replace("_", "__"), null, () => choose(value));
            item.IsChecked = Equals(value, current);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    void CloseSettings()
    {
        _localPlaybackStop?.Cancel();
        _networkGeneration++;
        ClearProviderSetup();
        SettingsPage.Visibility = Visibility.Collapsed;
        WorkArea.Visibility = Sidebar.Visibility = Visibility.Visible;
        if (_settingsTheme != _state.Theme) ApplyTheme();
        InputBox.Focus();
    }

    void SettingsCancel_Click(object sender, RoutedEventArgs e) => CloseSettings();

    void SettingsFields_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (e.OriginalSource is Control field) field.Tag = null;
    }

    void ClearInvalidFields()
    {
        foreach (var field in new Control[] { NetworkHost, NetworkPort, NetworkUser, NetworkSubscription, NetworkEngine })
            field.Tag = null;
    }

    void SetTestResult(string text, bool? ok)
    {
        TestKeyResult.Text = text;
        TestKeyResult.Visibility = VisibleIf(text.Length > 0);
        (var brush, TestKeyIcon.Text) = ok switch { true => ("Success", Glyphs.Check), false => ("DangerText", Glyphs.Warning), _ => ("TextMuted", "") };
        TestKeyResult.SetResourceReference(TextBlock.ForegroundProperty, brush);
        TestKeyIcon.SetResourceReference(TextBlock.ForegroundProperty, ok == true ? "Success" : "DangerText");
        AutomationProperties.SetLiveSetting(TestKeyResult, AutomationLiveSetting.Polite);
    }

    async void SettingsSave_Click(object sender, RoutedEventArgs e)
    {
        Control? invalid = null;
        void Fail(string message, Control field)
        {
            field.Tag = "invalid";
            if (invalid == null) ShowSettingsError(message);
            invalid ??= field;
        }
        ClearInvalidFields();
        var network = ReadNetworkSettings();
        try
        {
            network = network.Validate();
            if (invalid == null)
            {
                SettingsPage.IsEnabled = false;
                try
                {
                    if (await ApproveNetworkEngineAsync(network) is not { } approved) return;
                    network = approved;
                }
                finally { SettingsPage.IsEnabled = true; }
            }
        }
        catch (InvalidOperationException ex)
        {
            if (network.Mode == NetworkMode.Vpn) FindNetworkEngine();
            Fail(ex.Message, network switch
            {
                { Mode: NetworkMode.Vpn } => _vpnSelection == null ? NetworkSubscription : NetworkEngine,
                _ when Uri.CheckHostName(network.Host.Trim('[', ']')) == UriHostNameType.Unknown => NetworkHost,
                _ when !int.TryParse(network.Port, out var port) || port is < 1 or > 65_535 => NetworkPort,
                _ => NetworkUser,
            });
        }
        if (invalid != null)
        {
            ShowSettingsPage(invalid);
            SettingsScroll.UpdateLayout();
            invalid.BringIntoView();
            invalid.Focus();
            return;
        }
        var values = new Dictionary<string, string?> { ["AGENT_LANGUAGE"] = _settingsRussian ? "ru" : "en" };
        network.WriteTo(values);
        values["AGENT_VPN_PROFILES"] = string.Join(';', _vpnProfiles.Select(profile => profile.Save()));
        if (SaveEnv(values) is { } error)
        {
            ShowSettingsError(Tr("Не удалось сохранить файл .env: ", "Could not save .env: ") + error);
            return;
        }
        _state.LimitOverrideDay = null;
        _state.Theme = _settingsTheme;
        _state.VoiceSpeed = _settingsVoiceSpeed;
        _state.DuckOtherApps = DuckOtherAppsToggle.IsChecked == true;
        _state.ImproveTalkDictation = ImproveTalkDictationToggle.IsChecked == true;
        _state.VoiceInputMode = _settingsVoiceInputMode;
        _state.RussianVoice = _settingsRussianVoice;
        _state.EnglishVoice = _settingsEnglishVoice;
        bool textSizeChanged = _state.LargeChatText != _settingsLargeChatText;
        _state.LargeChatText = _settingsLargeChatText;
        ChatTextSize.Extra = _settingsLargeChatText ? 1 : 0;
        InputBox.FontSize = 14 + ChatTextSize.Extra;
        bool saved = _state.Save();
        bool languageChanged = UiLanguage.Current.Value.IsRussian != _config.RussianLanguage;
        ApplyConfig();
        if (languageChanged)
        {
            UpdateConfirmationMode();
            ApplySidebar();
        }
        if (languageChanged || textSizeChanged) RenderCurrentChat();
        CloseSettings();
        if (saved) ShowToast(Tr("Настройки сохранены", "Settings saved"), ToastKind.Success);
        else ShowToast(Tr("Не удалось сохранить часть настроек на диске.", "Could not save some settings to disk."), ToastKind.Warning);
    }

    void ShowSettingsError(string message)
    {
        SettingsError.Text = message;
        SettingsError.Visibility = Visibility.Visible;
        AutomationProperties.SetLiveSetting(SettingsError, AutomationLiveSetting.Assertive);
    }

    void ThemeButton_Click(object sender, RoutedEventArgs e) => PickChoice(ThemeButton, Themes, _settingsTheme, PreviewTheme);

    static readonly (bool Value, string Label)[] Languages = [(false, "English"), (true, "Русский")];

    static (bool Value, string Label)[] TextSizes => [(false, Tr("Обычный", "Normal")), (true, Tr("Увеличенный", "Large"))];

    void TextSizeButton_Click(object sender, RoutedEventArgs e) => PickChoice(TextSizeButton, TextSizes, _settingsLargeChatText, large =>
    {
        _settingsLargeChatText = large;
        ShowChoice(TextSizeButton, TextSizes, large);
    });

    void LanguageButton_Click(object sender, RoutedEventArgs e) => PickChoice(LanguageButton, Languages, _settingsRussian, russian =>
    {
        _settingsRussian = russian;
        ShowChoice(LanguageButton, Languages, russian);
    });

    void PreviewTheme(string? theme)
    {
        _settingsTheme = theme;
        ShowChoice(ThemeButton, Themes, theme);
        // Preview only: state.json keeps the saved theme until «Сохранить».
        var saved = _state.Theme;
        _state.Theme = _settingsTheme;
        ApplyTheme();
        _state.Theme = saved;
    }


}
