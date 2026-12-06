using Microsoft.AspNetCore.Http;

namespace LPS.UI.Core.Web.Models;

public static class WorkspaceCertificateLimits
{
    public const int MaximumBytes = 1024 * 1024;
}

/// <summary>Uploads a PKCS#12 client certificate to local Workspace storage.</summary>
public sealed record UploadWorkspaceCertificateRequest
{
    public IFormFile? Certificate { get; init; }
    public string? Password { get; init; }
}

/// <summary>The local certificate path used by YAML and JSON request configuration.</summary>
public sealed record WorkspaceCertificate(string ClientCertificatePath);
