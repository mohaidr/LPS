using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using LPS.Domain.LPSSession;

namespace LPS.Infrastructure.LPSClients.MessageServices;

public static class PayloadContentFactory
{
    public static HttpContent Create(Payload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Type == Payload.PayloadType.Raw)
            return new ByteArrayContent(Encoding.UTF8.GetBytes(payload.RawValue ?? string.Empty));
        if (payload.Type == Payload.PayloadType.Binary)
            return new ByteArrayContent(payload.BinaryValue)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") }
            };
        if (payload.Type != Payload.PayloadType.Multipart)
            throw new NotSupportedException($"Unsupported payload type: {payload.Type}");

        var multipart = new MultipartFormDataContent();
        foreach (var field in payload.Multipart.Fields)
        {
            var content = new StringContent(field.Value ?? string.Empty, Encoding.UTF8);
            var type = ParseContentType(field.ContentType, "text/plain");
            if (type.MediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(type.CharSet))
                type.CharSet = "utf-8";
            content.Headers.ContentType = type;
            multipart.Add(content, field.Name);
        }
        foreach (var file in payload.Multipart.Files)
        {
            HttpContent content = file.Content switch
            {
                byte[] bytes => new ByteArrayContent(bytes),
                string text => new StringContent(text, Encoding.UTF8),
                _ => throw new InvalidOperationException($"Unsupported file content type for file: {file.Name}")
            };
            content.Headers.ContentType = ParseContentType(file.ContentType, "application/octet-stream");
            multipart.Add(content, file.Name, file.Name);
        }
        return multipart;
    }

    private static MediaTypeHeaderValue ParseContentType(string value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return new MediaTypeHeaderValue(fallback);
        if (!MediaTypeHeaderValue.TryParse(value, out var type))
            throw new ArgumentException($"Invalid payload content type: {value}");
        return type;
    }
}
