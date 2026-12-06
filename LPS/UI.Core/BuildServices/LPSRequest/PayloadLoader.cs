using LPS.Domain.LPSSession;
using LPS.Domain.Common;
using LPS.Infrastructure.Common;
using LPS.UI.Common;
using LPS.UI.Common.DTOs;

namespace LPS.UI.Core.Build.Services;

internal static class PayloadLoader
{
    public static async Task<Payload> LoadAsync(PayloadDto dto, CancellationToken token,
        Func<string, CancellationToken, Task<string>>? resolve = null)
    {
        if (dto == null) return Payload.CreateRaw(string.Empty);
        var type = dto.Type ?? (!string.IsNullOrEmpty(dto.File) ? Payload.PayloadType.Binary
            : dto.Multipart != null ? Payload.PayloadType.Multipart : Payload.PayloadType.Raw);
        if (type == Payload.PayloadType.Raw) return Payload.CreateRaw(dto.Raw ?? string.Empty);
        if (type == Payload.PayloadType.Binary)
            return Payload.CreateBinary(await File.ReadAllBytesAsync(await FilePath(dto.File), token));
        if (type != Payload.PayloadType.Multipart)
            throw new ArgumentException($"Unsupported payload type: {type}");
        if (dto.Multipart == null || (dto.Multipart.Fields?.Count ?? 0) + (dto.Multipart.Files?.Count ?? 0) == 0)
            throw new ArgumentException("Multipart content must contain at least one field or file.");
        var fields = new List<TextField>();
        foreach (var field in dto.Multipart.Fields ?? [])
        {
            if (field == null || string.IsNullOrWhiteSpace(field.Name))
                throw new ArgumentException("Every multipart field needs a name.");
            fields.Add(new TextField(field.Name, field.Value ?? string.Empty,
                string.IsNullOrWhiteSpace(field.ContentType) ? "text/plain" : field.ContentType));
        }
        var files = new List<FileField>();
        foreach (var file in dto.Multipart.Files ?? [])
        {
            if (file == null) throw new ArgumentException("Multipart file configuration is invalid.");
            var path = await FilePath(file.Path);
            var name = await Resolve(file.Name);
            if (string.IsNullOrEmpty(name)) name = Path.GetFileName(path).ToLowerInvariant();
            var contentType = await Resolve(file.ContentType);
            if (string.IsNullOrEmpty(contentType))
                contentType = MimeTypeExtensions.FromFileExtension(Path.GetExtension(path).ToLowerInvariant()).ToContentType();
            var mimeType = MimeTypeExtensions.FromContentType(contentType.Trim());
            object content = mimeType.IsTextContent()
                ? await File.ReadAllTextAsync(path, token)
                : await File.ReadAllBytesAsync(path, token);
            files.Add(new FileField(name, contentType, content));
        }
        return Payload.CreateMultipart(fields, files);

        Task<string> Resolve(string value) => resolve == null
            ? Task.FromResult(value ?? string.Empty) : resolve(value ?? string.Empty, token);

        async Task<string> FilePath(string value)
        {
            var resolved = await Resolve(value);
            if (string.IsNullOrWhiteSpace(resolved)) throw new ArgumentException("Choose a payload file or enter its local path.");
            var path = Path.GetFullPath(resolved, AppConstants.EnvironmentCurrentDirectory);
            if (!File.Exists(path)) throw new ArgumentException($"Payload file does not exist: {resolved}");
            return path;
        }
    }
}
