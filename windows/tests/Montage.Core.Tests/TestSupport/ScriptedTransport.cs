using System.Text;
using Montage.Core.Networking;

namespace Montage.Core.Tests;

/// <summary>What was sent, copied because callers dispose their requests.</summary>
public sealed record SentRequest(HttpMethod Method, Uri Url, IReadOnlyDictionary<string, string> Headers, byte[]? Body)
{
    public string? Header(string name) => Headers.GetValueOrDefault(name);

    public string? Query(string name)
    {
        foreach (var part in Url.Query.TrimStart('?').Split('&'))
        {
            var pair = part.Split('=', 2);
            if (Uri.UnescapeDataString(pair[0]) == name) return pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : "";
        }
        return null;
    }
}

public sealed class ScriptedTransport : INetworkTransport
{
    private readonly Func<SentRequest, CancellationToken, Task<byte[]>> _handler;
    private readonly object _gate = new();
    private readonly List<SentRequest> _requests = [];

    public ScriptedTransport(Func<SentRequest, CancellationToken, Task<byte[]>> handler) => _handler = handler;

    public ScriptedTransport(Func<SentRequest, byte[]> handler) : this((request, _) => Task.FromResult(handler(request))) { }

    public ScriptedTransport(string response) : this(_ => Encoding.UTF8.GetBytes(response)) { }

    public IReadOnlyList<SentRequest> Requests
    {
        get { lock (_gate) return _requests.ToList(); }
    }

    public async Task<byte[]> SendAsync(HttpRequestMessage request, long maximumBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var headers = request.Headers.NonValidated.Concat(request.Content?.Headers.NonValidated ?? default)
            .ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var sent = new SentRequest(request.Method, request.RequestUri!, headers,
            request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct));
        lock (_gate) _requests.Add(sent);
        var data = await _handler(sent, ct);
        return data.Length <= maximumBytes ? data : throw new MediaNetworkException(MediaNetworkError.OversizedPayload);
    }

    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    public static Exception Fail(MediaNetworkError error, TimeSpan? retryAfter = null) =>
        new MediaNetworkException(error, retryAfter);
}
