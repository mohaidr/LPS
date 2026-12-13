namespace LPS.UI.Core.Web.Models;

/// <summary>The bounded sent request and received response from a workspace API preview.</summary>
public sealed record WorkspaceRequestResult(
    int StatusCode,
    string ReasonPhrase,
    string HttpVersion,
    IReadOnlyDictionary<string, string[]> Headers,
    string Body,
    string BodyEncoding,
    int BodyBytes,
    bool Truncated,
    double ElapsedMilliseconds,
    string? BodyBase64 = null,
    WorkspaceSentRequest? Request = null);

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