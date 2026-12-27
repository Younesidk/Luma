using CommunityToolkit.Mvvm.ComponentModel;
using Luma.App.Services;
using Luma.Core.Enums;
using Luma.Core.Interfaces;
using Luma.Core.Logic;
using Luma.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Media;

namespace Luma.App.ViewModels;

/// <summary>
/// One wallpaper shown full screen as if it were set on the desktop with a given fit mode. The cached thumbnail appears instantly, then a single
/// image decoded for the screen covers it. Both are released when the preview closes.
/// </summary>
public sealed partial class DesktopPreviewViewModel : ObservableObject, IDisposable
{
    /// <summary>The gallery cards decode at exactly this width, so the thumbnail is usually in the cache already.</summary>
    private const int ThumbnailDecodeWidth = 420;

    private readonly Wallpaper _wallpaper;
    private readonly string? _thumbnailSource;
    private readonly WallpaperFitMode _fitMode;
    private readonly IImageLoader _images;
    private readonly IDownloadLibrary _library;
    private readonly ILogger<DesktopPreviewViewModel> _logger;
    private readonly CancellationTokenSource _cts = new();
    private IImageLease? _placeholderLease;
    private IImageLease? _imageLease;
    private bool _disposed;

    public DesktopPreviewViewModel(Wallpaper wallpaper, string? thumbnailSource, WallpaperFitMode fitMode, IImageLoader images,
        IDownloadLibrary library, ILogger<DesktopPreviewViewModel> logger)
    {
        _wallpaper = wallpaper;
        _thumbnailSource = thumbnailSource;
        _fitMode = fitMode;
        _images = images;
        _library = library;
        _logger = logger;
    }

    public string Key => _wallpaper.Key;
    public string Title => _wallpaper.DisplayTitle;

    /// <summary>True when the image is distorted to the shape of its rectangle instead of keeping its own.</summary>
    public bool IsStretched => _fitMode == WallpaperFitMode.Stretch;

    /// <summary>
    /// Where to draw the image, in physical pixels from the screen's top-left corner: one rectangle, or many for Tile. It
    /// applies to <see cref="Placeholder"/> and <see cref="Image"/> alike and is always set before them.
    /// </summary>
    [ObservableProperty]
    private IReadOnlyList<PixelRect> _placement = [];

    /// <summary>The thumbnail. It stays set after <see cref="Image"/> arrives, so the view can cross-fade over it.</summary>
    [ObservableProperty]
    private ImageSource? _placeholder;

    /// <summary>The wallpaper in screen quality.</summary>
    [ObservableProperty]
    private ImageSource? _image;

    [ObservableProperty]
    private bool _isLoading;

    /// <summary>Set when the wallpaper could not be loaded in full quality.</summary>
    [ObservableProperty]
    private string? _statusText;

    /// <summary>
    /// Loads the images for a screen, given with the area of all screens together (both in physical pixels). Call once, on
    /// the UI thread; never throws.
    /// </summary>
    public async Task LoadAsync(PixelRect screen, PixelRect desktop)
    {
        if (_disposed) return;
        var ct = _cts.Token;
        try
        {
            IsLoading = true;
            await LoadPlaceholderAsync(screen, desktop, ct);
            if (ct.IsCancellationRequested) return;
            await LoadImageAsync(screen, desktop, ct);
            if (ct.IsCancellationRequested) return;
            if (_imageLease is null)
                StatusText = _placeholderLease is null ? "This wallpaper couldn't be loaded" : "Full quality couldn't be loaded";
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            _logger.LogError(ex, "Desktop preview failed for {Key}", Key);
            StatusText = "This wallpaper couldn't be loaded";
        }
        finally
        {
            if (!ct.IsCancellationRequested) IsLoading = false;
        }
    }

    private async Task LoadPlaceholderAsync(PixelRect screen, PixelRect desktop, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_thumbnailSource)) return;

        IImageLease lease;
        try
        {
            lease = await _images.AcquireThumbnailAsync(_thumbnailSource, ThumbnailDecodeWidth, ct);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) _logger.LogDebug(ex, "Desktop preview thumbnail unavailable for {Key}", Key);
            return;
        }

        if (ct.IsCancellationRequested)
        {
            lease.Dispose();
            return;
        }
        _placeholderLease = lease;
        // Thumbnails can be cropped to another shape, so the size the provider states comes first.
        var size = _wallpaper.Resolution is { IsValid: true } stated ? stated : new WallpaperResolution(lease.PixelWidth, lease.PixelHeight);
        SetPlacement(size, screen, desktop);
        Placeholder = lease.Source;
    }

    private async Task LoadImageAsync(PixelRect screen, PixelRect desktop, CancellationToken ct)
    {
        var decodeWidth = DesktopPreviewPlan.DecodeWidth(_wallpaper.Resolution, screen, desktop, _fitMode);
        var sources = DesktopPreviewPlan.Sources(_wallpaper, _library.GetLocalPath(Key), ImageLoader.MaxPreviewBytes, File.Exists);
        foreach (var source in sources)
        {
            IImageLease lease;
            try
            {
                lease = await _images.AcquirePreviewAsync(source, decodeWidth, ct);
            }
            catch (Exception ex)
            {
                // A request that timed out also throws OperationCanceledException, so only the token tells whether we closed.
                if (ct.IsCancellationRequested) return;
                _logger.LogWarning(ex, "Desktop preview of {Key} could not load {Source}", Key, source);
                continue;
            }

            if (ct.IsCancellationRequested)
            {
                lease.Dispose();
                return;
            }
            _imageLease = lease;
            SetPlacement(OriginalSize(lease), screen, desktop);
            Image = lease.Source;
            return;
        }
    }

    /// <summary>
    /// The size of the original, which decides how large Center and Tile draw it; the decoded image may be smaller. Photos
    /// stored sideways are stated in their stored orientation but decoded upright, so follow the decoded one.
    /// </summary>
    private WallpaperResolution OriginalSize(IImageLease lease)
    {
        if (_wallpaper.Resolution is not { IsValid: true } stated) return new WallpaperResolution(lease.PixelWidth, lease.PixelHeight);
        var sideways = stated.Width > stated.Height && lease.PixelWidth < lease.PixelHeight ||
                       stated.Width < stated.Height && lease.PixelWidth > lease.PixelHeight;
        return sideways ? new WallpaperResolution(stated.Height, stated.Width) : stated;
    }

    private void SetPlacement(WallpaperResolution size, PixelRect screen, PixelRect desktop)
    {
        var placement = DesktopPreviewPlan.Place(size.Width, size.Height, screen, desktop, _fitMode);
        if (!placement.SequenceEqual(Placement)) Placement = placement;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // A load in flight holds its own copy of the token, which keeps reporting the cancellation after the source is gone.
        _cts.Cancel();

        // Detach before releasing: closing an image that is still displayed makes XAML fail fast.
        Image = null;
        Placeholder = null;
        _imageLease?.Dispose();
        _imageLease = null;
        _placeholderLease?.Dispose();
        _placeholderLease = null;
        _cts.Dispose();
    }
}
