using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PluginRepoProxy.Relay;

/// <summary>
/// A deliberately small HTTP proxy:
///  - CONNECT host:port   -> raw TCP tunnel (all HTTPS traffic);
///  - GET http://host/... -> forwarded once with "Connection: close" (plain HTTP, rare);
///  - GET /__prp/health   -> JSON status for the plugin.
/// Only ports 80 and 443 may be reached, and the listener is bound to 127.0.0.1 only.
/// </summary>
internal sealed class RelayServer
{
    public const string HealthPath = "/__prp/health";

    private const int MaxHeadBytes = 32 * 1024;
    private static readonly TimeSpan UpstreamConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HeadReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan HalfCloseGrace = TimeSpan.FromSeconds(10);
    private static readonly int[] AllowedPorts = [443, 80];
    private static readonly byte[] HeadTerminator = "\r\n\r\n"u8.ToArray();

    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Proxy-Connection", "Keep-Alive", "Proxy-Authorization", "Proxy-Authenticate", "TE", "Trailer", "Upgrade",
    };

    private readonly CancellationToken shutdown;

    public RelayServer(CancellationToken shutdown) => this.shutdown = shutdown;

    public async Task HandleAsync(TcpClient client)
    {
        using var _ = client;
        client.NoDelay = true;
        var stream = client.GetStream();

        try
        {
            using var headCts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            headCts.CancelAfter(HeadReadTimeout);

            var (head, extra) = await ReadHeadAsync(stream, headCts.Token);
            if (head == null)
                return;

            var lines = head.Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length != 3)
            {
                await RespondAsync(stream, 400, "Bad Request");
                return;
            }

            var (method, target, version) = (parts[0], parts[1], parts[2]);

            if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                await TunnelAsync(stream, target, extra);
            else if (target.StartsWith(HealthPath, StringComparison.Ordinal))
                await HealthAsync(stream);
            else if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                await ForwardHttpAsync(stream, method, target, version, lines, extra);
            else
                await RespondAsync(stream, 400, "Bad Request");
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // client went away or we are shutting down
        }
        catch (Exception ex)
        {
            Log.Write($"unexpected error: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task TunnelAsync(NetworkStream client, string authority, byte[] extra)
    {
        if (!TryParseAuthority(authority, out var host, out var port) || !AllowedPorts.Contains(port))
        {
            Log.Write($"CONNECT {authority} refused (bad target or port)");
            await RespondAsync(client, 403, "Forbidden");
            return;
        }

        var sw = Stopwatch.StartNew();
        var upstream = await ConnectUpstreamAsync(host, port);
        if (upstream == null)
        {
            Log.Write($"CONNECT {host}:{port} failed after {sw.ElapsedMilliseconds} ms");
            await RespondAsync(client, 502, "Bad Gateway");
            return;
        }

        using (upstream)
        {
            Log.Write($"CONNECT {host}:{port} ok in {sw.ElapsedMilliseconds} ms ({upstream.RemoteEndPoint})");
            await client.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), shutdown);

            var upstreamStream = new NetworkStream(upstream, ownsSocket: false);
            if (extra.Length > 0)
                await upstreamStream.WriteAsync(extra, shutdown);

            await PipeAsync(client, upstreamStream, upstream);
        }
    }

    private async Task ForwardHttpAsync(NetworkStream client, string method, string target, string version, string[] lines, byte[] extra)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || !AllowedPorts.Contains(uri.Port))
        {
            await RespondAsync(client, 403, "Forbidden");
            return;
        }

        var upstream = await ConnectUpstreamAsync(uri.IdnHost, uri.Port);
        if (upstream == null)
        {
            Log.Write($"{method} {uri.Host}:{uri.Port} failed");
            await RespondAsync(client, 502, "Bad Gateway");
            return;
        }

        using (upstream)
        {
            // Rewrite to origin-form and force one request per connection, so we never have to
            // parse message bodies to find request boundaries.
            var sb = new StringBuilder();
            sb.Append(method).Append(' ').Append(uri.PathAndQuery).Append(' ').Append(version).Append("\r\n");
            foreach (var line in lines.Skip(1))
            {
                if (line.Length == 0)
                    continue;
                var colon = line.IndexOf(':');
                if (colon > 0 && HopByHopHeaders.Contains(line[..colon].Trim()))
                    continue;
                sb.Append(line).Append("\r\n");
            }

            sb.Append("Connection: close\r\n\r\n");

            var upstreamStream = new NetworkStream(upstream, ownsSocket: false);
            await upstreamStream.WriteAsync(Encoding.Latin1.GetBytes(sb.ToString()), shutdown);
            if (extra.Length > 0)
                await upstreamStream.WriteAsync(extra, shutdown);

            Log.Write($"{method} {uri.Host}{uri.AbsolutePath} forwarded");
            await PipeAsync(client, upstreamStream, upstream);
        }
    }

    private static async Task HealthAsync(NetworkStream client)
    {
        var json = $"{{\"name\":\"{Program.Name}\",\"version\":\"{Program.Version}\",\"pid\":{Environment.ProcessId}}}";
        var body = Encoding.UTF8.GetBytes(json);
        var head = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await client.WriteAsync(Encoding.ASCII.GetBytes(head));
        await client.WriteAsync(body);
    }

    private async Task<Socket?> ConnectUpstreamAsync(string host, int port)
    {
        // Dual-mode socket: tries every resolved address (IPv6 and IPv4) in turn.
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        cts.CancelAfter(UpstreamConnectTimeout);
        try
        {
            await socket.ConnectAsync(new DnsEndPoint(host, port), cts.Token);
            return socket;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            Log.Write($"connect {host}:{port}: {(ex is SocketException se ? se.SocketErrorCode.ToString() : "timeout")}");
            socket.Dispose();
            return null;
        }
    }

    /// <summary>Copies both directions until one side closes, then lets the other drain briefly.</summary>
    private async Task PipeAsync(NetworkStream client, NetworkStream upstreamStream, Socket upstream)
    {
        var toUpstream = CopyAsync(client, upstreamStream);
        var toClient = CopyAsync(upstreamStream, client);

        var first = await Task.WhenAny(toUpstream, toClient);
        try
        {
            // Propagate the half-close so the other side sees EOF.
            if (first == toUpstream)
                upstream.Shutdown(SocketShutdown.Send);
            else
                client.Socket.Shutdown(SocketShutdown.Send);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        var second = first == toUpstream ? toClient : toUpstream;
        await Task.WhenAny(second, Task.Delay(HalfCloseGrace, shutdown).ContinueWith(_ => { }, TaskScheduler.Default));
    }

    private async Task CopyAsync(Stream from, Stream to)
    {
        try
        {
            await from.CopyToAsync(to, 64 * 1024, shutdown);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // one side closed; PipeAsync handles shutdown
        }
    }

    /// <summary>Reads up to and including the blank line; returns the head and any bytes read past it.</summary>
    private static async Task<(string? Head, byte[] Extra)> ReadHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeadBytes];
        var filled = 0;
        while (filled < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(filled), ct);
            if (read == 0)
                return (null, []);

            var searchFrom = Math.Max(0, filled - 3);
            filled += read;

            var idx = buffer.AsSpan(searchFrom, filled - searchFrom).IndexOf(HeadTerminator);
            if (idx >= 0)
            {
                var headEnd = searchFrom + idx;
                var head = Encoding.Latin1.GetString(buffer, 0, headEnd);
                var extra = buffer.AsSpan(headEnd + HeadTerminator.Length, filled - headEnd - HeadTerminator.Length).ToArray();
                return (head, extra);
            }
        }

        return (null, []);
    }

    private static bool TryParseAuthority(string authority, out string host, out int port)
    {
        host = string.Empty;
        port = 0;

        // [v6]:port or host:port
        var colon = authority.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(authority.AsSpan(colon + 1), out port))
            return false;

        host = authority[..colon].Trim('[', ']');
        return host.Length > 0;
    }

    private static async Task RespondAsync(NetworkStream stream, int code, string reason)
    {
        var text = $"HTTP/1.1 {code} {reason}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(text));
        }
        catch
        {
            // client already gone
        }
    }
}
