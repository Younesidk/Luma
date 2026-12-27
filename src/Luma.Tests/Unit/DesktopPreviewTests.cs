using System.Runtime.CompilerServices;
using Luma.App.Services;
using Luma.App.ViewModels;
using Luma.Core.Enums;
using Luma.Core.Interfaces;
using Luma.Core.Logic;
using Luma.Core.Models;
using Luma.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.UI.Xaml.Media;

namespace Luma.Tests.Unit;

public class DesktopPreviewPlanTests
{
    private const long MaxBytes = 1_000_000;
    private const string LibraryPath = @"C:\library\a.jpg";
    private const string OwnPath = @"C:\pictures\a.jpg";

    private static readonly Wallpaper Remote = Samples.Wallpaper("a") with { FileSizeBytes = 1000 };

    private static IReadOnlyList<string> Sources(Wallpaper wallpaper, string? libraryPath = null, Func<string, bool>? exists = null) =>
        DesktopPreviewPlan.Sources(wallpaper, libraryPath, MaxBytes, exists ?? (_ => true));

    [Fact]
    public void Sources_go_from_the_library_copy_to_the_own_file_to_the_original_to_the_preview() =>
        Assert.Equal([LibraryPath, OwnPath, Remote.FullUrl!, Remote.PreviewUrl!],
            Sources(Remote with { LocalFilePath = OwnPath }, LibraryPath));

    [Fact]
    public void Files_that_no_longer_exist_are_skipped()
    {
        var wallpaper = Remote with { LocalFilePath = OwnPath };
        Assert.Equal([LibraryPath, Remote.FullUrl!, Remote.PreviewUrl!], Sources(wallpaper, LibraryPath, path => path == LibraryPath));
        Assert.Equal([Remote.FullUrl!, Remote.PreviewUrl!], Sources(wallpaper, LibraryPath, _ => false));
    }

    [Fact]
    public void An_original_over_the_download_limit_is_replaced_by_the_preview()
    {
        Assert.Equal([Remote.PreviewUrl!], Sources(Remote with { FileSizeBytes = MaxBytes + 1 }));
        Assert.Equal([Remote.FullUrl!, Remote.PreviewUrl!], Sources(Remote with { FileSizeBytes = MaxBytes }));
    }

    [Fact]
    public void An_oversized_original_is_not_let_back_in_as_the_preview() =>
        Assert.Empty(Sources(Remote with { FileSizeBytes = MaxBytes + 1, PreviewUrl = Remote.FullUrl }));

    [Fact]
    public void The_download_limit_does_not_apply_to_files_on_disk() =>
        Assert.Equal([LibraryPath, Remote.PreviewUrl!], Sources(Remote with { FileSizeBytes = MaxBytes + 1 }, LibraryPath));

    [Fact]
    public void An_original_of_unknown_size_is_still_tried_before_the_preview() =>
        Assert.Equal([Remote.FullUrl!, Remote.PreviewUrl!], Sources(Remote with { FileSizeBytes = null }));

    [Fact]
    public void Duplicate_and_blank_sources_are_removed()
    {
        Assert.Equal([LibraryPath, Remote.FullUrl!],
            Sources(Remote with { LocalFilePath = LibraryPath, PreviewUrl = Remote.FullUrl }, LibraryPath));
        Assert.Empty(Sources(Remote with { LocalFilePath = "", FullUrl = " ", PreviewUrl = null }, " "));
    }

    [Fact]
    public void A_local_import_only_uses_its_file()
    {
        var import = new Wallpaper { ProviderId = Wallpaper.LocalProviderId, ExternalId = "x", LocalFilePath = OwnPath, FileSizeBytes = 1000 };
        Assert.Equal([OwnPath], Sources(import, OwnPath));
        Assert.Equal([OwnPath], Sources(import));
    }

    [Theory]
    [InlineData(3840, 2160, 1920, 1080, 1920)]   // same shape: the screen width is enough
    [InlineData(5120, 1440, 1920, 1080, 3840)]   // twice as wide: the full height needs twice the width
    [InlineData(5120, 2160, 2560, 1440, 3414)]   // does not divide evenly: rounded up, never a pixel short
    [InlineData(3000, 4000, 1920, 1080, 1920)]   // tall: the width decides, the height is cropped
    [InlineData(3840, 2160, 1080, 1920, 3414)]   // landscape on a portrait screen
    public void Decode_is_just_large_enough_to_cover_the_screen(int width, int height, int screenWidth, int screenHeight, int expected)
    {
        var decoded = DesktopPreviewPlan.DecodeWidth(new WallpaperResolution(width, height), screenWidth, screenHeight);
        Assert.Equal(expected, decoded);
        Assert.True(decoded >= screenWidth);
        Assert.True((long)decoded * height >= (long)screenHeight * width, "The decoded height does not cover the screen.");
    }

    [Theory]
    [InlineData(1280, 720, 3840, 2160)]
    [InlineData(2560, 1080, 2560, 1440)]   // wide enough, but not high enough
    [InlineData(1, 1, 1920, 1080)]
    public void Decode_is_never_wider_than_the_image(int width, int height, int screenWidth, int screenHeight) =>
        Assert.Equal(width, DesktopPreviewPlan.DecodeWidth(new WallpaperResolution(width, height), screenWidth, screenHeight));

    [Fact]
    public void An_unknown_resolution_is_treated_as_16_by_9()
    {
        Assert.Equal(1920, DesktopPreviewPlan.DecodeWidth(null, 1920, 1080));
        Assert.Equal(1920, DesktopPreviewPlan.DecodeWidth(new WallpaperResolution(0, 1080), 1920, 1080));
        Assert.Equal(3440, DesktopPreviewPlan.DecodeWidth(null, 3440, 1440)); // the screen is wider than 16:9
        Assert.Equal(3414, DesktopPreviewPlan.DecodeWidth(null, 1080, 1920)); // portrait screen: 1920 × 16 / 9, rounded up
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 1080)]
    [InlineData(1920, 0)]
    public void A_bad_screen_size_falls_back_to_full_hd(int screenWidth, int screenHeight)
    {
        Assert.Equal(1920, DesktopPreviewPlan.DecodeWidth(new WallpaperResolution(3840, 2160), screenWidth, screenHeight));
        Assert.Equal(1920, DesktopPreviewPlan.DecodeWidth(null, screenWidth, screenHeight));
    }

    [Theory]
    [InlineData(60000, 1000)]   // panorama: the width would pass the limit
    [InlineData(1000, 60000)]   // long strip: the height would
    [InlineData(1, 60000)]
    public void Neither_side_of_the_decode_passes_the_texture_limit(int width, int height)
    {
        var decoded = DesktopPreviewPlan.DecodeWidth(new WallpaperResolution(width, height), 1920, 1080);
        Assert.InRange(decoded, 1, DesktopPreviewPlan.MaxDecodeSize);
        if (width > 1) Assert.True((long)decoded * height / width <= DesktopPreviewPlan.MaxDecodeSize);
    }

    [Fact]
    public void Huge_screens_are_limited_too() =>
        Assert.Equal(DesktopPreviewPlan.MaxDecodeSize, DesktopPreviewPlan.DecodeWidth(null, int.MaxValue, int.MaxValue));

    // ------------------------------------------------------------------ Fit modes

    private static readonly PixelRect Screen = new(0, 0, 1920, 1080);

    private static PixelRect PlaceOne(int width, int height, WallpaperFitMode fit) =>
        Assert.Single(DesktopPreviewPlan.Place(width, height, Screen, Screen, fit));

    [Theory]
    [InlineData(3840, 1080, -960, 0, 3840, 1080)]   // wide: the sides are cropped evenly
    [InlineData(960, 1080, 0, -540, 1920, 2160)]    // tall: top and bottom are, and it is enlarged
    [InlineData(3840, 2160, 0, 0, 1920, 1080)]
    public void Fill_covers_the_screen_around_its_center(int width, int height, int x, int y, int drawnWidth, int drawnHeight) =>
        Assert.Equal(new PixelRect(x, y, drawnWidth, drawnHeight), PlaceOne(width, height, WallpaperFitMode.Fill));

    [Theory]
    [InlineData(3840, 1080, 0, 270, 1920, 540)]     // bars above and below
    [InlineData(540, 1080, 690, 0, 540, 1080)]      // bars left and right
    [InlineData(192, 108, 0, 0, 1920, 1080)]        // small images are enlarged
    public void Fit_shows_the_whole_image_centered(int width, int height, int x, int y, int drawnWidth, int drawnHeight) =>
        Assert.Equal(new PixelRect(x, y, drawnWidth, drawnHeight), PlaceOne(width, height, WallpaperFitMode.Fit));

    [Fact]
    public void Stretch_is_exactly_the_screen() => Assert.Equal(Screen, PlaceOne(500, 3000, WallpaperFitMode.Stretch));

    [Fact]
    public void Center_keeps_the_real_size()
    {
        Assert.Equal(new PixelRect(560, 240, 800, 600), PlaceOne(800, 600, WallpaperFitMode.Center));
        Assert.Equal(new PixelRect(-960, -540, 3840, 2160), PlaceOne(3840, 2160, WallpaperFitMode.Center));
    }

    [Fact]
    public void Tile_repeats_the_real_size_from_the_top_left_until_the_screen_is_covered()
    {
        var tiles = DesktopPreviewPlan.Place(800, 600, Screen, Screen, WallpaperFitMode.Tile);
        Assert.Equal([(0, 0), (800, 0), (1600, 0), (0, 600), (800, 600), (1600, 600)], tiles.Select(t => (t.X, t.Y)));
        Assert.All(tiles, t => Assert.Equal((800, 600), (t.Width, t.Height)));
        Assert.Equal(new PixelRect(0, 0, 3840, 2160), PlaceOne(3840, 2160, WallpaperFitMode.Tile));
        Assert.Equal(DesktopPreviewPlan.MaxTiles, DesktopPreviewPlan.Place(1, 1, Screen, Screen, WallpaperFitMode.Tile).Count);
    }

    [Fact]
    public void Span_shows_this_screens_part_of_an_image_across_all_screens()
    {
        var right = new PixelRect(1920, 0, 1920, 1080);
        var both = new PixelRect(0, 0, 3840, 1080);
        Assert.Equal([new PixelRect(-1920, 0, 3840, 1080)], DesktopPreviewPlan.Place(3840, 1080, right, both, WallpaperFitMode.Span));
        Assert.Equal([new PixelRect(0, 0, 3840, 1080)], DesktopPreviewPlan.Place(3840, 1080, Screen, both, WallpaperFitMode.Span));
        Assert.Equal(PlaceOne(2560, 1080, WallpaperFitMode.Fill), PlaceOne(2560, 1080, WallpaperFitMode.Span)); // one screen
    }

    [Fact]
    public void Nothing_is_placed_without_an_image_or_a_screen()
    {
        foreach (var fit in Enum.GetValues<WallpaperFitMode>())
        {
            Assert.Empty(DesktopPreviewPlan.Place(0, 100, Screen, Screen, fit));
            Assert.Empty(DesktopPreviewPlan.Place(100, 100, default, default, fit));
        }
    }

    [Theory]
    [InlineData(WallpaperFitMode.Fill, 5120, 1440, 3840)]
    [InlineData(WallpaperFitMode.Stretch, 5120, 1440, 3840)]
    [InlineData(WallpaperFitMode.Fit, 5120, 1440, 1920)]
    [InlineData(WallpaperFitMode.Fit, 2160, 3840, 608)]
    [InlineData(WallpaperFitMode.Center, 5120, 1440, 5120)]    // real pixels
    [InlineData(WallpaperFitMode.Tile, 3000, 4000, 3000)]
    [InlineData(WallpaperFitMode.Center, 15360, 8640, 7680)]   // too large to keep whole
    public void Decode_matches_what_the_fit_mode_draws(WallpaperFitMode fit, int width, int height, int expected) =>
        Assert.Equal(expected, DesktopPreviewPlan.DecodeWidth(new WallpaperResolution(width, height), Screen, Screen, fit));

    [Fact]
    public void Decode_for_span_covers_all_screens() =>
        Assert.Equal(3840, DesktopPreviewPlan.DecodeWidth(new WallpaperResolution(7680, 2160), Screen, new PixelRect(0, 0, 3840, 1080), WallpaperFitMode.Span));
}

public class DesktopPreviewViewModelTests
{
    private const string Thumbnail = "https://example.test/thumb.jpg";

    /// <summary>Any file that exists: the fake loader never reads it.</summary>
    private static readonly string ExistingFile = typeof(DesktopPreviewViewModelTests).Assembly.Location;

    private static readonly Wallpaper Sample = Samples.Wallpaper();

    private static readonly PixelRect Screen = new(0, 0, 1920, 1080);

    /// <summary>A view model with its fakes, recording every property change.</summary>
    private sealed class Fixture
    {
        public Fixture(Wallpaper? wallpaper = null, string? thumbnail = Thumbnail, string? libraryPath = null,
            WallpaperFitMode fit = WallpaperFitMode.Fill)
        {
            Vm = new DesktopPreviewViewModel(wallpaper ?? Sample, thumbnail, fit, Loader, new FakeLibrary(libraryPath),
                NullLogger<DesktopPreviewViewModel>.Instance);
            Vm.PropertyChanged += (_, e) =>
            {
                Changes.Add(e.PropertyName!);
                if (e.PropertyName == nameof(Vm.IsLoading)) LoadingStates.Add(Vm.IsLoading);
            };
        }

        public FakeLoader Loader { get; } = new();
        public DesktopPreviewViewModel Vm { get; }
        public List<string> Changes { get; } = [];
        public List<bool> LoadingStates { get; } = [];

        public Task LoadAsync() => Vm.LoadAsync(Screen, Screen);
    }

    private sealed class FakeLoader : IImageLoader
    {
        public Func<string, Task<IImageLease>>? Thumbnails { get; set; }
        public Func<string, Task<IImageLease>>? Previews { get; set; }
        public List<(string Kind, string Source, int Width)> Requests { get; } = [];
        public List<FakeLease> Leases { get; } = [];
        public TaskCompletionSource PreviewRequested { get; } = new();
        public IEnumerable<string> PreviewSources => Requests.Where(r => r.Kind == "full").Select(r => r.Source);

        public FakeLease Lease()
        {
            var lease = new FakeLease();
            Leases.Add(lease);
            return lease;
        }

        public Task<IImageLease> AcquireThumbnailAsync(string source, int decodeWidth, CancellationToken ct)
        {
            Requests.Add(("thumbnail", source, decodeWidth));
            return Thumbnails?.Invoke(source) ?? Task.FromResult<IImageLease>(Lease());
        }

        public Task<IImageLease> AcquirePreviewAsync(string url, int decodeWidth, CancellationToken ct)
        {
            Requests.Add(("full", url, decodeWidth));
            PreviewRequested.TrySetResult();
            return Previews?.Invoke(url) ?? Task.FromResult<IImageLease>(Lease());
        }
    }

    private sealed class FakeLease : IImageLease
    {
        public FakeLease()
        {
            // Real sources need a running WinUI. This one is only ever compared by reference and never touched.
            Source = (ImageSource)RuntimeHelpers.GetUninitializedObject(typeof(ImageSource));
            GC.SuppressFinalize(Source);
        }

        public ImageSource Source { get; }
        public int PixelWidth { get; init; } = 1920;
        public int PixelHeight { get; init; } = 1080;
        public int DisposeCount { get; private set; }
        public Action? Disposing { get; set; }

        public void Dispose()
        {
            DisposeCount++;
            Disposing?.Invoke();
        }
    }

    private sealed class FakeLibrary(string? localPath) : IDownloadLibrary
    {
        public event EventHandler<LibraryChangedEventArgs>? Changed { add { } remove { } }

        public string? GetLocalPath(string wallpaperKey) => localPath;
        public bool IsDownloaded(string wallpaperKey) => localPath is not null;
        public Task LoadAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DownloadedWallpaper>> QueryAsync(LibraryQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadedWallpaper?> FindByKeyAsync(string wallpaperKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadedWallpaper?> FindBySha256Async(string sha256, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadedWallpaper> AddAsync(Wallpaper wallpaper, string filePath, string? sha256, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DownloadedWallpaper> ImportFileAsync(string filePath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveAsync(long downloadId, bool deleteFile, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DownloadedWallpaper>> GetRotationCandidatesAsync(RotationSource source, long? collectionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static Task<IImageLease> Fail(Exception? error = null) =>
        Task.FromException<IImageLease>(error ?? new HttpRequestException("offline"));

    [Fact]
    public async Task The_card_thumbnail_is_shown_before_the_full_image_is_requested()
    {
        var f = new Fixture();
        var thumbnail = new TaskCompletionSource<IImageLease>();
        var full = new TaskCompletionSource<IImageLease>();
        f.Loader.Thumbnails = _ => thumbnail.Task;
        f.Loader.Previews = _ => full.Task;

        var load = f.LoadAsync();
        Assert.Equal([("thumbnail", Thumbnail, 420)], f.Loader.Requests); // 420: what the gallery cards have in the cache

        var thumbnailLease = f.Loader.Lease();
        thumbnail.SetResult(thumbnailLease);
        await f.Loader.PreviewRequested.Task;
        Assert.Same(thumbnailLease.Source, f.Vm.Placeholder);
        Assert.Null(f.Vm.Image);
        Assert.Equal(("full", Sample.FullUrl!, 1920), f.Loader.Requests[1]);

        var fullLease = f.Loader.Lease();
        full.SetResult(fullLease);
        await load;
        Assert.Same(fullLease.Source, f.Vm.Image);
        Assert.Same(thumbnailLease.Source, f.Vm.Placeholder); // stays for the cross-fade
        Assert.Null(f.Vm.StatusText);
        Assert.Equal(2, f.Loader.Requests.Count);
    }

    [Fact]
    public async Task The_library_copy_is_used_when_there_is_one()
    {
        var f = new Fixture(libraryPath: ExistingFile);
        await f.LoadAsync();
        Assert.Equal([ExistingFile], f.Loader.PreviewSources);
    }

    [Fact]
    public async Task The_full_image_is_decoded_to_cover_the_screen()
    {
        var f = new Fixture(Sample with { Resolution = new WallpaperResolution(5120, 1440) });
        await f.LoadAsync();
        Assert.Equal(3840, f.Loader.Requests.Single(r => r.Kind == "full").Width);
    }

    [Fact]
    public async Task Center_uses_the_original_size_even_when_only_a_smaller_image_could_be_loaded()
    {
        var f = new Fixture(Sample with { Resolution = new WallpaperResolution(3840, 2160) }, fit: WallpaperFitMode.Center);
        f.Loader.Previews = _ => Task.FromResult<IImageLease>(new FakeLease { PixelWidth = 1280, PixelHeight = 720 });
        await f.LoadAsync();
        Assert.Equal([new PixelRect(-960, -540, 3840, 2160)], f.Vm.Placement);
    }

    [Fact]
    public async Task A_photo_stored_sideways_is_placed_upright()
    {
        var f = new Fixture(Sample with { Resolution = new WallpaperResolution(1600, 800) }, fit: WallpaperFitMode.Center);
        f.Loader.Previews = _ => Task.FromResult<IImageLease>(new FakeLease { PixelWidth = 800, PixelHeight = 1600 });
        await f.LoadAsync();
        Assert.Equal([new PixelRect(560, -260, 800, 1600)], f.Vm.Placement);
    }

    [Fact]
    public async Task An_image_of_unknown_size_is_placed_by_its_own_pixels()
    {
        var f = new Fixture(Sample with { Resolution = null }, fit: WallpaperFitMode.Center);
        f.Loader.Previews = _ => Task.FromResult<IImageLease>(new FakeLease { PixelWidth = 800, PixelHeight = 600 });
        await f.LoadAsync();
        Assert.Equal([new PixelRect(560, 240, 800, 600)], f.Vm.Placement);
    }

    [Fact]
    public async Task The_placement_is_known_before_an_image_is_shown()
    {
        var f = new Fixture(fit: WallpaperFitMode.Fit);
        await f.LoadAsync();
        Assert.True(f.Changes.IndexOf(nameof(f.Vm.Placement)) is var placed and >= 0 && placed < f.Changes.IndexOf(nameof(f.Vm.Placeholder)));
    }

    [Fact]
    public async Task An_original_over_the_loaders_limit_is_not_requested()
    {
        var f = new Fixture(Sample with { FileSizeBytes = ImageLoader.MaxPreviewBytes + 1 });
        await f.LoadAsync();
        Assert.Equal([Sample.PreviewUrl!], f.Loader.PreviewSources);
    }

    [Fact]
    public async Task A_failed_source_falls_through_to_the_next_one()
    {
        var f = new Fixture(libraryPath: ExistingFile);
        f.Loader.Previews = url => url == Sample.PreviewUrl ? Task.FromResult<IImageLease>(f.Loader.Lease()) : Fail();
        await f.LoadAsync();
        Assert.Equal([ExistingFile, Sample.FullUrl!, Sample.PreviewUrl!], f.Loader.PreviewSources);
        Assert.NotNull(f.Vm.Image);
        Assert.Null(f.Vm.StatusText);
    }

    [Fact]
    public async Task A_timeout_is_a_failure_and_not_our_own_cancellation()
    {
        var f = new Fixture();
        f.Loader.Thumbnails = _ => Fail(new TaskCanceledException("timeout"));
        f.Loader.Previews = url => url == Sample.FullUrl ? Fail(new TaskCanceledException("timeout")) : Task.FromResult<IImageLease>(f.Loader.Lease());
        await f.LoadAsync();
        Assert.Equal([Sample.FullUrl!, Sample.PreviewUrl!], f.Loader.PreviewSources);
        Assert.NotNull(f.Vm.Image);
        Assert.False(f.Vm.IsLoading);
    }

    [Fact]
    public async Task When_every_source_times_out_the_user_is_told()
    {
        var f = new Fixture();
        f.Loader.Previews = _ => Fail(new TaskCanceledException("timeout"));
        await f.LoadAsync();
        Assert.Equal("Full quality couldn't be loaded", f.Vm.StatusText);
        Assert.Equal([true, false], f.LoadingStates);
    }

    [Fact]
    public async Task The_status_tells_whether_at_least_the_thumbnail_is_shown()
    {
        var withThumbnail = new Fixture();
        withThumbnail.Loader.Previews = _ => Fail();
        await withThumbnail.LoadAsync();
        Assert.Equal("Full quality couldn't be loaded", withThumbnail.Vm.StatusText);
        Assert.NotNull(withThumbnail.Vm.Placeholder);

        var withNothing = new Fixture();
        withNothing.Loader.Thumbnails = _ => Fail();
        withNothing.Loader.Previews = _ => Fail();
        await withNothing.LoadAsync();
        Assert.Equal("This wallpaper couldn't be loaded", withNothing.Vm.StatusText);
    }

    [Fact]
    public async Task A_wallpaper_without_any_source_reports_that_it_could_not_be_loaded()
    {
        var f = new Fixture(new Wallpaper { ProviderId = Wallpaper.LocalProviderId, ExternalId = "gone", LocalFilePath = @"C:\luma-tests\gone.jpg" }, thumbnail: null);
        await f.LoadAsync();
        Assert.Empty(f.Loader.Requests);
        Assert.Equal("This wallpaper couldn't be loaded", f.Vm.StatusText);
        Assert.Equal([true, false], f.LoadingStates);
    }

    [Fact]
    public async Task A_failed_thumbnail_alone_is_not_reported()
    {
        var f = new Fixture();
        f.Loader.Thumbnails = _ => Fail();
        await f.LoadAsync();
        Assert.Null(f.Vm.Placeholder);
        Assert.NotNull(f.Vm.Image);
        Assert.Null(f.Vm.StatusText);
        Assert.DoesNotContain(nameof(f.Vm.StatusText), f.Changes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Without_a_thumbnail_the_full_image_is_requested_directly(string? thumbnail)
    {
        var f = new Fixture(thumbnail: thumbnail);
        await f.LoadAsync();
        Assert.Equal("full", Assert.Single(f.Loader.Requests).Kind);
    }

    [Fact]
    public async Task Loading_lasts_from_the_call_until_the_full_image_is_there()
    {
        var f = new Fixture();
        var full = new TaskCompletionSource<IImageLease>();
        f.Loader.Previews = _ => full.Task;
        Assert.False(f.Vm.IsLoading);

        var load = f.LoadAsync();
        Assert.True(f.Vm.IsLoading);
        Assert.NotNull(f.Vm.Placeholder);

        full.SetResult(f.Loader.Lease());
        await load;
        Assert.Equal([true, false], f.LoadingStates);
    }

    [Fact]
    public async Task Closing_while_the_thumbnail_loads_drops_the_late_thumbnail()
    {
        var f = new Fixture();
        var thumbnail = new TaskCompletionSource<IImageLease>();
        f.Loader.Thumbnails = _ => thumbnail.Task;
        var load = f.LoadAsync();

        f.Vm.Dispose();
        f.Changes.Clear();
        var late = f.Loader.Lease();
        thumbnail.SetResult(late);
        await load;

        Assert.Equal(1, late.DisposeCount);
        Assert.Null(f.Vm.Placeholder);
        Assert.Empty(f.Changes);
        Assert.Empty(f.Loader.PreviewSources);
    }

    [Fact]
    public async Task Closing_while_the_full_image_loads_drops_the_late_image()
    {
        var f = new Fixture();
        var full = new TaskCompletionSource<IImageLease>();
        f.Loader.Previews = _ => full.Task;
        var load = f.LoadAsync();
        var thumbnailLease = Assert.Single(f.Loader.Leases);

        f.Vm.Dispose();
        Assert.Equal(1, thumbnailLease.DisposeCount); // freed at once, not when the download ends
        f.Changes.Clear();
        var late = f.Loader.Lease();
        full.SetResult(late);
        await load;

        Assert.Equal(1, late.DisposeCount);
        Assert.Equal(1, thumbnailLease.DisposeCount);
        Assert.Null(f.Vm.Image);
        Assert.Empty(f.Changes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closing_cancels_the_load_without_trying_more_sources_or_reporting_an_error(bool duringThumbnail)
    {
        var f = new Fixture();
        var pending = new TaskCompletionSource<IImageLease>();
        if (duringThumbnail) f.Loader.Thumbnails = _ => pending.Task;
        else f.Loader.Previews = _ => pending.Task;
        var load = f.LoadAsync();
        var requests = f.Loader.Requests.Count;

        f.Vm.Dispose();
        f.Changes.Clear();
        pending.SetException(new OperationCanceledException());
        await load;

        Assert.Equal(requests, f.Loader.Requests.Count);
        Assert.Null(f.Vm.StatusText);
        Assert.Empty(f.Changes);
    }

    [Fact]
    public async Task Closing_cancels_the_token_given_to_the_loader()
    {
        var loader = new TokenLoader();
        var vm = new DesktopPreviewViewModel(Sample, Thumbnail, WallpaperFitMode.Fill, loader, new FakeLibrary(null), NullLogger<DesktopPreviewViewModel>.Instance);
        var load = vm.LoadAsync(Screen, Screen);
        Assert.False(load.IsCompleted);
        vm.Dispose();
        await load; // only ends because the token was cancelled
        Assert.Equal(1, loader.Requests);
    }

    private sealed class TokenLoader : IImageLoader
    {
        public int Requests { get; private set; }

        public Task<IImageLease> AcquireThumbnailAsync(string source, int decodeWidth, CancellationToken ct)
        {
            Requests++;
            var pending = new TaskCompletionSource<IImageLease>();
            ct.Register(() => pending.TrySetCanceled(ct));
            return pending.Task;
        }

        public Task<IImageLease> AcquirePreviewAsync(string url, int decodeWidth, CancellationToken ct) => AcquireThumbnailAsync(url, decodeWidth, ct);
    }

    [Fact]
    public async Task Closing_takes_both_images_off_the_screen_before_freeing_them()
    {
        var f = new Fixture();
        await f.LoadAsync();
        Assert.Equal(2, f.Loader.Leases.Count);
        Assert.NotNull(f.Vm.Image);
        Assert.NotNull(f.Vm.Placeholder);

        // XAML fails fast on a displayed image that was freed, so the view must have heard about both first.
        f.Changes.Clear();
        var log = f.Changes;
        foreach (var lease in f.Loader.Leases) lease.Disposing = () => log.Add("freed");
        f.Vm.Dispose();

        Assert.Equal(4, log.Count);
        Assert.Equal([nameof(f.Vm.Image), nameof(f.Vm.Placeholder)], log.Take(2).Order());
        Assert.Equal(["freed", "freed"], log.Skip(2));
        Assert.Null(f.Vm.Image);
        Assert.Null(f.Vm.Placeholder);
    }

    [Fact]
    public async Task Closing_twice_frees_each_image_once()
    {
        var f = new Fixture();
        await f.LoadAsync();
        f.Vm.Dispose();
        f.Changes.Clear();
        f.Vm.Dispose();
        Assert.Equal([1, 1], f.Loader.Leases.Select(l => l.DisposeCount));
        Assert.Empty(f.Changes);
    }

    [Fact]
    public async Task Loading_after_closing_does_nothing()
    {
        var f = new Fixture();
        f.Vm.Dispose();
        await f.LoadAsync();
        Assert.Empty(f.Loader.Requests);
        Assert.Empty(f.Changes);
        Assert.False(f.Vm.IsLoading);
    }

    [Fact]
    public async Task Opening_and_closing_repeatedly_leaves_no_images_behind()
    {
        for (var i = 0; i < 50; i++)
        {
            var f = new Fixture();
            var full = new TaskCompletionSource<IImageLease>();
            if (i % 2 == 1) f.Loader.Previews = _ => full.Task; // every other preview is closed before it has loaded
            var load = f.LoadAsync();
            if (i % 2 == 0) await load;
            f.Vm.Dispose();
            if (i % 2 == 1) full.SetResult(f.Loader.Lease());
            await load;

            Assert.Equal([1, 1], f.Loader.Leases.Select(l => l.DisposeCount));
        }
    }

    // ------------------------------------------------------------------ The command on the wallpaper card

    private sealed class FakeDesktopPreview : IDesktopPreviewService
    {
        public List<(Wallpaper Wallpaper, string? Thumbnail, WallpaperFitMode? Fit)> Shown { get; } = [];
        public void Show(Wallpaper wallpaper, string? thumbnailSource, WallpaperFitMode? fitMode = null) => Shown.Add((wallpaper, thumbnailSource, fitMode));
        public void Close() { }
    }

    private sealed class FakePreview : IPreviewService
    {
        public int Opened { get; private set; }
        public void Open(WallpaperItemViewModel item, IReadOnlyList<WallpaperItemViewModel> context) => Opened++;
        public void Close() { }
    }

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

    [Fact]
    public void The_card_command_shows_its_wallpaper_with_the_thumbnail_the_card_uses()
    {
        var import = Sample with { ThumbnailUrl = null, LocalFilePath = @"C:\pictures\a.jpg" };
        foreach (var (wallpaper, thumbnail) in new[] { (Sample, Sample.ThumbnailUrl), (import, import.LocalFilePath) })
        {
            var desktop = new FakeDesktopPreview();
            var detail = new FakePreview();
            // The actions are only used by the other commands.
            var card = new WallpaperItemViewModel(wallpaper, null!, detail, desktop, new NoFavorites(), new FakeLibrary(null), "Wallhaven");

            card.PreviewAsWallpaperCommand.Execute(null);

            var shown = Assert.Single(desktop.Shown);
            Assert.Same(wallpaper, shown.Wallpaper);
            Assert.Equal(thumbnail, shown.Thumbnail);
            Assert.Null(shown.Fit); // the default from the settings, like the card's "Set as wallpaper"
            Assert.Equal(card.ThumbnailSource, shown.Thumbnail);
            Assert.Equal(0, detail.Opened);
        }
    }
}
