using System.Collections.Concurrent;

namespace Montage.Core.Tests;

/// <summary>
/// The test counterpart of a UI thread. <c>SingleThreadContext.Run(async () => ...)</c> runs the
/// body and all its continuations on the calling thread.
/// </summary>
public sealed class SingleThreadContext : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
    private readonly int _thread = Environment.CurrentManagedThreadId;

    private SingleThreadContext() { }

    public override void Post(SendOrPostCallback d, object? state)
    {
        // Work posted after the run has ended is dropped, as at UI shutdown.
        try { _queue.Add((d, state)); }
        catch (InvalidOperationException) { }
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (Environment.CurrentManagedThreadId == _thread) { d(state); return; }
        using var done = new ManualResetEventSlim();
        Post(_ => { try { d(state); } finally { done.Set(); } }, null);
        done.Wait();
    }

    public override SynchronizationContext CreateCopy() => this;

    public static void Run(Func<Task> body, TimeSpan? timeout = null)
    {
        var previous = Current;
        var context = new SingleThreadContext();
        SetSynchronizationContext(context);
        try
        {
            using var deadline = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
            var task = body();
            task.ContinueWith(_ => context._queue.CompleteAdding(), TaskScheduler.Default);
            try
            {
                foreach (var (callback, state) in context._queue.GetConsumingEnumerable(deadline.Token)) callback(state);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException("The test body did not finish.");
            }
            task.GetAwaiter().GetResult();
        }
        finally { SetSynchronizationContext(previous); }
    }

    /// <summary>Yields to queued work until the condition holds; false after the timeout.</summary>
    public static async Task<bool> WaitUntil(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = Environment.TickCount64 + (long)(timeout ?? TimeSpan.FromSeconds(5)).TotalMilliseconds;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline) return false;
            await Task.Delay(5);
        }
        return true;
    }
}
