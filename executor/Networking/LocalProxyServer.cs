using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MCPHub.SandboxExecutor.Networking;

/// <summary>
/// Minimal loopback-only HTTP/CONNECT proxy for AppContainer children.
/// AppContainer has no direct egress; it reaches this proxy through an explicit
/// loopback exemption and the child receives HTTP_PROXY/HTTPS_PROXY.
/// </summary>
public sealed class LocalProxyServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;
    private bool _disposed;

    public LocalProxyServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public int Port { get; }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }
            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var headerText = await ReadHeaderAsync(stream, ct);
                if (string.IsNullOrEmpty(headerText)) return;
                var lines = headerText.Split("\r\n", StringSplitOptions.None);
                var first = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (first.Length < 3) return;

                if (first[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    var (host, port) = ParseHostPort(first[1], 443);
                    using var target = await ConnectAsync(host, port, ct);
                    if (target == null)
                    {
                        await WriteAsciiAsync(stream, "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n", ct);
                        return;
                    }
                    await WriteAsciiAsync(stream, "HTTP/1.1 200 Connection Established\r\n\r\n", ct);
                    using var targetStream = target.GetStream();
                    var up = PumpAsync(stream, targetStream, ct);
                    var down = PumpAsync(targetStream, stream, ct);
                    await Task.WhenAny(up, down);
                    return;
                }

                if (!Uri.TryCreate(first[1], UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != "https"))
                {
                    await WriteAsciiAsync(stream, "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n", ct);
                    return;
                }

                using var upstream = await ConnectAsync(uri.Host, uri.Port, ct);
                if (upstream == null)
                {
                    await WriteAsciiAsync(stream, "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n", ct);
                    return;
                }

                var request = new StringBuilder();
                request.Append(first[0]).Append(' ').Append(uri.PathAndQuery).Append(" HTTP/1.1\r\n");
                var hasHost = false;
                for (var i = 1; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (line.Length == 0) continue;
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    var name = line[..colon].Trim();
                    if (name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (name.Equals("Host", StringComparison.OrdinalIgnoreCase)) hasHost = true;
                    request.Append(line).Append("\r\n");
                }
                if (!hasHost) request.Append("Host: ").Append(uri.Authority).Append("\r\n");
                request.Append("Connection: close\r\n\r\n");
                using var upstreamStream = upstream.GetStream();
                await WriteAsciiAsync(upstreamStream, request.ToString(), ct);
                var requestBodyPump = PumpAsync(stream, upstreamStream, ct);
                var responsePump = PumpAsync(upstreamStream, stream, ct);
                await Task.WhenAny(requestBodyPump, responsePump);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (SocketException) { }
            catch (Exception) { }
        }
    }

    private static (string Host, int Port) ParseHostPort(string value, int defaultPort)
    {
        var colon = value.LastIndexOf(':');
        if (colon > 0 && int.TryParse(value[(colon + 1)..], out var port))
            return (value[..colon], port);
        return (value, defaultPort);
    }

    private static async Task<TcpClient?> ConnectAsync(string host, int port, CancellationToken ct)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct);
        }
        catch
        {
            return null;
        }

        // Prefer IPv4. A machine without a usable IPv6 route otherwise spends
        // the whole connect timeout on AAAA before falling back to A.
        var ordered = addresses
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();
        foreach (var address in ordered)
        {
            var client = new TcpClient(address.AddressFamily);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                await client.ConnectAsync(address, port, timeout.Token);
                return client;
            }
            catch (Exception)
            {
                // Dispose a failed/losing attempt immediately. Racing every
                // address and abandoning the losers leaked connected sockets
                // and eventually produced intermittent 502s.
                client.Dispose();
            }
        }
        return null;
    }

    private static async Task<string> ReadHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var one = new byte[1];
        var tail = new byte[4];
        var count = 0;
        while (buffer.Length < 65536)
        {
            var read = await stream.ReadAsync(one, ct);
            if (read == 0) break;
            buffer.WriteByte(one[0]);
            tail[0] = tail[1]; tail[1] = tail[2]; tail[2] = tail[3]; tail[3] = one[0];
            count++;
            if (count >= 4 && tail[0] == '\r' && tail[1] == '\n' && tail[2] == '\r' && tail[3] == '\n')
                return Encoding.ASCII.GetString(buffer.ToArray());
        }
        return "";
    }

    private static async Task WriteAsciiAsync(NetworkStream stream, string text, CancellationToken ct)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task PumpAsync(NetworkStream source, NetworkStream destination, CancellationToken ct)
    {
        var buffer = new byte[81920];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await source.ReadAsync(buffer, ct);
                if (read == 0) break;
                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                await destination.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _listener.Stop();
        try { _acceptTask.Wait(2000); } catch { }
        _cts.Dispose();
    }
}
