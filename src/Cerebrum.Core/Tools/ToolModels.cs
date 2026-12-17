namespace Cerebrum.Core.Tools;

public sealed record ToolCallRequest(
    string Name,
    IReadOnlyDictionary<string, string> Arguments,
    bool RequiresConfirmation);

public sealed record ToolExecutionResult(
    string ToolName,
    bool Success,
    string Message);

public sealed record ParsedAssistantReply(
    string VisibleText,
    IReadOnlyList<ToolCallRequest> ToolCalls);
