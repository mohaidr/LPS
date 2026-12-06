using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using LPS.Infrastructure.LPSClients.Certificates;
using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspaceCertificateService(WorkspaceOptions options) : IWorkspaceCertificateService
{
    public async Task<WorkspaceCertificate> ImportAsync(Stream stream, string fileName, string? password, CancellationToken token)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (extension is not (".pfx" or ".p12"))
            throw new ArgumentException("Choose a PFX or P12 certificate containing its private key.");
        var bytes = new byte[WorkspaceCertificateLimits.MaximumBytes + 1];
        var length = 0;
        while (length < bytes.Length)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(length), token);
            if (count == 0) break;
            length += count;
        }
        if (length == 0 || length > WorkspaceCertificateLimits.MaximumBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new ArgumentException("Choose a non-empty certificate file no larger than 1 MiB.");
        }

        var directory = Path.Combine(Path.GetFullPath(options.DataDirectory), "certificates");
        Directory.CreateDirectory(directory);
        var name = Path.GetFileNameWithoutExtension(fileName);
        name = new string(name.Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_').ToArray());
        name = name[..Math.Min(name.Length, 60)];
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-{name}{extension}");
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}{extension}");
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (OperatingSystem.IsWindows())
                {
                    using var identity = WindowsIdentity.GetCurrent();
                    var owner = identity.User ?? throw new InvalidOperationException("The Workspace user could not be identified.");
                    var security = new FileSecurity();
                    security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                    security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, AccessControlType.Allow));
                    new FileInfo(temporary).SetAccessControl(security);
                }
                else
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                await file.WriteAsync(bytes.AsMemory(0, length), token);
            }
            try
            {
                using var certificate = ClientCertificateLoader.Load(temporary, password);
                if (!certificate.HasPrivateKey)
                    throw new ArgumentException("The certificate has no private key. Choose a PFX or P12 containing its private key.");
            }
            catch (CryptographicException exception)
            {
                throw new ArgumentException("The certificate could not be opened. Check the file and its password.", exception);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path);
            return new WorkspaceCertificate(path);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
