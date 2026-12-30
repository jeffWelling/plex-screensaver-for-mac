using Xunit;

namespace Montage.Core.Tests;

public class SingleThreadContextTests
{
    [Fact]
    public void ContinuationsStayOnOneThread() => SingleThreadContext.Run(async () =>
    {
        var thread = Environment.CurrentManagedThreadId;
        await Task.Run(() => { });
        await Task.Delay(1);
        Assert.Equal(thread, Environment.CurrentManagedThreadId);
        var flag = false;
        SynchronizationContext.Current!.Post(_ => flag = true, null);
        Assert.True(await SingleThreadContext.WaitUntil(() => flag));
    });

    [Fact]
    public void FailuresPropagate() => Assert.Throws<InvalidOperationException>(() =>
        SingleThreadContext.Run(async () => { await Task.Yield(); throw new InvalidOperationException(); }));
}
