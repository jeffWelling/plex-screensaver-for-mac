using System.Runtime.ExceptionServices;
using System.Windows.Threading;

namespace Montage.Windows.Tests;

/// <summary>Runs a test body and its continuations on a fresh STA thread with a dispatcher.</summary>
internal static class Sta
{
    public static void Run(Action body) => Run(() =>
    {
        body();
        return Task.CompletedTask;
    });

    public static void Run(Func<Task> body, TimeSpan? timeout = null)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.BeginInvoke(async () =>
            {
                try { await body(); }
                catch (Exception error) { failure = ExceptionDispatchInfo.Capture(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(timeout ?? TimeSpan.FromSeconds(30))) throw new TimeoutException("The test body did not finish.");
        failure?.Throw();
    }

    /// <summary>Lets everything already posted to the dispatcher run.</summary>
    public static async Task Drain() => await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
}
