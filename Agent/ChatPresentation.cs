namespace SharpAgent.Agent;

public sealed record ToolCallEvent(string Id, string Name, string ArgumentsJson, string? Preview = null);

public sealed record ToolResultEvent(string Id, string Name, string Output, bool IsError, bool IsWarning = false, FileDiff? Diff = null)
{
    internal FileChange? Change { get; init; }
    internal FileChange[]? Changes { get; init; }
    internal string? CompletedCommand { get; init; }
}

public sealed record Clarification(string Question, IReadOnlyList<string> Choices);

public sealed record SubagentUpdate(string Id, string Title, string Status, DateTimeOffset? Started = null,
    TimeSpan? Elapsed = null, string? Result = null, bool Failed = false, ToolCallEvent? Action = null)
{
    internal string? Model { get; init; }
    internal AgentProvider Provider { get; init; }
    internal string? Effort { get; init; }
    internal bool NewStep { get; init; }
    internal string? Commentary { get; init; }
    internal ToolResultEvent? CompletedAction { get; init; }
}

public sealed record ChatSummary(string Path, string Title, DateTime Updated);

static class ChatPresentation
{
    internal const string AttachmentsField = "attachments", MetaField = "meta";

    internal static string? Role(JsonNode? message) => Str((message as JsonObject)?["role"]);
    internal static bool FromVoice(JsonNode? message) => Bool(message?[MetaField]?["voice"]) == true;
    internal static DateTimeOffset? SentAtOf(JsonNode? message) =>
        DateTimeOffset.TryParseExact(Str(message?[MetaField]?["sent_at"]), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
    internal static TimeSpan? ElapsedOf(JsonNode message) => message[MetaField]?["elapsed_ms"] is { } value
        ? TimeSpan.FromMilliseconds(Long(value)) : null;

    internal static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    internal static string? ExtractText(JsonNode? content) => content is JsonArray parts
        ? string.Concat(parts.Select(part => Str((part as JsonObject)?["text"]))) : Str(content);

    internal readonly record struct PlanItem(string Step, string? Status)
    {
        internal bool Done => Status == "done";
    }

    internal static List<PlanItem> PlanItems(JsonObject? args) =>
        (args?["items"] as JsonArray)?.OfType<JsonObject>().Select(item => new PlanItem(Str(item["step"])?.Trim() ?? "", Str(item["status"])))
        .Where(item => item.Step.Length > 0).Take(20).ToList() ?? [];
    static readonly Regex ImportantText = new(@"\b(?:требован\w*|огранич\w*|услови\w*|сохрани\w*|решени\w*|важно|обязательно|только|не меня\w*|долж\w*|нельзя|без|must|required|only|preserve|decision|do not|never)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string Excerpt(string text, int limit)
    {
        if (text.Length <= limit) return text;
        const string gap = "\n…\n";
        int head = limit / 3, tail = limit / 4;
        var details = string.Join("\n", text[head..^tail].Split('\n').Select(line => line.Trim())
            .Where(line => ImportantText.IsMatch(line)).TakeLast(6).Select(line => Clip(line, 160)));
        return text[..head] + gap + (details.Length == 0 ? "" : Clip(details, limit - head - tail - 2 * gap.Length - 1) + gap) +
            text[^tail..];
    }
}
