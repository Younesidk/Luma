using Luma.Core.Enums;
using Luma.Core.Models;

namespace Luma.Core.Logic;

/// <summary>
/// Decides which file or address the full-screen "Preview as wallpaper" loads, how large to decode it and where to draw it.
/// </summary>
public static class DesktopPreviewPlan
{
    /// <summary>Direct3D's texture limit. A larger bitmap cannot be shown at all.</summary>
    public const int MaxDecodeSize = 16384;

    /// <summary>Center and Tile show real pixels, so they need the whole image. This keeps that to about 130 MB.</summary>
    public const int MaxNativePixels = 7680 * 4320;

    /// <summary>Only reached by tiny pictures, which would otherwise need tens of thousands of tiles.</summary>
    public const int MaxTiles = 2500;

    private const int FallbackScreenWidth = 1920;
    private const int FallbackScreenHeight = 1080;

    /// <summary>
    /// The places to load the wallpaper from, best quality first: the library copy, the wallpaper's own file, the original
    /// online and finally the provider's preview. The original goes before the preview because that is only a small
    /// thumbnail for some wallpapers (Wallhaven files that are large or of unknown size). An original known to be larger
    /// than <paramref name="maxRemoteBytes"/> is left out, as its download would be refused anyway.
    /// </summary>
    public static IReadOnlyList<string> Sources(Wallpaper wallpaper, string? libraryPath, long maxRemoteBytes, Func<string, bool> fileExists)
    {
        var sources = new List<string>(4);
        AddFile(libraryPath);
        AddFile(wallpaper.LocalFilePath); // may be stale, for example in the history
        var originalTooLarge = wallpaper.FileSizeBytes > maxRemoteBytes;
        if (!originalTooLarge) Add(wallpaper.FullUrl);
        if (!originalTooLarge || wallpaper.PreviewUrl != wallpaper.FullUrl) Add(wallpaper.PreviewUrl);
        return sources;

        void AddFile(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && fileExists(path)) Add(path);
        }

        void Add(string? source)
        {
            if (!string.IsNullOrWhiteSpace(source) && !sources.Contains(source)) sources.Add(source);
        }
    }

    /// <summary>
    /// The width to decode to so that the image covers the screen in both directions without being upscaled from a smaller
    /// decode. An image wider than the screen's shape needs more than the screen width, because its sides are cropped.
    /// Never more than the image's own width. Without a known resolution a 16:9 image is assumed.
    /// </summary>
    public static int DecodeWidth(WallpaperResolution? resolution, int screenWidth, int screenHeight)
    {
        if (screenWidth <= 0 || screenHeight <= 0) (screenWidth, screenHeight) = (FallbackScreenWidth, FallbackScreenHeight);

        if (resolution is not { IsValid: true } image)
            return (int)Math.Clamp(Math.Max(screenWidth, CeilingDivide(screenHeight * 16L, 9)), 1, MaxDecodeSize);

        // Same as image width × max(screen width / image width, screen height / image height), without rounding errors.
        var covering = Math.Max(screenWidth, CeilingDivide((long)screenHeight * image.Width, image.Height));
        // A very tall image reaches the texture limit with its height first.
        var tallest = (long)MaxDecodeSize * image.Width / image.Height;
        return (int)Math.Clamp(Math.Min(Math.Min(covering, image.Width), tallest), 1, MaxDecodeSize);
    }

    /// <summary>
    /// The width to decode to for a fit mode. <paramref name="desktop"/> is the area of all screens together, which is what
    /// Span covers.
    /// </summary>
    public static int DecodeWidth(WallpaperResolution? resolution, PixelRect screen, PixelRect desktop, WallpaperFitMode fit)
    {
        var image = resolution is { IsValid: true } stated ? stated : default;
        switch (fit)
        {
            case WallpaperFitMode.Center or WallpaperFitMode.Tile:
                if (!image.IsValid) return 7680;
                var limit = Math.Sqrt((double)MaxNativePixels * image.Width / image.Height);
                var tallest = (double)MaxDecodeSize * image.Width / image.Height;
                return (int)Math.Clamp(Math.Min(Math.Min(limit, tallest), image.Width), 1, MaxDecodeSize);

            case WallpaperFitMode.Fit when image.IsValid && !screen.IsEmpty:
                return Math.Clamp(Math.Min(Contain(image.Width, image.Height, screen).Width, image.Width), 1, MaxDecodeSize);

            case WallpaperFitMode.Span when !desktop.IsEmpty:
                return DecodeWidth(resolution, desktop.Width, desktop.Height);

            default:
                return DecodeWidth(resolution, screen.Width, screen.Height);
        }
    }

    /// <summary>
    /// Where Windows draws an image of the given size for a fit mode, in pixels relative to the screen's top-left corner.
    /// One rectangle, or several for Tile. Rectangles may reach past the screen; that part is simply not visible.
    /// </summary>
    public static IReadOnlyList<PixelRect> Place(int imageWidth, int imageHeight, PixelRect screen, PixelRect desktop, WallpaperFitMode fit)
    {
        if (imageWidth <= 0 || imageHeight <= 0 || screen.IsEmpty) return [];
        var area = new PixelRect(0, 0, screen.Width, screen.Height);
        return fit switch
        {
            WallpaperFitMode.Stretch => [area],
            WallpaperFitMode.Fit => [Contain(imageWidth, imageHeight, area)],
            WallpaperFitMode.Center => [Centered(imageWidth, imageHeight, area)],
            WallpaperFitMode.Tile => Tiles(imageWidth, imageHeight, area),
            WallpaperFitMode.Span when !desktop.IsEmpty => [Cover(imageWidth, imageHeight, desktop.Offset(-screen.X, -screen.Y))],
            _ => [Cover(imageWidth, imageHeight, area)]
        };
    }

    private static PixelRect Cover(int width, int height, PixelRect area) =>
        (long)area.Width * height >= (long)area.Height * width
            ? Centered(area.Width, (int)CeilingDivide((long)area.Width * height, width), area)
            : Centered((int)CeilingDivide((long)area.Height * width, height), area.Height, area);

    private static PixelRect Contain(int width, int height, PixelRect area)
    {
        var scale = Math.Min((double)area.Width / width, (double)area.Height / height);
        return Centered(Math.Clamp((int)Math.Round(width * scale), 1, area.Width),
            Math.Clamp((int)Math.Round(height * scale), 1, area.Height), area);
    }

    private static PixelRect Centered(int width, int height, PixelRect area) =>
        new(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);

    private static List<PixelRect> Tiles(int width, int height, PixelRect area)
    {
        var tiles = new List<PixelRect>();
        for (var y = 0; y < area.Height; y += height)
            for (var x = 0; x < area.Width; x += width)
            {
                if (tiles.Count == MaxTiles) return tiles;
                tiles.Add(new PixelRect(x, y, width, height));
            }
        return tiles;
    }

    private static long CeilingDivide(long value, long divisor) => (value + divisor - 1) / divisor;
}
