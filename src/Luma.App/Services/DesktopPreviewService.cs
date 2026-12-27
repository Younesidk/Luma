using Luma.App.ViewModels;
using Luma.App.Views;
using Luma.Core.Enums;
using Luma.Core.Interfaces;
using Luma.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;

namespace Luma.App.Services;

/// <summary>
/// Opens the full-screen "Preview as wallpaper" window, at most one at a time and only while the main window exists.
/// The window owns its view model and disposes it when it closes. UI thread only.
/// </summary>
public sealed class DesktopPreviewService(IImageLoader images, IDownloadLibrary library, ISettingsService settings,
    ILogger<DesktopPreviewViewModel> viewModelLogger, ILogger<DesktopPreviewService> logger) : IDesktopPreviewService
{
    private Window? _owner;
    private DesktopPreviewWindow? _window;
    private string? _key;

    /// <summary>The main window. Changing it (null when it closes) closes an open preview, which must not outlive its owner.</summary>
    public Window? Owner
    {
        get => _owner;
        set
        {
            if (ReferenceEquals(_owner, value)) return;
            Close();
            _owner = value;
        }
    }

    public void Show(Wallpaper wallpaper, string? thumbnailSource, WallpaperFitMode? fitMode = null)
    {
        if (_owner is not { } owner) return;
        if (_window is not null && _key == wallpaper.Key) return; // double click
        Close();

        var viewModel = new DesktopPreviewViewModel(wallpaper, thumbnailSource, fitMode ?? settings.Current.DefaultFitMode,
            images, library, viewModelLogger);
        try
        {
            var window = new DesktopPreviewWindow(viewModel, owner);
            window.Closed += OnWindowClosed;
            _window = window;
            _key = wallpaper.Key;
            window.ShowFullScreen();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The desktop preview could not be opened for {Key}", wallpaper.Key);
            Close();
            viewModel.Dispose(); // the window may not have got far enough to do it
        }
    }

    public void Close()
    {
        if (_window is not { } window) return;
        Forget(window);
        try
        {
            window.Close();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The desktop preview did not close cleanly");
        }
    }

    /// <summary>The window closed itself (click, Esc or losing focus).</summary>
    private void OnWindowClosed(object sender, WindowEventArgs e)
    {
        if (sender is DesktopPreviewWindow window) Forget(window);
    }

    private void Forget(DesktopPreviewWindow window)
    {
        window.Closed -= OnWindowClosed;
        if (!ReferenceEquals(_window, window)) return;
        _window = null;
        _key = null;
    }
}
