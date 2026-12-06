using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public interface IWorkspaceCertificateService
{
    Task<WorkspaceCertificate> ImportAsync(Stream stream, string fileName, string? password, CancellationToken token);
}
