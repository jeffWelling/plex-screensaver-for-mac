using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Montage.Core.Tests;

/// <summary>A raw HTTP server on 127.0.0.1, so tests see exactly what was sent.</summary>
public sealed class LoopbackServer : IDisposable
{
    public sealed record Request(string Line, string Head, string Body)
    {
        public string Target => Line.Split(' ')[1];
    }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<Request, NetworkStream, CancellationToken, Task> _handler;

    public List<Request> Requests { get; } = [];
    public string Origin { get; }

    public LoopbackServer(Func<Request, NetworkStream, CancellationToken, Task> handler)
    {
        _handler = handler;
        _listener.Start();
        Origin = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = AcceptAsync();
    }

    public static async Task Respond(NetworkStream stream, string status, byte[] body, params string[] headers)
    {
        var head = new StringBuilder($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: {body.Length}\r\n");
        foreach (var header in headers) head.Append(header).Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.Append("\r\n").ToString()));
        await stream.WriteAsync(body);
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var received = new List<byte>();
            var buffer = new byte[4096];
            int end;
            while ((end = Encoding.ASCII.GetString(received.ToArray()).IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0)
            {
                var count = await stream.ReadAsync(buffer, _stop.Token);
                if (count == 0) return;
                received.AddRange(buffer.AsSpan(0, count));
            }
            var head = Encoding.ASCII.GetString(received.ToArray(), 0, end);
            var length = head.Split("\r\n").Where(h => h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                .Select(h => int.Parse(h[15..].Trim())).FirstOrDefault();
            while (received.Count < end + 4 + length)
            {
                var count = await stream.ReadAsync(buffer, _stop.Token);
                if (count == 0) return;
                received.AddRange(buffer.AsSpan(0, count));
            }
            var request = new Request(head.Split("\r\n")[0], head, Encoding.UTF8.GetString(received.ToArray(), end + 4, length));
            lock (Requests) Requests.Add(request);
            await _handler(request, stream, _stop.Token);
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
