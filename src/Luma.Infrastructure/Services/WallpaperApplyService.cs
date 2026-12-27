using Luma.Core.Enums;
using Luma.Core.Interfaces;
using Luma.Core.Models;
using Luma.Infrastructure.Platform;
using Microsoft.Extensions.Logging;

namespace Luma.Infrastructure.Services;

/// <summary>Download-if-needed, apply through the platform adapter and record the result in the history.</summary>
public sealed class WallpaperApplyService(
    IWallpaperApplier applier,
    IDownloadService downloads,
    IDownloadLibrary library,
    IHistoryService history,
    ILumaPaths paths,
    ILogger<WallpaperApplyService> logger,
    IImageTranscoder? transcoder = null,
    IVideoWallpaperService? video = null,
    ILockScreenApplier? lockScreen = null) : IWallpaperApplyService
{
    public WallpaperApplierCapabilities Capabilities => applier.Capabilities;

    public bool CanSetLockScreen => lockScreen is { IsSupported: true };

    public async Task<ApplyResult> ApplyAsync(Wallpaper wallpaper, WallpaperFitMode fitMode, IProgress<double>? downloadProgress = null, CancellationToken cancellationToken = default)
    {
        if (!applier.Capabilities.IsSupported)
            return ApplyResult.Fail(ApplyFailureReason.UnsupportedPlatform, applier.Capabilities.Notes ?? "This platform can't change the wallpaper.");

        var (path, failure) = await GetOrDownloadAsync(wallpaper, downloadProgress, cancellationToken);
        return path is null ? failure! : await ApplyFileAsync(path, wallpaper, fitMode, cancellationToken);
    }

    public async Task<ApplyResult> ApplyFileAsync(string filePath, Wallpaper? wallpaper, WallpaperFitMode fitMode, CancellationToken cancellationToken = default)
    {
        var (effectivePath, failure) = await PrepareFileAsync(filePath, applier.Capabilities.IsSupported, forLockScreen: false, cancellationToken);
        if (effectivePath is null) return failure!;

        var result = await applier.ApplyAsync(effectivePath, fitMode, cancellationToken);
        if (!result.Success)
        {
            logger.LogWarning("Applying wallpaper failed: {Reason} - {Message}", result.Reason, result.Message);
            return result;
        }

        // A static wallpaper replaces a live one. The image is already on the desktop, so removing the video window
        // reveals it directly (no flash of the old still frame).
        if (video is not null && video.Status.State != VideoPlaybackState.Inactive)
        {
            try
            {
                await video.DeactivateAsync();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The static wallpaper was applied but the video wallpaper could not be stopped");
            }
        }

        if (wallpaper is not null)
        {
            try
            {
                await history.RecordAsync(wallpaper, filePath, fitMode, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // The wallpaper *was* applied; failing to record history must not turn that into an error.
                logger.LogError(ex, "Wallpaper applied but the history entry could not be saved");
            }
        }
        return result;
    }

    public async Task<ApplyResult> SetLockScreenAsync(Wallpaper wallpaper, IProgress<double>? downloadProgress = null, CancellationToken cancellationToken = default)
    {
        if (!CanSetLockScreen) return LockScreenUnsupported();

        var (path, failure) = await GetOrDownloadAsync(wallpaper, downloadProgress, cancellationToken);
        return path is null ? failure! : await SetLockScreenFileAsync(path, cancellationToken);
    }

    public async Task<ApplyResult> SetLockScreenFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (lockScreen is not { IsSupported: true }) return LockScreenUnsupported();

        var (effectivePath, failure) = await PrepareFileAsync(filePath, convertIfNeeded: true, forLockScreen: true, cancellationToken);
        if (effectivePath is null) return failure!;

        // No history entry and no change to a live wallpaper: both are about the desktop.
        var result = await lockScreen.ApplyAsync(effectivePath, cancellationToken);
        if (!result.Success)
            logger.LogWarning("Setting the lock screen failed: {Reason} - {Message}", result.Reason, result.Message);
        return result;
    }

    private static ApplyResult LockScreenUnsupported() =>
        ApplyResult.Fail(ApplyFailureReason.UnsupportedPlatform, "Luma can't change the lock screen picture on this system.");

    /// <summary>The wallpaper's file on disk, downloaded first when it isn't there yet. The failure is set when the path is null.</summary>
    private async Task<(string? Path, ApplyResult? Failure)> GetOrDownloadAsync(Wallpaper wallpaper, IProgress<double>? downloadProgress, CancellationToken cancellationToken)
    {
        var path = !string.IsNullOrWhiteSpace(wallpaper.LocalFilePath) && File.Exists(wallpaper.LocalFilePath)
            ? wallpaper.LocalFilePath
            : library.GetLocalPath(wallpaper.Key);
        if (path is not null) return (path, null);

        var job = downloads.Enqueue(wallpaper);
        void OnChanged(object? s, EventArgs e) => downloadProgress?.Report(job.Progress);
        job.Changed += OnChanged;
        try
        {
            using var registration = cancellationToken.Register(job.Cancel);
            var stored = await job.Completion.WaitAsync(cancellationToken);
            if (stored is not null) return (stored.FilePath, null);

            return (null, job.Status == DownloadStatus.Cancelled
                ? ApplyResult.Fail(ApplyFailureReason.Unknown, "The download was cancelled.")
                : ApplyResult.Fail(ApplyFailureReason.Unknown, job.ErrorMessage ?? "The wallpaper couldn't be downloaded."));
        }
        finally
        {
            job.Changed -= OnChanged;
        }
    }

    /// <summary>Validates the file and converts it to PNG when Windows can't use its format. The failure is set when the path is null.</summary>
    private async Task<(string? Path, ApplyResult? Failure)> PrepareFileAsync(string filePath, bool convertIfNeeded, bool forLockScreen, CancellationToken cancellationToken)
    {
        if (WallpaperPathValidator.Validate(filePath) is { } invalid) return (null, invalid);
        if (!convertIfNeeded || !OperatingSystem.IsWindows() || WallpaperPathValidator.IsNativelySupported(filePath)) return (filePath, null);

        if (transcoder is null)
        {
            return (null, ApplyResult.Fail(ApplyFailureReason.InvalidPath, forLockScreen
                ? "Windows can only use JPEG, PNG or BMP files as a lock screen picture."
                : "Windows can only use JPEG, PNG or BMP files as wallpaper."));
        }

        // Separate folders: both can run at once, and a failed conversion deletes its output, which must never be the
        // file the desktop is using.
        var converted = Path.Combine(paths.DataRoot, "Cache", forLockScreen ? "LockScreen" : "Applied", Path.GetFileNameWithoutExtension(filePath) + ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(converted)!);
        if (await transcoder.ConvertToPngAsync(filePath, converted, cancellationToken)) return (converted, null);

        return (null, ApplyResult.Fail(ApplyFailureReason.InvalidPath, forLockScreen
            ? "This image format couldn't be converted for use as a lock screen picture."
            : "This image format couldn't be converted for use as a wallpaper."));
    }
}
