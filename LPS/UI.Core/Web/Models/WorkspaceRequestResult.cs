namespace LPS.UI.Core.Web.Models;

/// <summary>The outcome of a Workspace API check: bounded HTTP details, a skip reason, or a page error.</summary>
public sealed record WorkspaceRequestResult(
    int? StatusCode,
    string ReasonPhrase,
    string HttpVersion,
    IReadOnlyDictionary<string, string[]> Headers,
    string Body,
    string BodyEncoding,
    int BodyBytes,
    bool Truncated,
    double ElapsedMilliseconds,
    string? BodyBase64 = null,
    WorkspaceSentRequest? Request = null,
    bool Skipped = false,
    string? SkipReason = null,
    IReadOnlyList<WorkspaceResolvedVariable>? ResolvedVariables = null,
    bool ResolvedVariablesTruncated = false,
    string? Error = null);

/// <summary>A bounded copy of an expression and its actual resolved text during one page's execution.</summary>
public sealed record WorkspaceResolvedVariable(string Expression, string Value, bool Truncated = false);

/// <summary>The resolved HTTP client request, including a bounded copy of its serialized body, not a raw network capture.</summary>
public sealed record WorkspaceSentRequest(
    string Method,
    string Url,
    string HttpVersion,
    IReadOnlyDictionary<string, string[]> Headers,
    string Body,
    string BodyEncoding,
    int BodyBytes,
    bool Truncated,
    long TotalBodyBytes,
    string? BodyBase64 = null);