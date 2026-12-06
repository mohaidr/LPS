#nullable enable

using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;

namespace LPS.Infrastructure.LPSClients.Certificates;

public static class ClientCertificateLoader
{
    public static X509Certificate2 Load(string certificatePath, string? password)
    {
        var fullPath = Path.GetFullPath(certificatePath);
        var extension = Path.GetExtension(fullPath).ToLowerInvariant();
        if (extension is ".pfx" or ".p12")
            return string.IsNullOrEmpty(password)
                ? new X509Certificate2(fullPath)
                : new X509Certificate2(fullPath, password);
        return new X509Certificate2(fullPath);
    }
}
