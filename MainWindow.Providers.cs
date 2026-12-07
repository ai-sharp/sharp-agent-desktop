using Glyphs = SharpAgent.Ui.Glyphs;

namespace SharpAgent;

public partial class MainWindow
{
    static readonly Dictionary<string, (string Russian, string English, string RussianHint, string EnglishHint)> EffortNames = new()
    {
        ["minimal"] = ("Минимальное", "Minimal", "почти без рассуждений", "Very little reasoning"),
        ["low"] = ("Низкое", "Low", "быстрее и дешевле", "Faster and cheaper"),
        ["medium"] = ("Среднее", "Medium", "баланс скорости и тщательности", "Balances speed and thoroughness"),
        ["high"] = ("Высокое", "High", "тщательнее, но дольше и дороже", "More thorough, slower and more costly"),
        ["xhigh"] = ("Очень высокое", "Very high", "для сложных задач, ещё дольше", "Takes longer for complex tasks"),
        ["max"] = ("Максимальное", "Maximum", "почти предельная тщательность", "Near maximum thoroughness"),
        ["ultra"] = ("Ультра", "Ultra", "предельная тщательность, дольше всего", "Most thorough and slowest"),
    };

    sealed record ServerModel(string Provider, string Model, string[] Efforts);

    static readonly Dictionary<string, AgentProvider> OriginalProviders = new()
    {
        ["tooken"] = AgentProvider.Tooken, ["openai-codex"] = AgentProvider.ChatGpt, ["groq"] = AgentProvider.Groq,
        ["gemini"] = AgentProvider.Gemini, ["openrouter"] = AgentProvider.OpenRouter, ["mistral"] = AgentProvider.Mistral,
        ["openai-api"] = AgentProvider.OpenAI, ["anthropic"] = AgentProvider.Anthropic,
        ["deepseek"] = AgentProvider.DeepSeek,
    };
    List<ServerModel> _serverModels = [];
    string _selectedProvider = "", _selectedModel = "";
    string? _providerToConfigure;
    bool _loadingModelCatalog;

    IEnumerable<ServerModel> ProviderModels(string provider) => _serverModels
        .Where(model => ProviderGroup(model.Provider) == ProviderGroup(provider))
        .OrderByDescending(model => model.Provider == provider);

    string? CurrentModel() => ProviderModels(_selectedProvider).FirstOrDefault(model => model.Model == _selectedModel)?.Model;

    (string Provider, string Model) ResolveServerModel(string model) => model.Length == 0 ? ("", "")
        : (ProviderModels(_selectedProvider).FirstOrDefault(choice => choice.Model == model)?.Provider ?? _selectedProvider, model);

    static string ProviderGroup(string provider)
    {
        var id = provider.ToLowerInvariant();
        var slug = id.StartsWith("custom:", StringComparison.Ordinal) ? id["custom:".Length..] : id;
        if (slug.StartsWith("sharp-", StringComparison.Ordinal) && OriginalProviders.ContainsKey(slug["sharp-".Length..]))
            return slug["sharp-".Length..];
        return id switch
        {
            "tooken-club" or "custom:tooken" or "custom:tooken-club" => "tooken",
            "chatgpt" or "codex" => "openai-codex",
            "openai" => "openai-api",
            "google" or "custom:gemini" or "custom:google" => "gemini",
            "custom:groq" => "groq",
            "custom:deepseek" => "deepseek",
            "mistral-ai" or "custom:mistral" or "custom:mistral-ai" => "mistral",
            _ => id,
        };
    }

    static string ProviderName(string provider) => ProviderGroup(provider) switch
    {
        "" => Tr("По умолчанию", "Default"),
        "openai-api" => "OpenAI API",
        "openai-codex" => "ChatGPT",
        "anthropic" => "Claude API",
        "deepseek" => "DeepSeek API",
        "groq" => "Groq",
        "gemini" => "Google Gemini",
        "openrouter" => "OpenRouter",
        "mistral" => "Mistral AI",
        "tooken" => "Tooken Club",
        _ => provider,
    };

    void ApplyProvider()
    {
        UpdateModelButton();
        if (_server?.Authenticated == true && _serverModels.Count == 0) _ = LoadModelListAsync();
    }

    async Task LoadModelListAsync(bool manual = false)
    {
        if (_loadingModelCatalog || _server is not { Authenticated: true } server) return;
        _loadingModelCatalog = true;
        UpdateModelButton();
        try
        {
            var models = await server.GetAsync("models") as JsonArray ?? [];
            if (_server != server) return;
            _serverModels = ReadServerModels(models).ToList();
            if (_selectedProvider.Length > 0 && CurrentModel() == null)
                _selectedModel = ProviderModels(_selectedProvider).FirstOrDefault()?.Model ?? _selectedModel;
            if (manual) SetTestResult(Tr($"Моделей на сервере: {_serverModels.Count}", $"Server models: {_serverModels.Count}"), true);
            HideBanner("models");
        }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or JsonException or OperationCanceledException)
        {
            if (_server != server) return;
            if (manual) SetTestResult(ex.Message, false);
            ShowBanner("models", Glyphs.Warning, Tr("Не удалось загрузить список моделей", "Could not load the model catalog"),
                ex.Message, Tr("Повторить", "Retry"), () => _ = LoadModelListAsync(), true);
        }
        finally
        {
            _loadingModelCatalog = false;
            UpdateModelButton();
        }
    }

    static IEnumerable<ServerModel> ReadServerModels(JsonArray models) => models.OfType<JsonObject>()
        .Select(model => new ServerModel(Str(model["provider"]) ?? "", Str(model["model"]) ?? "",
            model["reasoning_efforts"] is JsonArray efforts
                ? efforts.Select(Str).OfType<string>().Where(level => level.Length > 0 && level.Length <= 40).Distinct().ToArray() : []))
        .Where(model => model.Provider.Length > 0 && model.Model.Length > 0)
        .DistinctBy(model => (model.Provider, model.Model)).OrderBy(model => model.Provider).ThenBy(model => model.Model);

    void UpdateModelButton()
    {
        var label = CurrentModel() ?? (_loadingModelCatalog ? Tr("Загрузка моделей…", "Loading models…")
            : _selectedProvider.Length > 0 ? ProviderName(_selectedProvider) : Tr("Модель сервера", "Server model"));
        ModelSkeleton.Visibility = VisibleIf(_loadingModelCatalog && CurrentModel() == null);
        ModelNameText.Visibility = VisibleIf(!IsShown(ModelSkeleton));
        ModelNameText.Text = label;
        SetHint(ModelButton, label);
        ProviderButton.Content = ProviderName(_selectedProvider);
    }

    void ModelButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ModelButton, Placement = PlacementMode.Top, MaxHeight = 360 };
        var choices = _selectedProvider.Length == 0 ? _serverModels : ProviderModels(_selectedProvider);
        foreach (var choice in choices.DistinctBy(model => (ProviderGroup(model.Provider), model.Model)))
        {
            var item = FileActions.Item(choice.Model.Replace("_", "__"), null, () => _ = SelectServerModelAsync(choice.Provider, choice.Model));
            item.IsChecked = choice.Model == CurrentModel() && ProviderGroup(choice.Provider) == ProviderGroup(_selectedProvider);
            menu.Items.Add(item);
        }
        var refresh = FileActions.Item(Tr("Обновить список моделей", "Refresh model list"), Glyphs.Refresh, () => _ = LoadModelListAsync(manual: true));
        refresh.IsEnabled = !_loadingModelCatalog;
        menu.Items.Add(refresh);
        var divider = new Separator();
        var label = new MenuItem { Header = new TextBlock { Style = Theme.Style("MenuLabel"), Text = Tr("Выбрать модель", "Choose a model") }, Style = Theme.Style("EffortHeader"), Margin = new(6, 0, 6, 0) };
        var list = menu.Items.OfType<FrameworkElement>().ToList();
        // The popover template has no padding, so the list keeps the menu inset itself.
        foreach (var item in list) item.Margin = new(6, 0, 6, 0);
        if (list.Count > 0) list[^1].Margin = new(6, 0, 6, 6);
        var hidden = list.Append(divider).Append(label).ToArray();
        menu.Style = Theme.Style("EffortPickerMenu");
        menu.MinWidth = 0;
        menu.Items.Insert(0, label);
        menu.Items.Insert(0, divider);
        menu.Items.Insert(0, EffortMenuItem(CurrentEffortLevels(), () =>
        {
            bool show = !IsShown(divider);
            foreach (var item in hidden)
            {
                item.Visibility = VisibleIf(show);
                if (show) Settle(item);
            }
            return show;
        }));
        menu.Opened += (_, _) =>
        {
            if (!Theme.AnimationsEnabled || VisualTreeHelper.GetChild(menu, 0) is not FrameworkElement chrome) return;
            Settle(chrome);
            // A fading popup keeps its window for 150 ms after closing, long enough for the 50 ms fade;
            // Closed comes only after that, so the fade starts on IsOpen.
            ((Popup)menu.Parent).PopupAnimation = PopupAnimation.Fade;
            var isOpen = DependencyPropertyDescriptor.FromProperty(ContextMenu.IsOpenProperty, typeof(ContextMenu));
            void FadeOut(object? sender, EventArgs e)
            {
                if (menu.IsOpen) return;
                isOpen.RemoveValueChanged(menu, FadeOut);
                chrome.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(50)));
            }
            isOpen.AddValueChanged(menu, FadeOut);
        };
        menu.IsOpen = true;
    }

    static void Settle(UIElement element)
    {
        if (!Theme.AnimationsEnabled) return;
        static AnimationTimeline Ease(double from, double to) => new DoubleAnimationUsingKeyFrames
        {
            KeyFrames =
            {
                new DiscreteDoubleKeyFrame(from, KeyTime.FromPercent(0)),
                new SplineDoubleKeyFrame(to, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180)), new KeySpline(0, 0, 0.2, 1)),
            },
        };
        var shift = new TranslateTransform();
        element.RenderTransform = shift;
        element.BeginAnimation(OpacityProperty, Ease(0, 1));
        shift.BeginAnimation(TranslateTransform.YProperty, Ease(8, 0));
    }

    MenuItem EffortMenuItem(string[] levels, Func<bool> toggleModels)
    {
        string?[] values = [null, .. levels];
        int committed = Array.IndexOf(values, CurrentEffort());
        var modelName = ModelNameText.Text;
        var heading = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 1) };
        heading.SetResourceReference(ForegroundProperty, "AccentText");
        var chevron = new TextBlock
        {
            Text = Glyphs.ChevronDown, FontFamily = Theme.Icons, FontSize = 10, Margin = new Thickness(4, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center,
        }.Paint(ForegroundProperty, "TextDim");
        var caption = new TextBlock { Text = modelName, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 150 }.Paint(ForegroundProperty, "TextDim");
        var choose = new Button
        {
            Style = Theme.Style("RowButton"),
            Content = new StackPanel
            {
                Children = { heading, new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Children = { caption, chevron } } },
            },
            MinWidth = 102, Height = 40, Padding = new Thickness(8, 0, 8, 0), HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        AutomationProperties.SetName(choose, Tr("Выбрать модель · ", "Choose a model · ") + modelName);
        choose.Click += (_, _) => chevron.Text = toggleModels() ? Glyphs.ChevronDown : Glyphs.ChevronRight;
        var slider = new EffortSlider { Style = Theme.Style("EffortSlider"), Maximum = values.Length - 1, Value = committed, Margin = new Thickness(0, 6, 0, 0), Visibility = VisibleIf(levels.Length > 0) };
        var reset = Theme.IconButton(Glyphs.Refresh, Tr("Сбросить силу рассуждения", "Reset reasoning effort"), 28);
        reset.HorizontalAlignment = HorizontalAlignment.Right;
        reset.VerticalAlignment = VerticalAlignment.Top;
        reset.RenderTransform = new ScaleTransform(-1, 1);
        reset.RenderTransformOrigin = new Point(0.5, 0.5);
        reset.Visibility = slider.Visibility;
        reset.Click += (_, _) => slider.Value = 0;
        bool dragging = false, restoring = false;
        void ShowValue()
        {
            var value = values[(int)slider.Value];
            var entry = value != null ? EffortNames.GetValueOrDefault(value, (value, value, "", "")) : ("Обычное", "Default", "как решит модель", "Model decides");
            var (russian, english, russianHint, englishHint) = entry;
            var name = Tr(russian, english);
            var hint = Tr(russianHint, englishHint);
            heading.Text = levels.Length == 0 ? Tr("Авто", "Auto") : name;
            if (levels.Length == 0)
                heading.ToolTip = Tr("Для этой модели сервер не сообщает доступные уровни рассуждений.", "The server does not report reasoning levels for this model.");
            slider.ToolTip = name + " · " + hint;
            AutomationProperties.SetName(slider, Tr("Сила рассуждения · ", "Reasoning effort · ") + name);
            reset.IsEnabled = value != null;
        }
        void RestoreValue()
        {
            restoring = true;
            slider.Value = committed;
            restoring = false;
        }
        void Commit()
        {
            int selected = (int)slider.Value;
            if (selected == committed) return;
            committed = selected;
            var efforts = _state.ServerEfforts ??= [];
            var provider = ServerEffortKey();
            if (values[selected] is { } level) efforts[provider] = level;
            else efforts[provider] = "";
            _state.Save();
            UpdateModelButton();
        }
        slider.ValueChanged += (_, _) =>
        {
            ShowValue();
            if (!dragging && !restoring) Commit();
        };
        slider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => dragging = true));
        slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, e) =>
        {
            dragging = false;
            if (e.Canceled) RestoreValue();
            else Commit();
        }));
        ShowValue();
        var lightning = new ToggleButton
        {
            Style = Theme.Style("IconToggle"), Content = Glyphs.Lightning, Width = 28, Height = 28, IsChecked = _state.FastMode,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            ToolTip = Tr("Приоритетное выполнение, если модель его поддерживает", "Priority processing where the model supports it"),
        };
        AutomationProperties.SetName(lightning, Tr("Быстрый режим", "Fast mode"));
        lightning.Click += (_, _) =>
        {
            _state.FastMode = lightning.IsChecked == true;
            _state.Save();
            UpdateModelButton();
        };
        return new MenuItem
        {
            Header = new StackPanel
            {
                Margin = new Thickness(12, 8, 12, 12),
                Children = { new Grid { Margin = new Thickness(-6, 0, -6, 0), Children = { lightning, choose, reset } }, slider },
            },
            Style = Theme.Style("EffortHeader"),
        };
    }

    string[] CurrentEffortLevels() => ProviderModels(_selectedProvider).FirstOrDefault(model => model.Model == _selectedModel)?.Efforts ?? [];

    string ServerEffortKey() => _selectedProvider + "/" + _selectedModel;

    string? CurrentEffort()
    {
        var provider = ProviderGroup(_selectedProvider);
        var efforts = _state.ServerEfforts;
        var saved = efforts?.GetValueOrDefault(ServerEffortKey()) ?? efforts?.GetValueOrDefault(provider)
            ?? (OriginalProviders.TryGetValue(provider, out var legacy) && legacy == _config.Provider ? _config.ReasoningEffort : null);
        return saved != null && CurrentEffortLevels().Contains(saved) ? saved : null;
    }

    void ProviderButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ProviderButton, MaxHeight = 360, MinWidth = ProviderButton.ActualWidth };
        AddProviders(menu);
        var group = ProviderGroup(_selectedProvider);
        if (_providerSetupEnabled && UsesApiKey(group))
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(FileActions.Item(Tr("Изменить API-ключ…", "Change API key…"), null, () => OpenProviderSetup(group)));
        }
        var connected = _serverModels.Select(model => ProviderGroup(model.Provider)).ToHashSet();
        var available = OriginalProviders.Keys.Where(provider => !connected.Contains(provider)).ToArray();
        if (available.Length > 0)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            foreach (var provider in available)
            {
                var name = ProviderName(provider).Replace("_", "__");
                menu.Items.Add(FileActions.Item(Tr($"Подключить {name}…", $"Connect {name}…"), null, () => OpenProviderSetup(provider)));
            }
        }
        menu.IsOpen = true;
    }

    void AddProviders(ContextMenu menu)
    {
        foreach (var choice in _serverModels.DistinctBy(model => ProviderGroup(model.Provider)))
        {
            var group = ProviderGroup(choice.Provider);
            var item = FileActions.Item(ProviderName(group).Replace("_", "__"), null, () =>
            {
                if (group == ProviderGroup(_selectedProvider)) return;
                ClearProviderSetup();
                _ = SelectServerModelAsync(choice.Provider, choice.Model);
            });
            item.IsChecked = group == ProviderGroup(_selectedProvider);
            item.FontWeight = FontWeights.SemiBold;
            menu.Items.Add(item);
        }
    }

    static bool UsesApiKey(string provider) => provider != "openai-codex" && OriginalProviders.ContainsKey(provider);

    void OpenProviderSetup(string provider)
    {
        if (!SettingsOpen) OpenSettings(ProviderButton);
        if (!SettingsOpen) return;
        ShowSettingsPage(ProviderButton);
        ClearProviderSetup();
        if (!_providerSetupEnabled || !UsesApiKey(provider))
        {
            var message = provider == "openai-codex"
                ? Tr("Для ChatGPT выполните вход в Hermes на сервере и обновите список моделей.", "Sign in to ChatGPT through Hermes on the server and refresh the model list.")
                : Tr("Чтобы вводить ключ здесь, обновите Sharp Agent Server с поддержкой настройки провайдеров.", "Update Sharp Agent Server to a version with provider setup to enter a key here.");
            SetTestResult(message, false);
            return;
        }
        _providerToConfigure = provider;
        ProviderSetupLabel.Text = Tr("API-ключ · ", "API key · ") + ProviderName(provider);
        UseSavedProviderKeyButton.Visibility = VisibleIf(_config.ApiKeyFor(OriginalProviders[provider]) != null);
        ProviderSetupPanel.Visibility = Visibility.Visible;
        SetTestResult("", null);
        Dispatcher.InvokeAsync(() => ProviderSetupKey.Focus(), DispatcherPriority.Input);
    }

    void ClearProviderSetup()
    {
        _providerToConfigure = null;
        ProviderSetupKey.Clear();
        ProviderSetupPanel.Visibility = Visibility.Collapsed;
    }

    async void ConfigureProvider_Click(object sender, RoutedEventArgs e) =>
        await ConfigureProviderAsync(AppConfig.CleanKey(ProviderSetupKey.Password));

    async void UseSavedProviderKey_Click(object sender, RoutedEventArgs e)
    {
        if (_providerToConfigure is not { } provider || _server is not { } server ||
            _config.ApiKeyFor(OriginalProviders[provider]) is not { } key) return;
        if (DarkDialog.Ask(this, Tr("Подключить сохранённым ключом?", "Use the saved API key?"),
            Tr($"Ключ для {ProviderName(provider)} будет передан серверу {server.Address.Authority}.",
                $"The key for {ProviderName(provider)} will be sent to {server.Address.Authority}."),
            Tr("Подключить", "Connect")) && ReferenceEquals(server, _server))
            await ConfigureProviderAsync(key);
    }

    async Task ConfigureProviderAsync(string key)
    {
        if (_providerToConfigure is not { } provider || _server is not { Authenticated: true } server || ChatFileBusy) return;
        if (key.Length == 0)
        {
            SetTestResult(Tr("Введите API-ключ провайдера.", "Enter the provider API key."), false);
            ProviderSetupKey.Focus();
            return;
        }
        await RunChatOperationAsync(async () =>
        {
            SaveProviderKeyButton.IsEnabled = false;
            UseSavedProviderKeyButton.IsEnabled = false;
            ProviderSetupKey.IsEnabled = false;
            ProviderButton.IsEnabled = false;
            SetTestResult(Tr("Проверяю API-ключ…", "Checking the API key…"), null);
            try
            {
                var response = await server.ConfigureProviderAsync(provider, key) as JsonArray ?? [];
                if (_server != server) return;
                var choices = ReadServerModels(response).Where(model => ProviderGroup(model.Provider) == provider).ToArray();
                if (choices.Length == 0) throw new JsonException();
                _serverModels.RemoveAll(model => model.Provider == choices[0].Provider);
                _serverModels.AddRange(choices);
                if (_providerToConfigure == provider) ClearProviderSetup();
                var previousModel = ProviderGroup(_selectedProvider) == provider ? _selectedModel
                    : _config.Provider == OriginalProviders[provider] ? _config.Model : null;
                var choice = choices.FirstOrDefault(model => model.Model == previousModel) ?? choices[0];
                await ChangeServerModelAsync(choice.Provider, choice.Model);
                if (_server == server) SetTestResult(Tr($"Подключён {ProviderName(provider)} · моделей: {choices.Length}",
                    $"Connected {ProviderName(provider)} · models: {choices.Length}"), true);
            }
            catch (Exception ex) when (ex is ApiException or HttpRequestException or JsonException or OperationCanceledException)
            {
                if (_server == server) SetTestResult(ex.Message, false);
            }
            finally
            {
                SaveProviderKeyButton.IsEnabled = true;
                UseSavedProviderKeyButton.IsEnabled = true;
                ProviderSetupKey.IsEnabled = true;
                ProviderButton.IsEnabled = true;
            }
        });
    }

    Task SelectServerModelAsync(string provider, string model) => RunChatOperationAsync(async () =>
    {
        try { await ChangeServerModelAsync(provider, model); }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException) { ShowToast(ex.Message, ToastKind.Error); }
    });

    async Task ChangeServerModelAsync(string provider, string model)
    {
        if (_agent.HasActiveRun || _server is not { Authenticated: true } server ||
            (provider == _selectedProvider && model == _selectedModel)) return;
        var previous = CurrentModel();
        var agent = _agent;
        var oldProvider = _selectedProvider;
        var oldModel = _selectedModel;
        var oldChatProvider = agent.Provider;
        var oldChatModel = agent.Model;
        var language = _config.RussianLanguage ? "ru" : "en";
        await server.PatchAsync("settings", new { provider, model, language });
        if (_server != server || _agent != agent) return;
        try
        {
            agent.Provider = provider;
            agent.Model = model;
            await agent.SaveSettingsAsync();
        }
        catch
        {
            agent.Provider = oldChatProvider;
            agent.Model = oldChatModel;
            if (_server == server && server.Authenticated)
                try { await server.PatchAsync("settings", new { provider = oldProvider, model = oldModel, language }); }
                catch (Exception ex) when (ex is ApiException or HttpRequestException or JsonException or OperationCanceledException)
                {
                    App.LogError(ex);
                    ShowToast(Tr("Настройки аккаунта могли измениться. Переподключитесь к серверу.", "Account settings may have changed. Reconnect to the server."), ToastKind.Warning);
                }
            throw;
        }
        if (_server != server || _agent != agent) return;
        _selectedProvider = provider;
        _selectedModel = model;
        UpdateModelButton();
        if (previous != null && model.Length > 0 && _agent.History.Count > 0 && !SettingsOpen) AddModelChange(previous, model);
    }

    async void TestKey_Click(object sender, RoutedEventArgs e) => await LoadModelListAsync(manual: true);
}
