using System.Net;

namespace Muesli.Windows.Services.Mcp;

/// <param name="Command">A program name to look up on the PATH in <paramref name="Environment"/>, or a path.</param>
/// <param name="Environment">Everything the program sees. Nothing is added from Muesli's own environment.</param>
public sealed record McpProcessStart(string Command, IReadOnlyList<string> Arguments, string WorkingDirectory, IReadOnlyDictionary<string, string> Environment);

/// <summary>A running program and everything it started. Disposing ends all of it.</summary>
public interface IMcpProcess : IDisposable
{
    Stream Input { get; }
    Stream Output { get; }
    Task<int> WaitForExitAsync(CancellationToken cancellationToken);
}

public interface IMcpProcessLauncher
{
    IMcpProcess Start(McpProcessStart start);
}

/// <summary>
/// The SDK reads a server's output line by line without a limit. This ends the connection once one line, or the
/// whole session, is larger than allowed (macOS MCPBoundedStdio).
/// </summary>
internal sealed class McpBoundedOutput(Stream inner, int lineLimit, Action<bool> failed) : Stream
{
    // Lines within the limit are queued by the SDK as fast as a server writes them.
    private const long SessionLimit = 64L * 1024 * 1024;

    private long _line;
    private long _total;

    public override int Read(Span<byte> buffer) => Count(inner.Read(buffer), buffer);
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false), buffer.Span);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Count(int count, ReadOnlySpan<byte> buffer)
    {
        if (count == 0) { failed(false); return 0; }
        _total += count;
        var rest = buffer[..count];
        while (true)
        {
            var end = rest.IndexOf((byte)'\n');
            _line += end < 0 ? rest.Length : end;
            if (_line > lineLimit || _total > SessionLimit)
            {
                failed(true);
                throw new IOException("The response is larger than the connection allows.");
            }
            if (end < 0) return count;
            _line = 0;
            rest = rest[(end + 1)..];
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// macOS MCPOriginBoundHTTP: requests, and the credentials on them, only ever reach the server the user approved.
/// Redirects elsewhere are not followed, replies are cut off at the limit, and there are no cookies.
/// </summary>
internal sealed class McpOriginBoundHttp(IReadOnlyDictionary<string, string> headers, int limit, Action<bool> failed) : DelegatingHandler(new SocketsHttpHandler
{
    AllowAutoRedirect = false, UseCookies = false, Credentials = null, PreAuthenticate = false, AutomaticDecompression = DecompressionMethods.None
})
{
    private const int MaximumRedirects = 5;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        foreach (var (name, value) in headers)
        {
            request.Headers.Remove(name);
            // The protocol sets its own content headers. Anything else the request refuses would be missing silently.
            if (!request.Headers.TryAddWithoutValidation(name, value) && !name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                throw new McpConnectionException("A request header of this connection is not valid.");
        }
        // A redirected request is sent again, so its body must be readable twice.
        if (request.Content is { } content) await content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
        var origin = request.RequestUri!;
        for (var redirects = 0; ; redirects++)
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect && redirects < MaximumRedirects
                && response.Headers.Location is { } location && new Uri(request.RequestUri!, location) is var next && PermitsRedirect(origin, next))
            {
                response.Dispose();
                request.RequestUri = next;
                continue;
            }
            if (response.Content.Headers.ContentLength > limit)
            {
                response.Dispose();
                failed(true);
                throw new IOException("The response is larger than the connection allows.");
            }
            response.Content = new BoundedContent(response.Content, limit, failed);
            return response;
        }
    }

    internal static bool PermitsRedirect(Uri origin, Uri destination) =>
        origin.Scheme == destination.Scheme && origin.Port == destination.Port && destination.UserInfo.Length == 0
        && string.Equals(origin.Host, destination.Host, StringComparison.OrdinalIgnoreCase);

    private sealed class BoundedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly int _limit;
        private readonly Action<bool> _failed;

        public BoundedContent(HttpContent inner, int limit, Action<bool> failed)
        {
            (_inner, _limit, _failed) = (inner, limit, failed);
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        protected override async Task<Stream> CreateContentReadStreamAsync() =>
            new BoundedBody(await _inner.ReadAsStreamAsync().ConfigureAwait(false), _limit, _failed);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await using var body = await CreateContentReadStreamAsync().ConfigureAwait(false);
            await body.CopyToAsync(stream).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length) { length = 0; return false; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class BoundedBody(Stream inner, int limit, Action<bool> failed) : Stream
    {
        private long _total;

        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));
        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private int Count(int count)
        {
            if ((_total += count) <= limit) return count;
            failed(true);
            throw new IOException("The response is larger than the connection allows.");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
