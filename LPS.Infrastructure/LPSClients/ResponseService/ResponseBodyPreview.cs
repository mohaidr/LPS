using System;
using System.Collections.Generic;
using System.IO;

namespace LPS.Infrastructure.LPSClients.ResponseService;

public sealed class ResponseBodyPreview : IDisposable
{
    private readonly MemoryStream _body = new();

    public ResponseBodyPreview(int maximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        MaximumBytes = maximumBytes;
    }

    public int MaximumBytes { get; }
    public bool Truncated { get; private set; }
    public Version HttpVersion { get; internal set; } = new(1, 1);
    public IReadOnlyDictionary<string, string[]> Headers { get; internal set; }
        = new Dictionary<string, string[]>();
    public HttpRequestPreview? Request { get; internal set; }

    internal int RemainingBytes => MaximumBytes - (int)_body.Length + 1;

    internal void Append(ReadOnlySpan<byte> bytes)
    {
        var count = Math.Min(bytes.Length, MaximumBytes - (int)_body.Length);
        _body.Write(bytes[..count]);
        Truncated |= bytes.Length > count;
    }

    public byte[] ToArray() => _body.ToArray();

    public void Dispose() => _body.Dispose();
}

public sealed record HttpResponsePreview(
    LPS.Domain.HttpResponse Response,
    Version HttpVersion,
    IReadOnlyDictionary<string, string[]> Headers,
    byte[] Body,
    bool Truncated,
    HttpRequestPreview? Request = null);

public sealed record HttpRequestPreview(
    string Method,
    string Url,
    Version HttpVersion,
    IReadOnlyDictionary<string, string[]> Headers,
    byte[] Body,
    bool Truncated,
    long TotalBodyBytes);
