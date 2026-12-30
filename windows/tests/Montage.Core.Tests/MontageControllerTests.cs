using System.Runtime.CompilerServices;
using Montage.Core.Imaging;
using Montage.Core.Models;
using Montage.Core.Networking;
using Montage.Core.Playback;
using Montage.Core.Providers;
using Montage.Core.Settings;
using Xunit;

namespace Montage.Core.Tests;

[Collection(PlaybackCollection.Name)]
public sealed class MontageControllerTests : IDisposable
{
    private static readonly PlaybackRuntimePolicy Serious = PlaybackRuntimePolicy.Resolve(false, ThermalState.Serious);
    private static readonly PlaybackRuntimePolicy Critical = PlaybackRuntimePolicy.Resolve(false, ThermalState.Critical);

    private readonly TempDirectory _directory = new();
    private readonly SettingsStore _settings;
    private readonly FakeSurface _surface = new();
    private readonly FakeTimeProvider _time = new();
    private readonly ReservationRegistry _registry = new();
    private readonly DisplayTracker _displays = new();
    private readonly ImageRequestCoalescer _coalescer = new();
    private readonly PipelineProvider _provider = new(Pipeline.Items(30));
    private readonly DiskCacheCoordinator _caches;
    private readonly Factory _factory;
    private ConnectionSnapshot _connection = Plex();
    private int _loads;
    private int _histories;

    public MontageControllerTests()
    {
        _settings = new SettingsStore(_directory.Path);
        _caches = new DiskCacheCoordinator(new FakeArtworkCodec(), _directory.Path);
        _factory = new Factory(_ => _provider);
        _settings.GridRows = 1;
        _settings.GridColumns = 2;
        _settings.ShowTitleReveal = false;
    }

    public void Dispose() => _directory.Dispose();

    private sealed class Factory(Func<ConnectionSnapshot, IMediaProvider> create) : IMediaProviderFactory
    {
        public int Created;

        public IMediaProvider Create(ConnectionSnapshot connection)
        {
            Interlocked.Increment(ref Created);
            return create(connection);
        }
    }

    private static ConnectionSnapshot Plex(string url = "http://10.0.0.2:32400", string token = "token") =>
        new(ProviderType.Plex, url, token, "", "account", "server");

    private MontageControllerDependencies Dependencies(FakeSurface? surface = null) => new()
    {
        Surface = surface ?? _surface,
        Settings = _settings,
        LoadConnection = _ =>
        {
            _loads++;
            return Task.FromResult(_connection);
        },
        Providers = _factory,
        DiskCaches = _caches,
        CreateHistory = cacheNamespace =>
        {
            _histories++;
            return new RecentTitleHistory(cacheNamespace, _directory.Path);
        },
        Version = "9.8.7",
        Reservations = _registry,
        Coalescer = _coalescer,
        Displays = _displays,
        Time = _time,
    };

    private MontageController Controller(FakeSurface? surface = null) => new(Dependencies(surface));

    private async Task Until(Func<bool> condition, Func<string?>? message = null)
    {
        if (!await SingleThreadContext.WaitUntil(condition))
            Assert.Fail($"{message?.Invoke()} status={_surface.Status} occupied={_surface.Occupied}/{_surface.Cells.Count} builds={_surface.GridBuilds}");
    }

    /// <summary>Also moves the clock, for the waits a progressive fill makes between candidates.</summary>
    private Task Filling(Func<bool> condition, Func<string?>? message = null) => Until(() =>
    {
        if (condition()) return true;
        _time.Advance(0.02);
        return false;
    }, message);

    /// <summary>
    /// Ticks the clock until the condition holds. A tick that finds a pool empty replaces nothing, so
    /// ticks wait for the background refill, though not for ever: only a take restarts a refill that
    /// lost the race with another.
    /// </summary>
    private Task Ticking(Func<bool> condition, Action tick, params MontageController[] controllers)
    {
        var polls = 0;
        return Until(() =>
        {
            if (condition()) return true;
            if (++polls % 20 == 0 || controllers.All(c => c.Pool!.Stats().PoolDepth > 0)) tick();
            return false;
        });
    }

    private Task Playing(FakeSurface? surface = null)
    {
        var target = surface ?? _surface;
        return Filling(() => target.Cells.Count > 0 && target.Occupied == target.Cells.Count && target.Status is null,
            () => "playback did not start: " + target.Status);
    }

    private async Task Save(int count, DiskCache cache)
    {
        foreach (var item in Pipeline.Items(count))
            await cache.Store(item.ArtPaths[ImageSourceType.Fanart], item with { LibraryId = "lib" }, 320);
    }

    private void FailCatalogue(MediaNetworkError error = MediaNetworkError.Unavailable) =>
        _provider.FailedLibraries["lib"] = new MediaNetworkException(error);

    [Fact]
    public void StartShowsArtworkAndRevealsTheCover() => SingleThreadContext.Run(async () =>
    {
        using var controller = Controller();
        controller.Start();
        Assert.Equal("Starting Montage\u2026", _surface.Status);
        Assert.True(_surface.Cover);
        await Playing();
        Assert.Equal(TimeSpan.FromSeconds(0.6), _surface.Revealed);
        Assert.False(_surface.Cover);
        Assert.Equal(1, _displays.ActiveCount);
        Assert.Equal(1, _histories);
        controller.Stop();
        Assert.True(_surface.Empty);
        Assert.Equal(0, _registry.Count);
    });

    [Fact]
    public void ReducedMotionShortensTheReveal() => SingleThreadContext.Run(async () =>
    {
        _surface.ReduceMotion = true;
        using var controller = Controller();
        controller.Start();
        await Playing();
        Assert.Equal(TimeSpan.FromSeconds(0.2), _surface.Revealed);
    });

    [Fact]
    public void RepeatedStartsAndStopsDoNotAccumulateGridOrStatusLayers() => SingleThreadContext.Run(() =>
    {
        using var controller = Controller();
        for (var i = 0; i < 12; i++)
        {
            controller.Start();
            var builds = _surface.GridBuilds;
            controller.Start();
            Assert.Equal(builds, _surface.GridBuilds);
            Assert.Equal(1, _displays.ActiveCount);
            controller.Stop();
            Assert.True(_surface.Empty);
            Assert.Equal(0, _displays.ActiveCount);
            controller.Stop();
            Assert.Equal(0, _displays.ActiveCount);
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void CancelledSetupDoesNotRepopulateStoppedView() => SingleThreadContext.Run(async () =>
    {
        var load = new TaskCompletionSource<ConnectionSnapshot>();
        using var controller = new MontageController(Dependencies() with { LoadConnection = _ => load.Task });
        controller.Start();
        controller.Stop();
        load.SetResult(_connection);
        await Task.Delay(50);
        Assert.True(_surface.Empty);
        Assert.Equal(0, _factory.Created);
    });

    [Fact]
    public void StoppedViewCanBeReleasedWithCancelledTasksOutstanding() => SingleThreadContext.Run(async () =>
    {
        var reference = StartAndAbandon();
        await Until(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return !reference.IsAlive;
        });
    });

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference StartAndAbandon()
    {
        var controller = new MontageController(Dependencies() with
        {
            LoadConnection = ct => Task.Delay(Timeout.InfiniteTimeSpan, ct).ContinueWith(_ => _connection, ct),
        });
        controller.Start();
        controller.Dispose();
        controller.Start(); // disposed: does nothing
        Assert.True(_surface.Empty);
        return new WeakReference(controller);
    }

    [Fact]
    public void SleepingDisplayOnlyResumesIfHostStillWantsAnimation() => SingleThreadContext.Run(() =>
    {
        using var controller = Controller();
        controller.Start();
        Assert.Equal(1, _displays.ActiveCount);
        controller.DisplaysDidSleep();
        Assert.Equal(0, _displays.ActiveCount);
        Assert.True(_surface.Empty);
        controller.DisplaysDidWake();
        Assert.Equal(1, _displays.ActiveCount);
        controller.DisplaysDidSleep();
        controller.Stop();
        controller.DisplaysDidWake();
        Assert.Equal(0, _displays.ActiveCount);
        Assert.True(_surface.Empty);
        controller.DisplaysDidSleep();
        controller.Start();
        Assert.Equal(0, _displays.ActiveCount);
        controller.DisplaysDidWake();
        Assert.Equal(1, _displays.ActiveCount);
        return Task.CompletedTask;
    });

    [Fact]
    public void DraftPreviewUsesStagedLayoutWithoutSavingPreferences() => SingleThreadContext.Run(async () =>
    {
        var original = _settings.SettingsSnapshot();
        SaverSettings Draft(int rows, int columns) =>
            new(rows, columns, false, 5, ImageSourceType.Fanart, false, 2, LibrarySelection.All);
        foreach (var (draft, cells) in new[] { (Draft(2, 3), 6), (Draft(1, 1), 1) })
        {
            using var controller = new MontageController(Dependencies() with
            {
                IsPreview = true,
                Preview = (draft, _connection),
                Sample = new SampleArtworkMode(new PipelineProvider(), "sample"),
            });
            controller.Start();
            Assert.Equal(cells, _surface.Cells.Count);
            await Playing();
            Assert.Equal(0, _displays.ActiveCount);
        }
        Assert.Equal(0, _loads);
        Assert.Equal(0, _histories);
        Assert.Equal(original, _settings.SettingsSnapshot());
        Assert.Equal(0, _registry.Count);
    });

    [Fact]
    public void PreviewReservationsDoNotBlockProductionArtwork() => SingleThreadContext.Run(async () =>
    {
        var previewSurface = new FakeSurface();
        var one = new PipelineProvider(Pipeline.Items(1));
        _factory.Created = 0;
        var factory = new Factory(_ => one);
        using var live = new MontageController(Dependencies() with { Providers = factory });
        using var preview = new MontageController(Dependencies(previewSurface) with { Providers = factory, IsPreview = true });
        live.Start();
        preview.Start();
        await Filling(() => _surface.Occupied == 1 && previewSurface.Occupied == 1);
        Assert.Equal(2, _registry.Count);
    });

    [Fact]
    public void SampleModeNeedsNoConnectionAndRecordsNoHistory() => SingleThreadContext.Run(async () =>
    {
        using var controller = new MontageController(Dependencies() with
        {
            Sample = new SampleArtworkMode(new PipelineProvider(Pipeline.Items(8)), "Montage.Development.sample-v1"),
        });
        controller.Start();
        await Playing();
        Assert.Equal(0, _loads);
        Assert.Equal(0, _factory.Created);
        Assert.Equal(0, _histories);
    });

    public static TheoryData<ProviderType, string, string, string> IncompleteConnections => new()
    {
        { ProviderType.Plex, "", "token", "Open Montage Options to connect your media server." },
        { ProviderType.Plex, "http://10.0.0.2", "", "Open Montage Options to connect your media server." },
        { ProviderType.Jellyfin, "http://10.0.0.2", "token", "Open Montage Options to reconnect Jellyfin." },
        { ProviderType.Local, "", "", "Choose an artwork folder in Montage Options." },
    };

    [Theory]
    [MemberData(nameof(IncompleteConnections))]
    public void IncompleteConnectionExplainsWhatToDo(ProviderType type, string url, string token, string status) =>
        SingleThreadContext.Run(async () =>
        {
            _connection = new ConnectionSnapshot(type, url, token, "", "account");
            using var controller = Controller();
            controller.Start();
            await Until(() => _surface.Status == status);
            Assert.Equal(0, _factory.Created);
        });

    [Fact]
    public void EmptyLibrarySelectionIsNotEveryLibrary() => SingleThreadContext.Run(async () =>
    {
        _settings.SaveLibrarySelection(LibrarySelection.Selected([]), _settings.ConnectionProfile);
        using var controller = Controller();
        controller.Start();
        await Until(() => _surface.Status == "No libraries selected. Choose a library in Montage Options.");
        Assert.Equal(0, _provider.CatalogRequests);
    });

    [Fact]
    public void SetupFailureShowsTheReason() => SingleThreadContext.Run(async () =>
    {
        using var controller = new MontageController(Dependencies() with
        {
            LoadConnection = _ => Task.FromException<ConnectionSnapshot>(
                new CredentialStorageException(CredentialOperation.Read, 5)),
        });
        controller.Start();
        await Until(() => _surface.Status?.EndsWith("\nOpen Montage Options to check your connection.",
            StringComparison.Ordinal) == true);
        Assert.StartsWith("Windows could not read credentials", _surface.Status);
    });

    private MontageController LocalController(SettingsStore? settings = null)
    {
        _connection = new ConnectionSnapshot(ProviderType.Local, "", "", "", "folder",
            localFolder: new LocalFolderReference(_directory.File("missing")));
        var factory = new MediaProviderFactory(new ScriptedTransport(_ => []), new FakeArtworkCodec(),
            new ContainedFileReader(), "device", "1");
        return new MontageController(Dependencies() with { Providers = factory });
    }

    [Fact]
    public void UnavailableFolderContinuesWithSavedArtwork() => SingleThreadContext.Run(async () =>
    {
        using var controller = LocalController();
        await Save(4, _caches.CacheFor(_connection.Profile.Namespace));
        controller.Start();
        await Filling(() => _surface.Occupied == 2);
        await Until(() => _surface.Status == "Offline \u00b7 showing saved artwork");
        Assert.True(_surface.StatusCompact);
    });

    [Fact]
    public void UnavailableFolderWithNothingSavedAsksToChooseItAgain() => SingleThreadContext.Run(async () =>
    {
        using var controller = LocalController();
        controller.Start();
        await Until(() => _surface.Status == "The artwork folder is unavailable. Choose it again in Montage Options."
            + "\nOpen Montage Options to check your connection.");
    });

    [Fact]
    public void CachedArtworkPlaysWhileTheServerIsUnreachableAndTheNoticeExpires() => SingleThreadContext.Run(async () =>
    {
        await Save(4, _caches.CacheFor(_connection.Profile.Namespace));
        FailCatalogue();
        using var controller = Controller();
        controller.Start();
        await Until(() => _surface.Status == "Offline \u00b7 showing saved artwork");
        Assert.True(_surface.StatusCompact);
        _time.Advance(3.9);
        Assert.NotNull(_surface.Status);
        _time.Advance(0.1);
        await Until(() => _surface.Status is null);
        await Filling(() => _surface.Occupied == 2);
    });

    [Fact]
    public void RetryBacksOffFromThirtySecondsToFiveMinutes() => SingleThreadContext.Run(async () =>
    {
        FailCatalogue();
        using var controller = Controller();
        controller.Start();
        await Until(() => _surface.Status == "Artwork is unavailable. Montage will retry automatically.");
        Assert.False(_surface.StatusCompact);
        var requests = 1;
        int[] delays = [30, 60, 120, 240, 300, 300];
        foreach (var (delay, next) in delays.Zip([.. delays[1..], 300]))
        {
            Assert.Equal(requests, _provider.CatalogRequests);
            _time.Advance(delay - 1);
            await Task.Delay(30);
            Assert.Equal(requests, _provider.CatalogRequests);
            _time.Advance(1);
            requests++;
            await Until(() => _provider.CatalogRequests == requests);
            await Until(() => _time.HasTimerDueIn(TimeSpan.FromSeconds(next)));
        }
        _provider.FailedLibraries.Clear();
        _time.Advance(300);
        await Playing();
    });

    private static string Line(string name, long[] values) => string.Join(' ', [name, .. values.Select(v => $"{v}")]);

    private static void AssertNothingPrivate(IEnumerable<string> lines, params string[] secrets)
    {
        foreach (var line in lines)
            foreach (var secret in secrets)
                Assert.DoesNotContain(secret, line, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FailingLoadLogsOneRetryWithItsDelayAndItemCount() => SingleThreadContext.Run(async () =>
    {
        _connection = Plex("http://media.example:32400", "s3cret");
        await Save(4, _caches.CacheFor(_connection.Profile.Namespace));
        FailCatalogue();
        var log = new List<string>();
        using var controller = new MontageController(Dependencies() with
        {
            Log = (name, values) => log.Add(Line(name, values)),
        });
        controller.Start();
        await Until(() => log.Count > 0);
        Assert.Equal(["connection.retry 30 4"], log);
        AssertNothingPrivate(log, "s3cret", "media.example", "http");
    });

    [Fact]
    public void FailedRunLogsTheErrorTypeWithoutItsMessage() => SingleThreadContext.Run(async () =>
    {
        _connection = Plex("http://media.example:32400", "s3cret");
        var log = new List<string>();
        var factory = new Factory(c => throw new InvalidOperationException($"{c.ServerUrl}?token={c.Token}"));
        using var controller = new MontageController(Dependencies() with
        {
            Providers = factory,
            Log = (name, values) => log.Add(Line(name, values)),
        });
        controller.Start();
        await Until(() => log.Count > 0);
        Assert.StartsWith("run.failed.InvalidOperationException ", Assert.Single(log));
        AssertNothingPrivate(log, "s3cret", "media.example", "http");
    });

    [Fact]
    public void UnwritableCacheIsLoggedOncePerRun() => SingleThreadContext.Run(async () =>
    {
        File.WriteAllText(_directory.File("artwork-v2"), "a file where the folder should be");
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var controller = new MontageController(Dependencies() with
        {
            Log = (name, values) => log.Enqueue(Line(name, values)),
        });
        controller.Start();
        await Playing();
        Assert.True(_provider.Requests.Count > 1);
        Assert.Equal(["cache.write_failed"], log);
    });

    [Fact]
    public void ExpiredSignInShowsANoticeAndStopsRetrying() => SingleThreadContext.Run(async () =>
    {
        FailCatalogue(MediaNetworkError.AuthenticationRequired);
        using var controller = Controller();
        controller.Start();
        await Until(() => _surface.Status == "Sign-in has expired. Reconnect in Montage Options.");
        Assert.False(_surface.StatusCompact);
        _time.Advance(900);
        await Task.Delay(50);
        Assert.Equal(1, _provider.CatalogRequests);
    });

    [Fact]
    public void ExpiredSignInKeepsSavedArtworkPlaying() => SingleThreadContext.Run(async () =>
    {
        await Save(4, _caches.CacheFor(_connection.Profile.Namespace));
        FailCatalogue(MediaNetworkError.AuthenticationRequired);
        using var controller = Controller();
        controller.Start();
        await Until(() => _surface.Status == "Sign-in has expired. Reconnect in Montage Options. Saved artwork will continue.");
        Assert.True(_surface.StatusCompact);
        await Filling(() => _surface.Occupied == 2);
    });

    [Fact]
    public void PolicyChangeDuringStartupCacheReadRestoresOfflinePlayback() => SingleThreadContext.Run(async () =>
    {
        await Save(5, _caches.CacheFor(_connection.Profile.Namespace));
        using var release = new ManualResetEventSlim();
        var reading = 0;
        using var controller = new MontageController(Dependencies() with
        {
            CreateHistory = cacheNamespace => new RecentTitleHistory(cacheNamespace, _directory.Path, () =>
            {
                if (Interlocked.Exchange(ref reading, 1) == 0) release.Wait(TimeSpan.FromSeconds(5));
                return DateTimeOffset.UtcNow;
            }),
        });
        controller.Start();
        await Until(() => Volatile.Read(ref reading) == 1);
        controller.ApplyRuntimePolicy(Serious);
        release.Set();
        await Filling(() => _surface.Occupied == 2);
        Assert.Empty(_provider.Requests);
        Assert.Equal(0, _provider.CatalogRequests);
        Assert.Null(_surface.Status);
    });

    [Fact]
    public void CriticalPolicyPausesPlaybackAndNormalResumesIt() => SingleThreadContext.Run(async () =>
    {
        using var controller = Controller();
        controller.Start();
        await Playing();
        await Task.Delay(50);
        controller.ApplyRuntimePolicy(Critical);
        var displays = _surface.Cells.Sum(c => c.Displays);
        var catalogues = _provider.CatalogRequests;
        _time.Advance(1800);
        await Task.Delay(50);
        Assert.Equal(displays, _surface.Cells.Sum(c => c.Displays));
        Assert.Equal(catalogues, _provider.CatalogRequests);
        Assert.Equal(2, _surface.Occupied);
        controller.ApplyRuntimePolicy(PlaybackRuntimePolicy.Normal);
        await Until(() => _provider.CatalogRequests == catalogues + 1);
        await Until(() => controller.Grid!.ScheduledRotationInterval == TimeSpan.FromSeconds(5));
        await Ticking(() => _surface.Cells.Sum(c => c.Displays) > displays, () => _time.Advance(5), controller);
    });

    [Fact]
    public void StartingWhilePausedBeginsWhenThePolicyAllows() => SingleThreadContext.Run(async () =>
    {
        using var controller = Controller();
        controller.ApplyRuntimePolicy(Critical);
        controller.Start();
        await Task.Delay(30);
        Assert.Equal("Starting Montage\u2026", _surface.Status);
        Assert.Equal(0, _loads);
        controller.ApplyRuntimePolicy(PlaybackRuntimePolicy.Normal);
        await Playing();
    });

    [Fact]
    public void SmallLibraryShrinksTheGrid() => SingleThreadContext.Run(async () =>
    {
        _settings.GridRows = 3;
        _settings.GridColumns = 4;
        var few = new PipelineProvider(Pipeline.Items(5));
        using var controller = new MontageController(Dependencies() with { Providers = new Factory(_ => few) });
        controller.Start();
        Assert.Equal((3, 4), _surface.Grid);
        await Filling(() => _surface.Cells.Count == 4 && _surface.Occupied == 4);
    });

    [Fact]
    public void LargeResizeRestartsAfterTheDebounce() => SingleThreadContext.Run(async () =>
    {
        using var controller = Controller();
        controller.SurfaceResized(); // before Start
        controller.Start();
        await Playing();
        Assert.Equal(1, _surface.GridBuilds);
        _surface.Width *= 1.1;
        controller.SurfaceResized();
        _time.Advance(1);
        await Task.Delay(30);
        Assert.Equal(1, _surface.GridBuilds);
        _surface.Scale = 1.5;
        controller.SurfaceResized();
        _time.Advance(0.2);
        controller.SurfaceResized(); // restarts the wait
        _time.Advance(0.399);
        await Task.Delay(30);
        Assert.Equal(1, _surface.GridBuilds);
        _time.Advance(0.001);
        await Until(() => _surface.GridBuilds == 2);
        await Playing();
    });

    [Fact]
    public void ZeroSizeSurfaceRecoversWhenItGetsItsSize() => SingleThreadContext.Run(async () =>
    {
        _surface.Width = _surface.Height = 0;
        using var controller = Controller();
        controller.Start();
        await Playing();
        _surface.Width = 640;
        _surface.Height = 360;
        controller.SurfaceResized();
        _time.Advance(0.4);
        await Until(() => _surface.GridBuilds == 2);
        await Playing();
    });

    [Fact]
    public void UnconnectedDisplaysDoNotRestartEachOther() => SingleThreadContext.Run(async () =>
    {
        _connection = Plex(token: "");
        var other = new FakeSurface();
        using var first = Controller();
        using var second = Controller(other);
        first.Start();
        second.Start();
        for (var i = 0; i < 5; i++)
        {
            _time.Advance(0.5);
            await Task.Delay(10);
        }
        Assert.Equal(1, _surface.GridBuilds);
        Assert.Equal(1, other.GridBuilds);
    });

    [Fact]
    public void AnotherProcessSavingSettingsReloadsAndRestarts() => SingleThreadContext.Run(async () =>
    {
        using var signal = new ConfigurationChangeSignal(_directory.Path, TimeSpan.FromMilliseconds(20));
        using var sender = new ConfigurationChangeSignal(_directory.Path);
        var previewSurface = new FakeSurface();
        var draft = _settings.SettingsSnapshot();
        using var controller = new MontageController(Dependencies() with { ConfigurationChanged = signal });
        using var preview = new MontageController(Dependencies(previewSurface) with
        {
            ConfigurationChanged = signal, IsPreview = true, Preview = (draft, _connection),
        });
        controller.Start();
        preview.Start();
        await Playing();
        new SettingsStore(_directory.Path).GridColumns = 3;
        sender.Notify();
        await Until(() => _surface.Grid == (1, 3));
        Assert.Equal(1, previewSurface.GridBuilds);
    });

    [Fact]
    public void VersionOverlayIsShownBriefly() => SingleThreadContext.Run(async () =>
    {
        _settings.ShowVersionOverlay = true;
        using var controller = Controller();
        controller.Start();
        Assert.Equal("Montage 9.8.7", _surface.Hud);
        _time.Advance(5);
        await Until(() => _surface.Hud is null);
    });

    [Fact]
    public void DebugOverlayShowsVersionAndPoolCounts() => SingleThreadContext.Run(async () =>
    {
        _settings.ShowDebugHud = true;
        using var controller = Controller();
        controller.Start();
        await Playing();
        _time.Advance(5);
        await Until(() => _surface.Hud?.Contains("visible 2", StringComparison.Ordinal) == true, () => _surface.Hud);
        Assert.StartsWith("Montage 9.8.7 \u00b7 display 1 \u00b7 registry 2\nPool ", _surface.Hud);
        controller.Stop();
        Assert.Null(_surface.Hud);
    });

    [Fact]
    public void ThreeDisplaysNeverShowATitleTwiceAndLeaveNoLeases() => SingleThreadContext.Run(async () =>
    {
        _settings.RotationInterval = 5;
        _settings.ShowTitleReveal = true;
        _settings.TitleDisplayDuration = 1;
        FakeSurface[] surfaces = [new(), new(), new()];
        var controllers = surfaces.Select(s => Controller(s)).ToList();
        foreach (var controller in controllers) controller.Start();
        foreach (var surface in surfaces) await Playing(surface);

        void AssertUnique()
        {
            var shown = controllers.SelectMany(c => c.Grid!.Visible).Select(i => i.TitleKey).ToList();
            Assert.Equal(6, shown.Count);
            Assert.Equal(6, shown.Distinct().Count());
        }
        int[] Displays() => surfaces.Select(s => s.Cells.Sum(c => c.Displays)).ToArray();
        var before = Displays().Sum();
        for (var rotation = 0; rotation < 8; rotation++)
        {
            var start = Displays();
            await Ticking(() => Displays().Zip(start).All(d => d.First > d.Second), () =>
            {
                _time.Advance(5); // rotation tick: a title is revealed
                AssertUnique();
                _time.Advance(1); // the reveal ends and the artwork is swapped
                AssertUnique();
                foreach (var cell in surfaces.SelectMany(s => s.Cells)) cell.Complete();
                AssertUnique();
            }, [.. controllers]);
        }
        Assert.True(surfaces.Sum(s => s.Cells.Sum(c => c.Displays)) >= before + 12, "rotation must make progress");
        foreach (var controller in controllers) controller.Dispose();
        await Task.Delay(20);
        Assert.Equal(0, _registry.Count);
        Assert.Equal(0, _displays.ActiveCount);
    });
}
