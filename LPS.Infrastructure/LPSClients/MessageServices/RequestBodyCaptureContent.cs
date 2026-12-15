using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LPS.Infrastructure.LPSClients.ResponseService;

namespace LPS.Infrastructure.LPSClients.MessageServices;

/// <summary>
/// Forwards the original request body while retaining a bounded prefix for logs or sent-request previews.
/// The copy limit does not truncate the outgoing body. Disposing this content also disposes the original.
/// </summary>
internal sealed class RequestBodyCaptureContent : HttpContent
{
    private readonly HttpContent _original;
    private readonly BoundedBodyBuffer _body;
    private bool _serialized;

    public RequestBodyCaptureContent(HttpContent original, int maximumBytes)
    {
        _original = original;
        _body = new BoundedBodyBuffer(maximumBytes);
        foreach (var header in original.Headers)
            Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    public long TotalBodyBytes { get; private set; }
    public bool Truncated => _body.Truncated;
    public byte[] ToArray() => _body.ToArray();

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        => SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
    {
        // Transport replays must not append multiple bodies to one request snapshot.
        if (_serialized)
        {
            await _original.CopyToAsync(stream, context, token);
            return;
        }
        _serialized = true;
        using var target = new BodyCaptureWriteStream(stream, this);
        await _original.CopyToAsync(target, context, token);
    }

    protected override bool TryComputeLength(out long length)
    {
        var contentLength = _original.Headers.ContentLength;
        length = contentLength ?? 0;
        return contentLength.HasValue;
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        _body.Append(bytes);
        TotalBodyBytes += bytes.Length;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _body.Dispose();
            _original.Dispose();
        }
        base.Dispose(disposing);
    }

    // Copies successfully forwarded bytes without taking ownership of the destination stream.
    private sealed class BodyCaptureWriteStream(Stream destination, RequestBodyCaptureContent capture) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => destination.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => destination.Flush();
        public override Task FlushAsync(CancellationToken token) => destination.FlushAsync(token);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            destination.Write(buffer);
            capture.Append(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token)
            => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        {
            await destination.WriteAsync(buffer, token);
            capture.Append(buffer.Span);
        }
    }
}
