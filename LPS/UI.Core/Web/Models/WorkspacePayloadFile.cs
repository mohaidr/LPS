using Microsoft.AspNetCore.Http;

namespace LPS.UI.Core.Web.Models;

public static class WorkspacePayloadFileLimits
{
    public const long MaximumBytes = 100L * 1024 * 1024;
}

/// <summary>Imports a browser-selected payload file into local Workspace storage.</summary>
public sealed record UploadWorkspacePayloadFileRequest
{
    public IFormFile? File { get; init; }
}

/// <summary>A reusable local payload path, original filename, and size in bytes.</summary>
public sealed record WorkspacePayloadFile(string Path, string FileName, long Size);
