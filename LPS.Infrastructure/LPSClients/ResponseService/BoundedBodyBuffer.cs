using System;
using System.Collections.Generic;
using System.IO;

namespace LPS.Infrastructure.LPSClients.ResponseService;

/// <summary>
/// "Bounded" means size-limited: keeps at most <see cref="MaximumBytes"/> of body bytes for logs or previews.
/// This is not a response-variable cache; callers control how much source data is sent or read.
/// </summary>
public sealed class BoundedBodyBuffer : IDisposable
{
    private readonly MemoryStream _body = new();

    public BoundedBodyBuffer(int maximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        MaximumBytes = maximumBytes;
    }

    public int MaximumBytes { get; }
    public bool Truncated { get; private set; }
    // Populated only when this buffer is used to inspect an incoming response.
    public Version HttpVersion { get; internal set; } = new(1, 1);
    public IReadOnlyDictionary<string, string[]> Headers { get; internal set; }
        = new Dictionary<string, string[]>();

    // One extra byte distinguishes an exact fit from a body that exceeds the limit.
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

/// <summary>Response details returned for inspection, with a size-limited body copy.</summary>
public sealed record HttpResponsePreview(
    LPS.Domain.HttpResponse Response,
    Version HttpVersion,
    IReadOnlyDictionary<string, string[]> Headers,
    byte[] Body,
    bool Truncated,
    HttpRequestPreview? Request = null);

/// <summary>Resolved sent-request details, whose body copy may be shorter than the outgoing body.</summary>
public sealed record HttpRequestPreview(
    string Method,
    string Url,
    Version HttpVersion,
    IReadOnlyDictionary<string, string[]> Headers,
    byte[] Body,
    bool Truncated,
    long TotalBodyBytes);
