namespace Montage.Core.Imaging;

/// <summary>
/// Namespace and size are part of the key. Each pool is a cancellable waiter; stopping one
/// monitor cannot cancel a download another monitor still needs.
/// </summary>
public sealed class ImageRequestCoalescer
{
    internal sealed class Request
    {
        public readonly CancellationTokenSource Cancel = new();
        public readonly TaskCompletionSource<IArtworkImage> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Dictionary<Guid, Guid> Waiters = []; // waiter to owner
    }

    internal readonly record struct Ticket(string Key, Guid Owner, Guid Waiter, Request Request);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Request> _requests = new(StringComparer.Ordinal);

    public static ImageRequestCoalescer Shared { get; } = new();

    public Task<IArtworkImage> ImageAsync(string key, Guid owner,
        Func<CancellationToken, Task<IArtworkImage>> fetch, CancellationToken ct) =>
        WaitAsync(Join(key, owner, fetch), ct);

    /// <summary>
    /// Registers the waiter at once. A pool joins while holding its own lock, so that a later
    /// <see cref="Cancel"/> for its owner cannot run first and miss the download.
    /// </summary>
    internal Ticket Join(string key, Guid owner, Func<CancellationToken, Task<IArtworkImage>> fetch)
    {
        var waiter = Guid.NewGuid();
        Request? request;
        bool created;
        lock (_lock)
        {
            created = !_requests.TryGetValue(key, out request);
            if (created) _requests[key] = request = new Request();
            request!.Waiters[waiter] = owner;
        }
        if (created) _ = RunAsync(request, fetch);
        return new Ticket(key, owner, waiter, request);
    }

    internal async Task<IArtworkImage> WaitAsync(Ticket ticket, CancellationToken ct)
    {
        var request = ticket.Request;
        using var registration = ct.Register(() => CancelWaiter(ticket.Key, ticket.Waiter));
        // Waits for the download even after cancellation, then reports the cancellation.
        await ((Task)request.Result.Task).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        bool stillRegistered;
        lock (_lock)
        {
            var current = _requests.GetValueOrDefault(ticket.Key) == request;
            stillRegistered = current && request.Waiters.TryGetValue(ticket.Waiter, out var owner) && owner == ticket.Owner;
            if (current)
            {
                request.Waiters.Remove(ticket.Waiter);
                if (request.Waiters.Count == 0) _requests.Remove(ticket.Key);
            }
        }
        // Read the outcome first so a failure is never left unobserved.
        _ = request.Result.Task.Exception;
        ct.ThrowIfCancellationRequested();
        if (!stillRegistered) throw new OperationCanceledException();
        return await request.Result.Task.ConfigureAwait(false);
    }

    internal int ActiveWaiterCount(string key)
    {
        lock (_lock) return _requests.TryGetValue(key, out var request) ? request.Waiters.Count : 0;
    }

    public void Cancel(Guid owner)
    {
        var abandoned = new List<Request>();
        lock (_lock)
        {
            foreach (var (key, request) in _requests.ToList())
            {
                foreach (var (waiter, held) in request.Waiters.ToList())
                    if (held == owner) request.Waiters.Remove(waiter);
                if (request.Waiters.Count > 0) continue;
                _requests.Remove(key);
                abandoned.Add(request);
            }
        }
        foreach (var request in abandoned) request.Cancel.Cancel();
    }

    private void CancelWaiter(string key, Guid waiter)
    {
        Request? abandoned = null;
        lock (_lock)
        {
            if (!_requests.TryGetValue(key, out var request) || !request.Waiters.Remove(waiter)) return;
            if (request.Waiters.Count == 0)
            {
                _requests.Remove(key);
                abandoned = request;
            }
        }
        abandoned?.Cancel.Cancel();
    }

    private static async Task RunAsync(Request request, Func<CancellationToken, Task<IArtworkImage>> fetch)
    {
        var token = request.Cancel.Token;
        try { request.Result.SetResult(await Task.Run(() => fetch(token)).ConfigureAwait(false)); }
        catch (OperationCanceledException) { request.Result.SetCanceled(); }
        catch (Exception error) { request.Result.SetException(error); }
    }
}
