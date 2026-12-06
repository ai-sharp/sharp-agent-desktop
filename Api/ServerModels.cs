namespace SharpAgent.Api;

public sealed record UsageInfo(long PromptTokens, long CompletionTokens, long CachedTokens = 0, long ReasoningTokens = 0, long Requests = 1, long? ReportedTotalTokens = null)
{
    internal long TotalTokens => ReportedTotalTokens ?? (PromptTokens + CompletionTokens);

    internal UsageInfo Add(UsageInfo other) => new(PromptTokens + other.PromptTokens, CompletionTokens + other.CompletionTokens,
        CachedTokens + other.CachedTokens, ReasoningTokens + other.ReasoningTokens, Requests + other.Requests, TotalTokens + other.TotalTokens);

    internal static UsageInfo Read(JsonObject data) => new(Long(data["input_tokens"] ?? data["prompt_tokens"]),
        Long(data["output_tokens"] ?? data["completion_tokens"]), Long(data["cache_read_tokens"] ?? data["cached_tokens"]),
        Long(data["reasoning_tokens"]), data["requests"] != null ? Long(data["requests"])
            : data["total_tokens"] != null || data["input_tokens"] != null || data["output_tokens"] != null ||
                data["prompt_tokens"] != null || data["completion_tokens"] != null ? 1 : 0,
        data["total_tokens"] is { } total ? Long(total) : null);
}

public sealed record ModelProgress(string? Reasoning = null, string? Commentary = null);

public sealed record ModelInfo(string Id, long? ContextTokens, bool? Vision, bool Chat, bool Images, string[] Efforts, string? Name = null,
    string[]? VoiceModes = null, int? MaxOutputTokens = null, bool AdaptiveThinking = false);

public sealed class ApiException(string message, HttpStatusCode? status = null, bool retryable = false, string? code = null) : Exception(message)
{
    public HttpStatusCode? StatusCode { get; } = status;
    public bool Retryable { get; } = retryable;
    public string? Code { get; } = code;
}
