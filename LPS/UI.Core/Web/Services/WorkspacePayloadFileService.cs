using LPS.UI.Core.Web.Models;

namespace LPS.UI.Core.Web.Services;

public sealed class WorkspacePayloadFileService(WorkspaceOptions options) : IWorkspacePayloadFileService
{
    public async Task<WorkspacePayloadFile> ImportAsync(Stream stream, string fileName, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var name = Path.GetFileName(fileName.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Choose a payload file.");
        var safeName = new string(name.Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_').ToArray());
        if (safeName.Length > 120)
            safeName = safeName[..100] + Path.GetExtension(safeName)[..Math.Min(Path.GetExtension(safeName).Length, 20)];
        var directory = Path.Combine(Path.GetFullPath(options.DataDirectory), "payloads");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{Guid.NewGuid():N}-{safeName}");
        var temporary = path + ".tmp";
        try
        {
            long length = 0;
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[65536];
                int count;
                while ((count = await stream.ReadAsync(buffer, token)) != 0)
                {
                    length += count;
                    if (length > WorkspacePayloadFileLimits.MaximumBytes)
                        throw new ArgumentException("Payload uploads must be no larger than 100 MiB.");
                    await file.WriteAsync(buffer.AsMemory(0, count), token);
                }
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path);
            return new WorkspacePayloadFile(path, name, length);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
