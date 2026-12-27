using System.Runtime.InteropServices;
using System.Security;
using Luma.Core.Enums;
using Luma.Core.Interfaces;
using Luma.Core.Models;
using Luma.Infrastructure.Platform;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Windows.Storage;
using Windows.System.UserProfile;

namespace Luma.App.Services;

/// <summary>
/// Sets the Windows lock screen picture for the current user. It uses the older LockScreen API because the newer
/// UserProfilePersonalizationSettings needs a packaged app. Windows keeps its own copy of the image.
/// </summary>
public sealed class WindowsLockScreenApplier(ILogger<WindowsLockScreenApplier> logger) : ILockScreenApplier
{
    private const string PolicyKeyPath = @"SOFTWARE\Policies\Microsoft\Windows\Personalization";
    private const string CspKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\PersonalizationCSP";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public bool IsSupported => true;

    public async Task<ApplyResult> ApplyAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (WallpaperPathValidator.Validate(filePath) is { } invalid) return invalid;
        if (!WallpaperPathValidator.IsNativelySupported(filePath))
            return ApplyResult.Fail(ApplyFailureReason.InvalidPath, "Windows can only use JPEG, PNG or BMP files as a lock screen picture.");

        var work = Task.Run(() => ApplyCoreAsync(filePath, cancellationToken), cancellationToken);
        try
        {
            return await work.WaitAsync(Timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            ObserveAbandoned(work);
            logger.LogWarning("Windows did not finish changing the lock screen within {Timeout}", Timeout);
            return ApplyResult.Fail(ApplyFailureReason.OperatingSystemRejected, "Windows didn't respond in time. The lock screen may still change in a moment.");
        }
        catch (OperationCanceledException)
        {
            ObserveAbandoned(work);
            throw;
        }
    }

    /// <summary>
    /// Whether an administrator controls the lock screen picture (Group Policy or MDM). Windows then ignores the change
    /// without reporting an error. Null means the value isn't set.
    /// </summary>
    public static bool IsManagedByPolicy(int? noChangingLockScreen, string? policyImage, string? cspImagePath) =>
        noChangingLockScreen == 1 || !string.IsNullOrWhiteSpace(policyImage) || !string.IsNullOrWhiteSpace(cspImagePath);

    private async Task<ApplyResult> ApplyCoreAsync(string filePath, CancellationToken cancellationToken)
    {
        try
        {
            var managed = IsManagedByPolicy(
                ReadMachineValue(PolicyKeyPath, "NoChangingLockScreen") as int?,
                ReadMachineValue(PolicyKeyPath, "LockScreenImage") as string,
                ReadMachineValue(CspKeyPath, "LockScreenImagePath") as string);
            if (managed)
                return ApplyResult.Fail(ApplyFailureReason.OperatingSystemRejected, "Your organization manages the lock screen picture, so Luma can't change it.");

            // StorageFile only accepts normalized paths with backslashes.
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(filePath)).AsTask(cancellationToken);
            await LockScreen.SetImageFileAsync(file).AsTask(cancellationToken);
            return ApplyResult.Ok();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            logger.LogWarning(ex, "The lock screen image disappeared: {Path}", filePath);
            return ApplyResult.Fail(ApplyFailureReason.FileNotFound, "The wallpaper file no longer exists. It may have been moved or deleted.");
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogError(ex, "Access denied while changing the lock screen");
            return ApplyResult.Fail(ApplyFailureReason.OperatingSystemRejected, "Luma isn't allowed to change the lock screen picture.");
        }
        catch (IOException ex)
        {
            logger.LogError(ex, "The lock screen image could not be read: {Path}", filePath);
            return ApplyResult.Fail(ApplyFailureReason.OperatingSystemRejected, "The wallpaper file couldn't be read. It may be in use by another app.");
        }
        catch (ArgumentException ex)
        {
            logger.LogError(ex, "Windows did not accept the lock screen image: {Path}", filePath);
            return ApplyResult.Fail(ApplyFailureReason.InvalidPath, "Windows couldn't use that file as a lock screen picture.");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogError(ex, "Windows rejected the lock screen image");
            return ApplyResult.Fail(ApplyFailureReason.OperatingSystemRejected, "Windows rejected the lock screen picture.");
        }
    }

    /// <summary>Read-only. A value that can't be read counts as not set.</summary>
    private object? ReadMachineValue(string keyPath, string valueName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(keyPath);
            return key?.GetValue(valueName);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            logger.LogDebug(ex, "Could not read the lock screen policy {Name}", valueName);
            return null;
        }
    }

    /// <summary>Nobody awaits the task any more, so a late failure is logged instead of surfacing as an unobserved exception.</summary>
    private void ObserveAbandoned(Task work) =>
        _ = work.ContinueWith(t => logger.LogWarning(t.Exception, "The lock screen change failed after Luma stopped waiting for it"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
}
