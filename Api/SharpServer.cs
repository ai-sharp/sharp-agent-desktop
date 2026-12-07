using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace SharpAgent.Api;

sealed class SharpServer(Uri address, string? token = null)
{
    internal sealed record WorkspaceFile(string Route, string Name);
    internal sealed record VoiceTurn(string Intent, string? Reply, string? Edited);
    internal sealed record VoiceExchange(string User, string Assistant);

    static readonly HttpClient Http = AppNetwork.Client(TimeSpan.FromSeconds(45), redirects: false, cookies: false);
    internal const string DefaultAddress = "http://localhost:8080/api/v1";
    internal Uri Address => address;
    internal bool Authenticated => token != null;
    internal event Action? Expired;
    internal void Invalidate() => token = null;

    internal static Uri ParseAddress(string value)
    {
        if (!Uri.TryCreate(value.Trim().TrimEnd('/'), UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ApiException(Tr("Введите HTTPS-адрес сервера. Для localhost можно использовать HTTP.", "Enter the server’s HTTPS address. Localhost can use HTTP."));
        return new((uri.AbsolutePath == "/" ? uri.GetLeftPart(UriPartial.Authority) + "/api/v1" : uri.AbsoluteUri) + "/");
    }

    internal Task<JsonNode?> GetAsync(string path, CancellationToken ct = default) => SendAsync(HttpMethod.Get, path, ct: ct);
    internal Task<JsonNode?> PostAsync(string path, object? payload = null, CancellationToken ct = default, string? id = null) =>
        SendAsync(HttpMethod.Post, path, payload, ct, id);
    internal Task<JsonNode?> PatchAsync(string path, object payload) => SendAsync(HttpMethod.Patch, path, payload);
    internal Task<JsonNode?> ConfigureProviderAsync(string provider, string key) =>
        SendAsync(HttpMethod.Put, "providers/" + Uri.EscapeDataString(provider), new { api_key = key });
    internal Task<JsonNode?> DeleteAsync(string path) => SendAsync(HttpMethod.Delete, path);

    async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? payload = null, CancellationToken ct = default, string? id = null)
    {
        using var request = Request(method, path);
        if (payload != null) request.Content = JsonContent.Create(payload);
        if (id != null) request.Headers.Add("Idempotency-Key", id);
        using var response = await Http.SendAsync(request, ct);
        await CheckAsync(response, ct);
        var content = await response.Content.ReadAsByteArrayAsync(ct);
        return content.Length == 0 ? null : JsonNode.Parse(content);
    }

    internal async Task<string> UploadAsync(Attachment attachment, CancellationToken ct)
    {
        using var file = File.OpenRead(attachment.Path);
        using var request = Request(HttpMethod.Post, "attachments?name=" + Uri.EscapeDataString(attachment.Name));
        request.Content = new StreamContent(file);
        request.Content.Headers.ContentLength = file.Length;
        using var response = await Http.SendAsync(request, ct);
        await CheckAsync(response, ct);
        var result = await response.Content.ReadFromJsonAsync<JsonNode>(ct);
        return UploadedPath(result);
    }

    internal static string UploadedPath(JsonNode? result)
    {
        var path = Str(result?["workspace_path"] ?? result?["path"]);
        if (path == null || !path.StartsWith("sharp-uploads/", StringComparison.Ordinal) || FileInWorkspace(path) == null)
            throw new JsonException("Invalid attachment path.");
        return path;
    }

    internal static WorkspaceFile? FileInWorkspace(string path)
    {
        var match = Regex.Match(path.Trim(), @"(?:^|/)(?:sharp-exports/|sharp-uploads/(?<id>[0-9a-f-]{36})/)(?<name>[\p{L}\p{N}][\p{L}\p{N} ._()\-]{0,119})\z");
        if (!match.Success) return null;
        var name = match.Groups["name"].Value;
        return match.Groups["id"].Success
            ? Guid.TryParseExact(match.Groups["id"].Value, "D", out var id) ? new("attachments/" + id, name) : null
            : new("artifacts/" + Uri.EscapeDataString(name), name);
    }

    internal async Task<byte[]> DownloadAsync(WorkspaceFile file)
    {
        using var request = Request(HttpMethod.Get, file.Route);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        await CheckAsync(response, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await response.Content.LoadIntoBufferAsync(20 << 20).WaitAsync(timeout.Token);
        return await response.Content.ReadAsByteArrayAsync(timeout.Token);
    }

    internal async Task<string> TranscribeAsync(byte[] wav, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Post, "audio/transcriptions");
        request.Content = new ByteArrayContent(wav);
        request.Content.Headers.ContentType = new("audio/wav");
        using var response = await Http.SendAsync(request, ct);
        await CheckAsync(response, ct);
        var result = await response.Content.ReadFromJsonAsync<JsonNode>(ct);
        return Str(result?["text"]) ?? "";
    }

    internal async Task<string?> AdaptVoiceTextAsync(string text, bool spoken, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(spoken ? 28 : 18));
        try
        {
            var result = await PostAsync("audio/text", new { text, spoken }, timeout.Token);
            return Str(result?["text"])?.Trim();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is ApiException or HttpRequestException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    internal async Task<VoiceTurn> LiveVoiceAsync(string text, bool active, bool improve, VoiceExchange[] recent, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(24));
        try
        {
            var data = await PostAsync("audio/conversation", new { text, active, improve, recent }, timeout.Token);
            var edited = Str(data?["edited"]);
            return new(Str(data?["intent"]) ?? "", Str(data?["reply"]), string.IsNullOrWhiteSpace(edited) ? null : edited);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is ApiException or HttpRequestException or OperationCanceledException or JsonException)
        {
            return new("", null, null);
        }
    }

    internal async Task ReadEventsAsync(string run, Func<string, string, JsonNode?, Task<bool>> handle, string? cursor, CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, $"runs/{run}/events");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (cursor != null) request.Headers.Add("Last-Event-ID", cursor);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        await CheckAsync(response, timeout.Token);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        const int maxEvent = 1 << 20;
        string? kind = null, id = null;
        var data = new StringBuilder();
        var line = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), timeout.Token)) > 0)
        {
            for (int i = 0; i < read; i++)
            {
                if (buffer[i] != '\n')
                {
                    if (line.Length >= maxEvent) throw new IOException("SSE line exceeds the size limit.");
                    line.Append(buffer[i]);
                    continue;
                }
                var value = line.ToString().TrimEnd('\r');
                line.Clear();
                if (value.Length == 0)
                {
                    if (kind != null && id != null && data.Length != 0 && !await handle(kind, id, JsonNode.Parse(data.ToString()))) return;
                    kind = id = null;
                    data.Clear();
                }
                else if (value.StartsWith("event:", StringComparison.Ordinal)) kind = value[6..].TrimStart(' ');
                else if (value.StartsWith("id:", StringComparison.Ordinal)) id = value[3..].TrimStart(' ');
                else if (value.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length + value.Length > maxEvent) throw new IOException("SSE event exceeds the size limit.");
                    data.AppendLine(value[5..].TrimStart(' '));
                }
            }
        }
    }

    HttpRequestMessage Request(HttpMethod method, string path)
    {
        var target = new Uri(address, path);
        if (target.Scheme != address.Scheme || target.Authority != address.Authority ||
            !target.AbsolutePath.StartsWith(address.AbsolutePath, StringComparison.Ordinal))
            throw new ApiException("Invalid server API path.");
        var request = new HttpRequestMessage(method, target);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    async Task CheckAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.Unauthorized && token != null)
        {
            token = null;
            Expired?.Invoke();
        }
        string? code = null;
        try { code = Str((await response.Content.ReadFromJsonAsync<JsonObject>(ct))?["error"]); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { }
        var message = code switch
        {
            "invalid_credentials" => Tr("Неверный email или пароль.", "Incorrect email or password."),
            "invalid_registration" or "registration_password_too_short" => Tr("Пароль нового аккаунта должен содержать не менее 6 символов.", "A new account needs a password of at least 6 characters."),
            "password_too_long" => Tr("Пароль может содержать не более 1024 символов.", "Passwords can contain at most 1024 characters."),
            "registration_no_workspace" => Tr("На сервере нет свободного рабочего пространства для регистрации.", "The server has no workspace available for registration."),
            "try_again_later" => Tr("Слишком много попыток. Попробуйте через минуту.", "Too many attempts. Try again in a minute."),
            "provider_setup_disabled" => Tr("Подключение провайдеров из приложения выключено на сервере.", "Provider setup from the app is disabled on this server."),
            "invalid_provider_key" => Tr("Проверьте API-ключ провайдера.", "Check the provider API key."),
            "provider_key_rejected" => Tr("Провайдер отклонил API-ключ.", "The provider rejected the API key."),
            "provider_no_models" => Tr("По этому ключу провайдер не вернул модели для чата.", "The provider returned no chat models for this key."),
            "provider_unavailable" => Tr("Серверу не удалось получить список моделей от провайдера.", "The server could not load models from the provider."),
            "workspace_busy" => Tr("На сервере уже выполняется запрос в этом рабочем пространстве.", "A request is already running in this server workspace."),
            _ => Tr($"Сервер вернул ошибку HTTP {(int)response.StatusCode}.", $"The server returned HTTP {(int)response.StatusCode}.") + (code == null ? "" : $" ({code})"),
        };
        throw new ApiException(message, response.StatusCode, retryable: (int)response.StatusCode >= 500, code: code);
    }
}
