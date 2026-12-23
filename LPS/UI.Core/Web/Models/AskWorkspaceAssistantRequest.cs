using System.Text.Json;

namespace LPS.UI.Core.Web.Models;

/// <summary>Contains only the question, recent chat context and explicitly selected results sent to Ask LPS.</summary>
public sealed record AskWorkspaceAssistantRequest(
    string? Question,
    IReadOnlyList<WorkspaceAssistantMessage>? Context = null,
    WorkspaceAssistantAttachment? ResultFile = null);

/// <summary>One user or assistant message supplied as conversational context.</summary>
public sealed record WorkspaceAssistantMessage(string? Role, string? Content);

/// <summary>A JSON results attachment explicitly selected by the user.</summary>
public sealed record WorkspaceAssistantAttachment(string? Name, JsonElement Data);

public static class WorkspaceAssistantLimits
{
    public const int QuestionBytes = 1000;
    public const int ContextMessages = 30;
    public const int ContextBytes = 100 * 1024;
    public const int AttachmentBytes = 256 * 1024;
    public const int RequestBytes = 1024 * 1024;
    public const int ResponseBytes = 1024 * 1024;
}
