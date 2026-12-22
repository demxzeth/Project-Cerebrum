namespace Cerebrum.Core.Llm;

/// <summary>
/// Prevents already-streamed valid replies from being overwritten by a generic fallback placeholder
/// when a provider (e.g. Antigravity CLI) fails or returns an empty final chunk after streaming.
/// </summary>
public static class DialogueReplyGuard
{
    public static string ResolveFinalReply(
        string? parsedVisibleReply,
        string? lastValidStreamedPreview,
        bool hadToolCalls,
        bool failedAfterStream,
        string fallbackReply)
    {
        if (!failedAfterStream && !string.IsNullOrWhiteSpace(parsedVisibleReply))
        {
            return parsedVisibleReply.Trim();
        }

        if (!string.IsNullOrWhiteSpace(lastValidStreamedPreview) && (failedAfterStream || !hadToolCalls))
        {
            return lastValidStreamedPreview.Trim();
        }

        if (!string.IsNullOrWhiteSpace(parsedVisibleReply))
        {
            return parsedVisibleReply.Trim();
        }

        if (hadToolCalls)
        {
            return string.Empty;
        }

        return fallbackReply ?? string.Empty;
    }
}
