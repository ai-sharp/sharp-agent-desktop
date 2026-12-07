using System.Windows.Documents;
using System.Windows.Media.Imaging;
using Glyphs = SharpAgent.Ui.Glyphs;

namespace SharpAgent;

public partial class MainWindow
{
    static string SessionPath => Path.Combine(AppPaths.AppFolder, "auth", "server.json");
    SharpServer? _server;
    Grid? _authorization;
    string _serverAddress = SharpServer.DefaultAddress, _workspaceTitle = "";
    bool _serverSpeechRecognition;
    bool _providerSetupEnabled;
    bool _localProjectEnabled;

    async Task ConnectOnStartupAsync()
    {
        try
        {
            if (File.Exists(SessionPath))
            {
                var saved = ParseObject(UserDataProtection.Read(File.ReadAllText(SessionPath))) ??
                    throw new JsonException(Tr("Не удалось прочитать сохранённый сеанс. Войдите снова.", "Could not read the saved session. Sign in again."));
                _serverAddress = SharpServer.ParseAddress(AuthText(saved["address"]) ?? SharpServer.DefaultAddress).AbsoluteUri.TrimEnd('/');
                var endpoint = ServerEndpoint();
                if (endpoint == SharpServer.ParseAddress(_serverAddress) && AuthText(saved["token"]) is { } token)
                {
                    await OpenServerAsync(new(endpoint, token));
                    return;
                }
            }
            ShowAuthorization();
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            SaveServerSession(null);
            ShowAuthorization(ExpiredSessionMessage());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or ApiException or JsonException or OperationCanceledException)
        {
            ShowAuthorization(ConnectionError(ex));
        }
    }

    Uri ServerEndpoint() => SharpServer.ParseAddress(
        Environment.GetEnvironmentVariable("SHARP_SERVER_URL")?.Trim() is { Length: > 0 } configured ? configured : _serverAddress);

    static string ExpiredSessionMessage() => Tr("Срок сеанса истёк. Войдите снова.", "Your session expired. Sign in again.");

    static string ConnectionError(Exception error) => error is HttpRequestException
        ? Tr("Сервер недоступен. Проверьте, что он запущен, и повторите подключение.", "The server is unavailable. Check that it is running and try again.")
        : error.Message;

    static string? AuthText(JsonNode? value) =>
        value is JsonValue json && json.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    async Task OpenServerAsync(SharpServer server)
    {
        WorkArea.IsEnabled = Sidebar.IsEnabled = false;
        if (await server.GetAsync("me") is not JsonObject profile || profile["user"] is not JsonObject user || AuthText(user["id"]) is not { } id)
            throw new JsonException(Tr("Сервер вернул некорректный профиль.", "The server returned an invalid profile."));
        _serverAddress = server.Address.AbsoluteUri.TrimEnd('/');
        var account = server.Address.AbsoluteUri + " " + id;
        if (_state.ChatAccount != account)
        {
            _extraTasks.Clear();
            _state.CurrentChat = _state.Draft = null;
            _state.ChatAccount = account;
        }
        _workspaceTitle = AuthText(profile["workspace_title"]) ?? Tr("Сервер", "Server");
        _serverSpeechRecognition = Bool((profile["audio"] as JsonObject)?["transcription"]) == true;
        _providerSetupEnabled = Bool(profile["provider_setup"]) == true;
        _localProjectEnabled = Bool(profile["local_project"]) == true;
        var settings = profile["settings"] as JsonObject;
        _selectedProvider = AuthText(settings?["provider"]) ?? "";
        _selectedModel = AuthText(settings?["model"]) ?? "";
        _chatsLoaded = false;
        _server = server;
        server.Expired += () => Dispatcher.InvokeAsync(() =>
        {
            if (ReferenceEquals(server, _server)) ResetServerSession(ExpiredSessionMessage());
        });
        _agent = CreateAgent();
        _toolContext = _agent.Context;
        ApplyWorkDir();
        await OpenStartupChatAsync();
        if (!server.Authenticated || !ReferenceEquals(server, _server)) return;
        if (_authorization != null) RootGrid.Children.Remove(_authorization);
        _authorization = null;
        WorkArea.IsEnabled = Sidebar.IsEnabled = true;
        RenderCurrentChat();
        ApplyProvider();
        InputBox.Focus();
    }

    void ShowAuthorization(string? error = null)
    {
        WorkArea.IsEnabled = Sidebar.IsEnabled = false;
        if (_authorization != null) RootGrid.Children.Remove(_authorization);
        var layer = _authorization = new Grid().Paint(BackgroundProperty, "Bg");
        Panel.SetZIndex(layer, 1000);
        Grid.SetRow(layer, 1);
        Grid.SetRowSpan(layer, 2);
        Grid.SetColumnSpan(layer, 2);
        KeyboardNavigation.SetTabNavigation(layer, KeyboardNavigationMode.Cycle);
        var logo = new IconBitmapDecoder(new Uri("pack://application:,,,/SharpAgent;component/Assets/app.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad)
            .Frames.MaxBy(frame => frame.PixelWidth)!;
        var form = new StackPanel
        {
            Width = 300, Margin = new(20), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new System.Windows.Controls.Image
                {
                    Source = logo, Width = 44, Height = 44, HorizontalAlignment = HorizontalAlignment.Center, Margin = new(0, 0, 0, 16),
                },
                Centered("Вход в Sharp Agent", 20, "TextStrong", 8, FontWeights.SemiBold),
                Centered("Введите email и пароль, чтобы продолжить.", 14, "TextDim", 24),
            },
        };
        var configuredAddress = Environment.GetEnvironmentVariable("SHARP_SERVER_URL")?.Trim();
        var address = new TextBox
        {
            Style = Theme.Style("FieldTextBox"), MaxLength = 2048,
            Text = string.IsNullOrWhiteSpace(configuredAddress) ? _serverAddress : configuredAddress,
            IsReadOnly = !string.IsNullOrWhiteSpace(configuredAddress),
        };
        form.Children.Add(Field(Tr("Адрес сервера", "Server address"), address, Glyphs.Globe));
        var email = new TextBox { Style = Theme.Style("FieldTextBox"), MaxLength = 254 };
        var password = new PasswordBox { Style = Theme.Style("FieldPasswordBox"), MaxLength = 2048 };
        form.Children.Add(Field("Email или логин", email, "\uE715"));
        form.Children.Add(Field("Пароль", password, Glyphs.Lock));
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 8) }.Paint(ForegroundProperty, "DangerText");
        form.Children.Add(status);
        SetStatus(error);
        var submit = new Button { Content = "Продолжить", Style = Theme.Style("PrimaryButton"), Height = 38, IsDefault = true, Margin = new(0, 8, 0, 0) };
        form.Children.Add(submit);
        layer.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Center });
        RootGrid.Children.Add(layer);
        Dispatcher.InvokeAsync(() => email.Focus(), DispatcherPriority.Input);
        submit.Click += async (_, _) =>
        {
            if (!form.IsEnabled) return;
            var identity = email.Text.Trim();
            var enteredPassword = password.Password;
            if (identity.Length == 0 || enteredPassword.Length == 0)
            {
                SetStatus("Укажите email или логин и пароль.");
                if (identity.Length == 0) email.Focus();
                else password.Focus();
                return;
            }
            form.IsEnabled = false;
            SetStatus(null);
            submit.Content = "Подключение…";
            bool retryPassword = false;
            try
            {
                var endpoint = SharpServer.ParseAddress(address.Text);
                var server = new SharpServer(endpoint);
                var result = await server.PostAsync("login", new { email = identity, password = enteredPassword });
                if (result is not JsonObject session || AuthText(session["access_token"]) is not { } token)
                    throw new JsonException(Tr("Сервер не вернул данные для входа.", "The server did not return valid sign-in data."));
                if (!ReferenceEquals(_authorization, layer)) return;
                var signedIn = new SharpServer(endpoint, token);
                await OpenServerAsync(signedIn);
                if (!signedIn.Authenticated || !ReferenceEquals(signedIn, _server)) return;
                SaveServerSession(token);
                password.Clear();
            }
            catch (Exception ex) when (ex is ApiException or HttpRequestException or JsonException or OperationCanceledException)
            {
                if (ex is ApiException { Code: "invalid_credentials" })
                    password.Clear();
                retryPassword = ex is ApiException { Code: "invalid_credentials" or "invalid_registration" or "registration_password_too_short" or "password_too_long" };
                SetStatus(ConnectionError(ex));
            }
            finally
            {
                form.IsEnabled = true;
                submit.Content = "Продолжить";
                if (retryPassword && ReferenceEquals(_authorization, layer)) password.Focus();
            }
        };

        void SetStatus(string? text)
        {
            status.Text = text ?? "";
            status.Visibility = VisibleIf(!string.IsNullOrEmpty(text));
        }

        static TextBlock Centered(string text, double size, string color, double bottom, FontWeight? weight = null) => new TextBlock
        {
            Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, bottom),
        }.Paint(ForegroundProperty, color);

        static StackPanel Field(string label, Control field, string glyph)
        {
            AutomationProperties.SetName(field, label);
            field.Height = 36;
            field.Padding = new(34, 0, 10, 0);
            var icon = GlyphText(glyph, 14, "TextDim", new(11, 0, 0, 0));
            icon.HorizontalAlignment = HorizontalAlignment.Left;
            icon.IsHitTestVisible = false;
            return new StackPanel
            {
                Margin = new(0, 0, 0, 8),
                Children =
                {
                    new TextBlock { Text = label, Margin = new(0, 0, 0, 4) }.Paint(ForegroundProperty, "TextSoft"),
                    new Grid { Children = { field, icon } },
                },
            };
        }
    }

    void SaveServerSession(string? token)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
            var data = JsonSerializer.Serialize(new { address = _serverAddress, token });
            var temporary = SessionPath + ".tmp";
            File.WriteAllText(temporary, UserDataProtection.Protect(data));
            File.Move(temporary, SessionPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.LogError(ex);
            ShowToast(Tr("Не удалось сохранить сеанс на этом ПК.", "Could not save the session on this PC."), ToastKind.Warning);
        }
    }

    async Task SignOutServerAsync()
    {
        if (AnyRunning || ChatFileBusy) return;
        var server = _server;
        if (server?.Authenticated != true) return;
        try { await server.PostAsync("logout"); }
        catch (Exception ex) when (ex is ApiException or HttpRequestException or OperationCanceledException)
        {
            ShowToast(ex.Message, ToastKind.Warning);
            return;
        }
        if (ReferenceEquals(_server, server)) ResetServerSession();
    }

    Inline? ServerFileLink(string candidate, string label)
    {
        if (SharpServer.FileInWorkspace(candidate) is not { } file) return null;
        var link = new Hyperlink(new Run(label)) { ToolTip = Tr("Скачать с сервера", "Download from server") };
        link.Click += (_, _) => _ = SaveWorkspaceFileAsync(file);
        return link;
    }

    async Task SaveWorkspaceFileAsync(SharpServer.WorkspaceFile file)
    {
        if (_server is not { Authenticated: true } server) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = file.Name, Title = Tr("Сохранить файл с сервера", "Save file from server") };
        if (dialog.ShowDialog(ActiveChatWindow) != true) return;
        try
        {
            var data = await server.DownloadAsync(file);
            if (_server != server) return;
            await File.WriteAllBytesAsync(dialog.FileName, data);
            ShowToast(Tr("Файл сохранён", "File saved"), ToastKind.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or ApiException or OperationCanceledException)
        {
            ShowToast(ex.Message, ToastKind.Error);
        }
    }

    void ResetServerSession(string? error = null)
    {
        _server?.Invalidate();
        foreach (var run in _runs.Values.ToArray()) run.Cancellation.Cancel();
        SaveServerSession(null);
        _server = new(SharpServer.ParseAddress(_serverAddress));
        _serverSpeechRecognition = false;
        _providerSetupEnabled = false;
        _workspaceTitle = "";
        _localProjectEnabled = false;
        if (IsShown(SearchLayer)) CloseSearch();
        if (SettingsOpen) CloseSettings();
        EndTalk();
        _compactChat?.Close();
        _localPlaybackStop?.Cancel();
        _serverModels = [];
        _chatsLoaded = false;
        _chats.Clear();
        _extraTaskWindow?.Close();
        _extraTasks.Clear();
        _chatDrafts.Clear();
        _recoverableChats.Clear();
        _talkTasks.Clear();
        _chatErrors.Clear();
        ComposerDraft = "";
        ClearPendingAttachments();
        _state.CurrentChat = _state.Draft = null;
        _state.ChatAccount = null;
        _state.Save();
        _agent = CreateAgent();
        _toolContext = _agent.Context;
        RenderChatList();
        RenderCurrentChat();
        ShowAuthorization(error);
    }
}
