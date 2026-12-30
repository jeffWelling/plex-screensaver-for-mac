using Montage.Core.Settings;
using Xunit;

namespace Montage.Core.Tests;

public class SignalTests
{
    private static TaskCompletionSource Source() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task ConfigurationSignalReachesOthersButNotItsSender()
    {
        using var directory = new TempDirectory();
        using var first = new ConfigurationChangeSignal(directory.Path, TimeSpan.FromMilliseconds(20));
        using var second = new ConfigurationChangeSignal(directory.Path, TimeSpan.FromMilliseconds(20));
        var firstCount = 0;
        var atFirst = Source();
        var atSecond = Source();
        first.Changed += () => { Interlocked.Increment(ref firstCount); atFirst.TrySetResult(); };
        second.Changed += () => atSecond.TrySetResult();

        first.Notify();
        await atSecond.Task.WaitAsync(TimeSpan.FromSeconds(10));
        second.Notify();
        await atFirst.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, Volatile.Read(ref firstCount));
        Assert.Matches("^[0-9a-f]{32} 1$", File.ReadAllText(directory.File("configuration.signal")));
        first.Dispose();
        first.Dispose();
    }

    [Fact]
    public async Task ForeignNoticeSurvivesAnOwnWriteWithinTheDebounce()
    {
        using var directory = new TempDirectory();
        using var listener = new ConfigurationChangeSignal(directory.Path, TimeSpan.FromMilliseconds(200));
        using var other = new ConfigurationChangeSignal(directory.Path, TimeSpan.FromMilliseconds(200));
        var heard = Source();
        listener.Changed += () => heard.TrySetResult();

        other.Notify();
        listener.Notify(); // replaces the file before the other sender's notice is delivered

        await heard.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
