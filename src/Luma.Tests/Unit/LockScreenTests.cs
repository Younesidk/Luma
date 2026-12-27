using Luma.App.Services;
using Luma.App.ViewModels;
using Luma.Core.Enums;
using Luma.Core.Interfaces;
using Luma.Core.Models;
using Luma.Infrastructure.Services;
using Luma.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Luma.Tests.Unit;

/// <summary>
/// The real apply service on fakes. Nothing here may ever reach the Windows lock screen: only <see cref="FakeLockScreen"/>
/// is given files that exist.
/// </summary>
internal sealed class LockScreenFixture : IDisposable
{
    public LockScreenFixture(bool withLockScreen = true, bool withTranscoder = true)
    {
        Directory.CreateDirectory(Root);
        Service = new WallpaperApplyService(Desktop, Downloads, Library, History, new LumaPaths(Path.Combine(Root, "data")),
            NullLogger<WallpaperApplyService>.Instance, withTranscoder ? Transcoder : null, Video, withLockScreen ? LockScreen : null);
        Actions = new WallpaperActions(null!, Downloads, Library, Service, new FakeSettings(), null!, Toasts, null!, null!,
            NullLogger<WallpaperActions>.Instance);
    }

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "luma-tests-" + Guid.NewGuid().ToString("N"));
    public RecordingApplier Desktop { get; } = new();
    public FakeLockScreen LockScreen { get; } = new();
    public FakeDownloads Downloads { get; } = new();
    public FakeLibrary Library { get; } = new();
    public FakeHistory History { get; } = new();
    public FakeVideo Video { get; } = new();
    public FakeTranscoder Transcoder { get; } = new();
    public FakeToasts Toasts { get; } = new();
    public WallpaperApplyService Service { get; }
    public WallpaperActions Actions { get; }

    public string File(string name)
    {
        var path = Path.Combine(Root, name);
        System.IO.File.WriteAllBytes(path, Samples.Png());
        return path;
    }

    public static DownloadedWallpaper Stored(Wallpaper wallpaper, string path) => new() { Wallpaper = wallpaper, FilePath = path };

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { /* temp files, best effort */ }
    }

    public sealed class FakeLockScreen : ILockScreenApplier
    {
        public bool IsSupported { get; set; } = true;
        public Func<Task<ApplyResult>> Respond { get; set; } = () => Task.FromResult(ApplyResult.Ok());
        public List<string> Applied { get; } = [];

        public Task<ApplyResult> ApplyAsync(string filePath, CancellationToken cancellationToken = default)
        {
            Assert.True(System.IO.File.Exists(filePath), "The lock screen was given a file that isn't there.");
            Applied.Add(filePath);
            return Respond();
        }
    }

    /// <summary>Hands out jobs that the test finishes itself.</summary>
    public sealed class FakeDownloads : IDownloadService
    {
        public event EventHandler<DownloadJob>? JobAdded { add { } remove { } }

        public List<DownloadJob> Enqueued { get; } = [];
        public IReadOnlyList<DownloadJob> Jobs => Enqueued;
        public void ClearFinished() => throw new NotSupportedException();

        public DownloadJob Enqueue(Wallpaper wallpaper)
        {
            var job = new DownloadJob(wallpaper);
            Enqueued.Add(job);
            return job;
        }
    }

    public sealed class FakeLibrary : IDownloadLibrary
    {
        public event EventHandler<LibraryChangedEventArgs>? Changed { add { } remove { } }

        public Dictionary<string, string> Paths { get; } = [];
        public string? GetLocalPath(string wallpaperKey) => Paths.GetValueOrDefault(wallpaperKey);
        public bool IsDownloaded(string wallpaperKey) => Paths.ContainsKey(wallpaperKey);
        public Task LoadAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DownloadedWallpaper>> QueryAsync(LibraryQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadedWallpaper?> FindByKeyAsync(string wallpaperKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadedWallpaper?> FindBySha256Async(string sha256, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadedWallpaper> AddAsync(Wallpaper wallpaper, string filePath, string? sha256, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadedWallpaper> ImportFileAsync(string filePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveAsync(long downloadId, bool deleteFile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DownloadedWallpaper>> GetRotationCandidatesAsync(RotationSource source, long? collectionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    public sealed class FakeHistory : IHistoryService
    {
        public event EventHandler? Changed { add { } remove { } }

        public List<(string Key, string? Path, WallpaperFitMode Fit)> Recorded { get; } = [];

        public Task RecordAsync(Wallpaper wallpaper, string? filePath, WallpaperFitMode fitMode, CancellationToken cancellationToken = default)
        {
            Recorded.Add((wallpaper.Key, filePath, fitMode));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<HistoryEntry>> GetAsync(int take, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ClearAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>A live wallpaper that is playing.</summary>
    public sealed class FakeVideo : IVideoWallpaperService
    {
        public event EventHandler<VideoWallpaperStatus>? StatusChanged { add { } remove { } }

        public int Deactivations { get; private set; }
        public VideoHostCapabilities Capabilities { get; } = new(true, null);
        public VideoWallpaperStatus Status { get; private set; } = new() { State = VideoPlaybackState.Playing };
        public bool IsActive => Status.IsActive;

        public Task DeactivateAsync()
        {
            Deactivations++;
            Status = VideoWallpaperStatus.Inactive;
            return Task.CompletedTask;
        }

        public IReadOnlyList<DisplayInfo> GetDisplays() => throw new NotSupportedException();
        public Task RestoreAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ApplyResult> ApplyAsync(long videoId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetUserPausedAsync(bool paused) => throw new NotSupportedException();
        public Task RemoveVideoAsync(long videoId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Writes a marker file, or deletes the output on failure as the real one does.</summary>
    public sealed class FakeTranscoder : IImageTranscoder
    {
        public bool Succeeds { get; set; } = true;
        public List<(string Source, string Destination)> Calls { get; } = [];

        public Task<bool> ConvertToPngAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
        {
            Calls.Add((sourcePath, destinationPath));
            if (Succeeds) System.IO.File.WriteAllText(destinationPath, "converted");
            else System.IO.File.Delete(destinationPath);
            return Task.FromResult(Succeeds);
        }
    }

    public sealed class FakeToasts : IToastService
    {
        public List<(string Message, ToastKind Kind)> Shown { get; } = [];
        public void Show(string message, ToastKind kind = ToastKind.Info, string? actionText = null, Action? action = null) => Shown.Add((message, kind));
    }
}

public sealed class LockScreenServiceTests : IDisposable
{
    private static readonly Wallpaper Remote = Samples.Wallpaper("a");

    private readonly LockScreenFixture _f = new();

    public void Dispose() => _f.Dispose();

    private sealed class ProgressLog : List<double>, IProgress<double>
    {
        public void Report(double value) => Add(value);
    }

    private static void AssertFriendly(ApplyResult result)
    {
        Assert.False(result.Success);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
        Assert.DoesNotContain("Exception", result.Message);
    }

    [Fact]
    public async Task The_wallpapers_own_file_is_used_without_a_download()
    {
        var own = _f.File("own.jpg");
        _f.Library.Paths[Remote.Key] = _f.File("library.jpg");

        Assert.True((await _f.Service.SetLockScreenAsync(Remote with { LocalFilePath = own })).Success);

        Assert.Equal([own], _f.LockScreen.Applied);
        Assert.Empty(_f.Downloads.Enqueued);
        Assert.Empty(_f.Transcoder.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the wallpaper's own file is gone
    public async Task The_library_copy_is_used_without_a_download(bool ownFileMissing)
    {
        var copy = _f.Library.Paths[Remote.Key] = _f.File("library.png");
        var wallpaper = ownFileMissing ? Remote with { LocalFilePath = Path.Combine(_f.Root, "gone.jpg") } : Remote;

        Assert.True((await _f.Service.SetLockScreenAsync(wallpaper)).Success);

        Assert.Equal([copy], _f.LockScreen.Applied);
        Assert.Empty(_f.Downloads.Enqueued);
    }

    [Fact]
    public async Task A_missing_wallpaper_is_downloaded_first_and_reports_its_progress()
    {
        var progress = new ProgressLog();
        var set = _f.Service.SetLockScreenAsync(Remote, progress);

        var job = Assert.Single(_f.Downloads.Enqueued);
        Assert.Same(Remote, job.Wallpaper);
        job.ReportProgress(25, 100);
        job.ReportProgress(75, 100);
        Assert.Equal([0.25, 0.75], progress);
        Assert.False(set.IsCompleted);
        Assert.Empty(_f.LockScreen.Applied);

        var path = _f.File("downloaded.jpg");
        job.MarkCompleted(LockScreenFixture.Stored(Remote, path));
        Assert.True((await set).Success);
        Assert.Equal([path], _f.LockScreen.Applied);

        var reports = progress.Count;
        job.ReportProgress(100, 100);
        Assert.Equal(reports, progress.Count); // nobody listens to a finished job any more
    }

    [Fact]
    public async Task A_failed_download_says_why_and_leaves_the_lock_screen_alone()
    {
        var set = _f.Service.SetLockScreenAsync(Remote);
        Assert.Single(_f.Downloads.Enqueued).MarkFailed("The server is offline.");

        var result = await set;
        Assert.False(result.Success);
        Assert.Equal("The server is offline.", result.Message);
        Assert.Empty(_f.LockScreen.Applied);
    }

    [Fact]
    public async Task A_download_cancelled_from_the_downloads_page_is_a_friendly_failure()
    {
        var set = _f.Service.SetLockScreenAsync(Remote);
        Assert.Single(_f.Downloads.Enqueued).MarkCancelled();

        var result = await set;
        AssertFriendly(result);
        Assert.Contains("cancelled", result.Message);
        Assert.Empty(_f.LockScreen.Applied);
    }

    [Fact]
    public async Task Cancelling_the_call_leaves_the_lock_screen_alone()
    {
        using var cts = new CancellationTokenSource();
        var set = _f.Service.SetLockScreenAsync(Remote, cancellationToken: cts.Token);
        Assert.Single(_f.Downloads.Enqueued);

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => set);
        Assert.Empty(_f.LockScreen.Applied);
    }

    [Theory]
    [InlineData("photo.webp")]
    [InlineData("photo.gif")]
    public async Task Formats_windows_cannot_use_are_converted_first(string name)
    {
        var source = _f.File(name);
        Assert.True((await _f.Service.SetLockScreenFileAsync(source)).Success);

        var (from, to) = Assert.Single(_f.Transcoder.Calls);
        Assert.Equal(source, from);
        Assert.Equal(".png", Path.GetExtension(to));
        Assert.Equal([to], _f.LockScreen.Applied);
    }

    [Fact]
    public async Task A_downloaded_webp_is_converted_too()
    {
        var set = _f.Service.SetLockScreenAsync(Remote);
        Assert.Single(_f.Downloads.Enqueued).MarkCompleted(LockScreenFixture.Stored(Remote, _f.File("downloaded.webp")));
        Assert.True((await set).Success);
        Assert.Equal([Assert.Single(_f.Transcoder.Calls).Destination], _f.LockScreen.Applied);
    }

    [Fact]
    public async Task A_failed_conversion_never_reaches_the_lock_screen_or_the_file_the_desktop_uses()
    {
        var source = _f.File("photo.webp");
        Assert.True((await _f.Service.ApplyFileAsync(source, null, WallpaperFitMode.Fill)).Success);
        var onDesktop = Assert.Single(_f.Desktop.Applied).Path;

        _f.Transcoder.Succeeds = false;
        var result = await _f.Service.SetLockScreenFileAsync(source);

        AssertFriendly(result);
        Assert.Contains("lock screen", result.Message);
        Assert.Empty(_f.LockScreen.Applied);
        Assert.NotEqual(onDesktop, _f.Transcoder.Calls[1].Destination, StringComparer.OrdinalIgnoreCase);
        Assert.True(File.Exists(onDesktop));
    }

    [Fact]
    public async Task Without_a_converter_a_webp_is_refused()
    {
        using var f = new LockScreenFixture(withTranscoder: false);
        var result = await f.Service.SetLockScreenFileAsync(f.File("photo.webp"));
        AssertFriendly(result);
        Assert.Equal(ApplyFailureReason.InvalidPath, result.Reason);
        Assert.Empty(f.LockScreen.Applied);
    }

    [Fact]
    public async Task Files_that_are_gone_or_not_images_are_refused()
    {
        Assert.Equal(ApplyFailureReason.FileNotFound, (await _f.Service.SetLockScreenFileAsync(Path.Combine(_f.Root, "gone.jpg"))).Reason);
        Assert.Equal(ApplyFailureReason.InvalidPath, (await _f.Service.SetLockScreenFileAsync(_f.File("notes.txt"))).Reason);
        Assert.Equal(ApplyFailureReason.InvalidPath, (await _f.Service.SetLockScreenFileAsync("relative.jpg")).Reason);
        Assert.Empty(_f.LockScreen.Applied);
        Assert.Empty(_f.Transcoder.Calls);
    }

    [Fact]
    public async Task The_desktop_the_live_wallpaper_and_the_history_are_left_alone()
    {
        Assert.True((await _f.Service.SetLockScreenAsync(Remote with { LocalFilePath = _f.File("a.jpg") })).Success);
        Assert.True((await _f.Service.SetLockScreenFileAsync(_f.File("b.webp"))).Success);
        _f.LockScreen.Respond = () => Task.FromResult(ApplyResult.Fail(ApplyFailureReason.OperatingSystemRejected, "no"));
        Assert.False((await _f.Service.SetLockScreenFileAsync(_f.File("c.jpg"))).Success);

        Assert.Equal(3, _f.LockScreen.Applied.Count);
        Assert.Empty(_f.Desktop.Applied);
        Assert.Empty(_f.History.Recorded);
        Assert.Equal(0, _f.Video.Deactivations);
        Assert.True(_f.Video.IsActive);
    }

    [Theory]
    [InlineData(false)] // no applier at all
    [InlineData(true)]  // one that says it isn't supported
    public async Task Without_lock_screen_support_nothing_is_downloaded_or_converted(bool hasApplier)
    {
        using var f = new LockScreenFixture(withLockScreen: hasApplier);
        f.LockScreen.IsSupported = false;

        Assert.False(f.Service.CanSetLockScreen);
        Assert.False(f.Actions.CanSetLockScreen);
        foreach (var result in new[] { await f.Service.SetLockScreenAsync(Remote), await f.Service.SetLockScreenFileAsync(f.File("a.webp")) })
        {
            AssertFriendly(result);
            Assert.Equal(ApplyFailureReason.UnsupportedPlatform, result.Reason);
        }
        Assert.Empty(f.Downloads.Enqueued);
        Assert.Empty(f.Transcoder.Calls);
        Assert.Empty(f.LockScreen.Applied);
    }

    [Fact]
    public void With_a_supported_applier_the_lock_screen_can_be_set()
    {
        Assert.True(_f.Service.CanSetLockScreen);
        Assert.True(_f.Actions.CanSetLockScreen);
    }

    [Fact]
    public async Task The_reason_windows_refused_is_passed_on()
    {
        var refusal = ApplyResult.Fail(ApplyFailureReason.OperatingSystemRejected, "Your organization manages it.");
        _f.LockScreen.Respond = () => Task.FromResult(refusal);
        Assert.Equal(refusal, await _f.Service.SetLockScreenFileAsync(_f.File("a.jpg")));
    }

    [Theory]
    [InlineData("a.jpg", WallpaperFitMode.Stretch)]
    [InlineData("a.webp", WallpaperFitMode.Fit)]
    public async Task Applying_to_the_desktop_still_uses_the_fit_mode_records_history_and_stops_the_video(string name, WallpaperFitMode fit)
    {
        var source = _f.File(name);
        Assert.True((await _f.Service.ApplyAsync(Remote with { LocalFilePath = source }, fit)).Success);

        var expected = name.EndsWith(".jpg", StringComparison.Ordinal) ? source : Assert.Single(_f.Transcoder.Calls).Destination;
        Assert.Equal([(expected, fit)], _f.Desktop.Applied);
        Assert.Equal([(Remote.Key, source, fit)], _f.History.Recorded); // the original, not the converted copy
        Assert.Equal(1, _f.Video.Deactivations);
        Assert.Empty(_f.LockScreen.Applied);
    }
}

public class LockScreenPolicyTests
{
    [Theory]
    [InlineData(null, null, null, false)]
    [InlineData(0, null, null, false)]
    [InlineData(0, "", " ", false)]
    [InlineData(1, null, null, true)]
    [InlineData(null, @"C:\corp\lock.jpg", null, true)]
    [InlineData(null, null, @"C:\corp\lock.jpg", true)]
    [InlineData(0, @"\\server\lock.jpg", null, true)] // a forced picture wins over "changing is allowed"
    [InlineData(1, @"C:\corp\lock.jpg", @"C:\corp\lock.jpg", true)]
    public void An_administrator_manages_the_picture_when_changing_is_off_or_a_picture_is_forced(int? noChanging, string? policyImage, string? cspImage, bool managed) =>
        Assert.Equal(managed, WindowsLockScreenApplier.IsManagedByPolicy(noChanging, policyImage, cspImage));

    /// <summary>Only paths without a file: anything else could change the real lock screen.</summary>
    [Fact]
    public async Task The_windows_applier_refuses_unusable_paths_without_touching_the_system()
    {
        var applier = new WindowsLockScreenApplier(NullLogger<WindowsLockScreenApplier>.Instance);
        var missing = Path.Combine(Path.GetTempPath(), "luma-missing-" + Guid.NewGuid().ToString("N") + ".jpg");
        Assert.Equal(ApplyFailureReason.FileNotFound, (await applier.ApplyAsync(missing)).Reason);
        Assert.Equal(ApplyFailureReason.InvalidPath, (await applier.ApplyAsync("luma-missing.jpg")).Reason);
        Assert.Equal(ApplyFailureReason.InvalidPath, (await applier.ApplyAsync("")).Reason);
    }
}

public sealed class LockScreenActionsTests : IDisposable
{
    private readonly LockScreenFixture _f = new();

    public void Dispose() => _f.Dispose();

    /// <summary>Both entry points: a wallpaper from a gallery and a file from the library.</summary>
    private Task<ApplyResult> SetAsync(bool fromLibrary)
    {
        var path = _f.File("a.jpg");
        return fromLibrary
            ? _f.Actions.SetLockScreenLocalAsync(LockScreenFixture.Stored(Samples.Wallpaper(), path))
            : _f.Actions.SetLockScreenAsync(Samples.Wallpaper() with { LocalFilePath = path });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Success_is_confirmed(bool fromLibrary)
    {
        Assert.True((await SetAsync(fromLibrary)).Success);
        Assert.Equal([Path.Combine(_f.Root, "a.jpg")], _f.LockScreen.Applied);
        Assert.Equal([("Lock screen updated", ToastKind.Success)], _f.Toasts.Shown);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_shows_its_message(bool fromLibrary)
    {
        var refusal = ApplyResult.Fail(ApplyFailureReason.OperatingSystemRejected, "Your organization manages it.");
        _f.LockScreen.Respond = () => Task.FromResult(refusal);
        Assert.Equal(refusal, await SetAsync(fromLibrary));
        Assert.Equal([("Your organization manages it.", ToastKind.Error)], _f.Toasts.Shown);
    }

    [Fact]
    public async Task A_failure_without_a_message_still_tells_the_user()
    {
        _f.LockScreen.Respond = () => Task.FromResult(new ApplyResult(false, ApplyFailureReason.Unknown));
        await SetAsync(fromLibrary: false);
        var (message, kind) = Assert.Single(_f.Toasts.Shown);
        Assert.Contains("lock screen", message);
        Assert.Equal(ToastKind.Error, kind);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_unexpected_exception_becomes_a_message(bool fromLibrary, bool synchronously)
    {
        var error = new InvalidOperationException("secret detail");
        _f.LockScreen.Respond = synchronously ? () => throw error : () => Task.FromException<ApplyResult>(error);

        Assert.False((await SetAsync(fromLibrary)).Success);

        var (message, kind) = Assert.Single(_f.Toasts.Shown);
        Assert.Contains("lock screen", message);
        Assert.DoesNotContain("secret detail", message);
        Assert.Equal(ToastKind.Error, kind);
    }
}

public sealed class LockScreenViewModelTests : IDisposable
{
    private const string IdleLabel = "Set as lock screen";
    private const string BusyLabel = "Setting lock screen…";

    /// <summary>No image addresses, so the preview has nothing to load (real images need a running WinUI).</summary>
    private static readonly Wallpaper Sample = Samples.Wallpaper() with { ThumbnailUrl = null, PreviewUrl = null, FullUrl = null };

    private readonly LockScreenFixture _f = new();

    public void Dispose() => _f.Dispose();

    private sealed class NoFavorites : IFavoritesService
    {
        public event EventHandler<FavoriteChangedEventArgs>? FavoriteChanged { add { } remove { } }

        public int Count => 0;
        public bool IsFavorite(string key) => false;
        public Task LoadAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SetFavoriteAsync(Wallpaper wallpaper, bool isFavorite, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> ToggleAsync(Wallpaper wallpaper, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Wallpaper>> QueryAsync(LibraryQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>Stands in for the UI thread: posted work, such as a progress report, runs at once instead of on the thread pool.</summary>
    private sealed class InlineContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try { d(state); }
            finally { SetSynchronizationContext(previous); }
        }
    }

    private static WallpaperItemViewModel Card(LockScreenFixture f, Wallpaper? wallpaper = null) =>
        new(wallpaper ?? Sample, f.Actions, null!, null!, new NoFavorites(), f.Library, "Wallhaven");

    private static PreviewViewModel Preview(LockScreenFixture f)
    {
        var item = Card(f);
        var loader = new ImageLoader(null!, null!, null!, NullLogger<ImageLoader>.Instance);
        return new PreviewViewModel(item, [item], null!, null!, loader, f.Actions, null!, new FakeSettings(), f.Library, NullLogger<PreviewViewModel>.Instance);
    }

    private static Task Start(PreviewViewModel vm)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new InlineContext());
        try { return vm.SetLockScreenCommand.ExecuteAsync(null); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void AssertIdle(PreviewViewModel vm)
    {
        Assert.False(vm.IsSettingLockScreen);
        Assert.Equal(0, vm.LockScreenProgress);
        Assert.Equal(IdleLabel, vm.LockScreenLabel);
    }

    [Fact]
    public async Task The_preview_shows_the_download_then_the_change_then_goes_idle()
    {
        using var vm = Preview(_f);
        var labels = new List<string>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.LockScreenLabel)) labels.Add(vm.LockScreenLabel); };
        var applying = new TaskCompletionSource<ApplyResult>();
        var applyStarted = new TaskCompletionSource();
        _f.LockScreen.Respond = () => { applyStarted.SetResult(); return applying.Task; };
        AssertIdle(vm);

        var run = Start(vm);
        var job = Assert.Single(_f.Downloads.Enqueued);
        Assert.True(vm.IsSettingLockScreen);
        Assert.Equal(BusyLabel, vm.LockScreenLabel);

        job.ReportProgress(42, 100);
        Assert.Equal(0.42, vm.LockScreenProgress);
        Assert.Equal($"Downloading {0.42:P0}", vm.LockScreenLabel);
        Assert.False(vm.IsApplying); // the desktop button is not affected
        Assert.Equal("Set as wallpaper", vm.ApplyLabel);

        job.ReportProgress(100, 100);
        job.MarkCompleted(LockScreenFixture.Stored(Sample, _f.File("a.jpg")));
        await applyStarted.Task;
        Assert.True(vm.IsSettingLockScreen);
        Assert.Equal(BusyLabel, vm.LockScreenLabel);

        applying.SetResult(ApplyResult.Ok());
        await run;
        AssertIdle(vm);
        Assert.Equal(IdleLabel, labels[^1]); // the view heard about every step
        Assert.Contains($"Downloading {0.42:P0}", labels);
    }

    [Fact]
    public async Task A_second_click_while_busy_does_nothing()
    {
        using var vm = Preview(_f);
        var run = Start(vm);
        Assert.False(vm.SetLockScreenCommand.CanExecute(null));

        var second = Start(vm);
        Assert.True(second.IsCompletedSuccessfully);
        Assert.True(vm.IsSettingLockScreen); // the first one is still running
        var job = Assert.Single(_f.Downloads.Enqueued);

        job.MarkCompleted(LockScreenFixture.Stored(Sample, _f.File("a.jpg")));
        await run;
        Assert.Single(_f.LockScreen.Applied);
        AssertIdle(vm);
    }

    [Fact]
    public async Task After_a_failure_the_preview_can_try_again()
    {
        using var vm = Preview(_f);
        var run = Start(vm);
        _f.Downloads.Enqueued[0].ReportProgress(50, 100);
        _f.Downloads.Enqueued[0].MarkFailed("offline");
        await run;
        AssertIdle(vm);

        _f.LockScreen.Respond = () => throw new InvalidOperationException();
        run = Start(vm);
        _f.Downloads.Enqueued[1].MarkCompleted(LockScreenFixture.Stored(Sample, _f.File("a.jpg")));
        await run;
        AssertIdle(vm);
        Assert.Equal([ToastKind.Error, ToastKind.Error], _f.Toasts.Shown.Select(t => t.Kind));
    }

    [Fact]
    public async Task Without_support_the_preview_offers_nothing_and_does_nothing()
    {
        using var f = new LockScreenFixture(withLockScreen: false);
        using var vm = Preview(f);
        Assert.False(vm.CanSetLockScreen);
        Assert.False(Card(f).CanSetLockScreen);
        await Start(vm);
        AssertIdle(vm);
        Assert.Empty(f.Downloads.Enqueued);
        Assert.Empty(f.Toasts.Shown);
    }

    [Fact]
    public async Task The_card_command_sets_its_wallpaper()
    {
        var path = _f.File("a.jpg");
        var card = Card(_f, Sample with { LocalFilePath = path });
        Assert.True(card.CanSetLockScreen);
        await card.SetLockScreenCommand.ExecuteAsync(null);
        Assert.Equal([path], _f.LockScreen.Applied);
        Assert.Empty(_f.Desktop.Applied);
    }

    [Fact]
    public async Task The_library_row_sets_the_file_it_lists()
    {
        var path = _f.File("a.jpg");
        var page = new DownloadsViewModel(_f.Downloads, _f.Library, _f.Actions, null!, null!, null!, _f.Toasts, null!, null!, null!,
            NullLogger<DownloadsViewModel>.Instance);
        var row = new LibraryItemViewModel(LockScreenFixture.Stored(Sample, path), Card(_f), "Wallhaven", page);
        Assert.True(row.CanSetLockScreen);
        await row.SetLockScreenCommand.ExecuteAsync(null);
        Assert.Equal([path], _f.LockScreen.Applied);
        Assert.Empty(_f.Downloads.Enqueued);
        Assert.Empty(_f.Desktop.Applied);
    }
}
