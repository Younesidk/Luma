using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Luma.App.ViewModels;
using Luma.Core.Models;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using VirtualKey = Windows.System.VirtualKey; // the whole namespace would clash with Microsoft.UI.Dispatching

namespace Luma.App.Views;

/// <summary>
/// Borderless full-screen window that shows a wallpaper as if it were set on the desktop ("Preview as wallpaper"). A click,
/// Esc or switching to another window closes it. It owns its view model and disposes it however it closes.
/// </summary>
public sealed partial class DesktopPreviewWindow : Window
{
    private static readonly TimeSpan FadeInDuration = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan FadeOutDuration = TimeSpan.FromMilliseconds(130);
    private static readonly TimeSpan HintHold = TimeSpan.FromMilliseconds(1650); // 1.5 s once the window has faded in
    private static readonly TimeSpan LoadingDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>How long after opening Luma's own window may take the focus back without that closing the preview.</summary>
    private static readonly TimeSpan ReclaimPeriod = TimeSpan.FromMilliseconds(400);

    private readonly DesktopPreviewViewModel _viewModel;
    private readonly Window _owner;
    private readonly nint _hwnd;
    private readonly bool _animate;
    private readonly TimeSpan _doubleClickTime;
    private readonly DispatcherQueueTimer _fadeTimer;
    private readonly DispatcherQueueTimer _hintTimer;
    private readonly DispatcherQueueTimer _loadingTimer;

    private long _shownAt;
    private uint? _pressedPointer;
    private bool _shown;
    private bool _isActive;
    private bool _reclaimed;
    private bool _dismissing;
    private bool _finishing;
    private bool _closed;
    private bool _ownerClosed;

    private byte _alpha = byte.MaxValue;
    private byte _fadeFrom;
    private byte _fadeTo;
    private long _fadeStart;
    private TimeSpan _fadeDuration;
    private Action? _fadeCompleted;

    internal DesktopPreviewWindow(DesktopPreviewViewModel viewModel, Window owner)
    {
        _viewModel = viewModel;
        _owner = owner;
        InitializeComponent();
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        var settings = new UISettings();
        _animate = settings.AnimationsEnabled;
        _doubleClickTime = TimeSpan.FromMilliseconds(settings.DoubleClickTime);
        if (!_animate)
        {
            ImageLayer.OpacityTransition = null;
            HintPill.OpacityTransition = null;
        }

        _fadeTimer = DispatcherQueue.CreateTimer();
        _fadeTimer.Interval = TimeSpan.FromMilliseconds(8);
        _fadeTimer.Tick += OnFadeTick;
        _hintTimer = DispatcherQueue.CreateTimer();
        _hintTimer.Interval = HintHold;
        _hintTimer.IsRepeating = false;
        _hintTimer.Tick += OnHintTick;
        _loadingTimer = DispatcherQueue.CreateTimer();
        _loadingTimer.Interval = LoadingDelay;
        _loadingTimer.IsRepeating = false;
        _loadingTimer.Tick += OnLoadingTick;

        // Fit and Center leave part of the screen to the desktop's own colour.
        var color = GetSysColor(ColorDesktop);
        Desktop.Background = new SolidColorBrush(ColorHelper.FromArgb(byte.MaxValue, (byte)color, (byte)(color >> 8), (byte)(color >> 16)));

        Root.Loaded += OnRootLoaded;
        Root.SizeChanged += OnRootSizeChanged;
        Root.KeyDown += OnKeyDown;
        Root.PointerPressed += OnPointerPressed;
        Root.PointerReleased += OnPointerReleased;
        Root.PointerCanceled += OnPointerCanceled;
        _viewModel.PropertyChanged += OnViewModelChanged;
        _owner.Closed += OnOwnerClosed;
        AppWindow.Closing += OnAppWindowClosing;
        Activated += OnActivated;
        Closed += OnClosed;
    }

    /// <summary>Covers the owner's monitor (taskbar included) and starts loading the wallpaper.</summary>
    internal void ShowFullScreen()
    {
        if (_shown || _closed) return;
        _shown = true;
        _shownAt = Stopwatch.GetTimestamp();

        // Luma fades the window itself; the system's open/close animation would show on top of that.
        var disabled = 1;
        _ = DwmSetWindowAttribute(_hwnd, DwmwaTransitionsForceDisabled, ref disabled, sizeof(int));
        if (_animate) SetAlpha(0);

        // ExtendsContentIntoTitleBar stays off: the full-screen presenter already removes the title bar, and extending into
        // it would turn the top strip into a drag region that swallows clicks.
        var bounds = DisplayArea.GetFromWindowId(_owner.AppWindow.Id, DisplayAreaFallback.Nearest).OuterBounds;
        AppWindow.MoveAndResize(bounds);
        AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        HideFromSwitchers();
        SetTopmost(true);
        if (_animate) SetAlpha(0); // changing the presenter rewrites window styles

        UpdateImages();
        UpdateStatus();
        UpdateLoading();
        _ = _viewModel.LoadAsync(new PixelRect(bounds.X, bounds.Y, bounds.Width, bounds.Height), VirtualScreen());
        Activate();
        _shownAt = Stopwatch.GetTimestamp(); // creating the first frame can take a while; count from when it is up
    }

    /// <summary>
    /// Fades out and closes. The window keeps covering the screen and swallowing input until it is gone. Luma gets the focus
    /// back only if the preview still has it by then.
    /// </summary>
    internal void Dismiss()
    {
        if (_dismissing || _closed) return;
        _dismissing = true;
        if (_animate && _shown) StartFade(0, FadeOutDuration, FinishDismiss);
        // Not inline: this may be running inside one of the window's own input events.
        else DispatcherQueue.TryEnqueue(FinishDismiss);
    }

    private void FinishDismiss()
    {
        if (_closed || _finishing) return;
        _finishing = true;
        // Hand the focus over while this window still exists, or Windows picks the next window and another app may flash up.
        if (_isActive && !_ownerClosed) _owner.Activate();
        if (!_closed) Close();
    }

    // ------------------------------------------------------------------ Window events

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_closed) return;
        Root.Focus(FocusState.Programmatic);
        _hintTimer.Start();
        if (_animate && !_dismissing) StartFade(byte.MaxValue, FadeInDuration, RemoveLayeredStyle);
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (_closed || _finishing) return;
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            // Activated again while already fading out because of a switch: the focus belongs to the other window.
            if (_dismissing) return;
            _isActive = true;
            Root.Focus(FocusState.Programmatic);
            return;
        }

        if (!_isActive) return;
        _isActive = false;
        if (!_dismissing && !_reclaimed && Stopwatch.GetElapsedTime(_shownAt) < ReclaimPeriod)
        {
            // Opened from a context menu: the closing menu can move the focus back to Luma's window just after we took it.
            // Look again once the switch is complete.
            _reclaimed = true;
            if (DispatcherQueue.TryEnqueue(ReclaimOrDismiss)) return;
        }
        SetTopmost(false);
        Dismiss();
    }

    private void ReclaimOrDismiss()
    {
        if (_closed || _dismissing || _isActive) return;
        if (!_ownerClosed && GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(_owner))
        {
            Activate();
            return;
        }
        SetTopmost(false);
        Dismiss();
    }

    /// <summary>Alt+F4 (a plain <see cref="Window.Close"/> does not come through here): leave the same way as Esc.</summary>
    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_finishing) return;
        args.Cancel = true;
        Dismiss();
    }

    private void OnOwnerClosed(object sender, WindowEventArgs args) => _ownerClosed = true;

    private void OnClosed(object sender, WindowEventArgs args)
    {
        if (_closed) return;
        _closed = true;

        _fadeTimer.Stop();
        _fadeTimer.Tick -= OnFadeTick;
        _fadeCompleted = null;
        _hintTimer.Stop();
        _hintTimer.Tick -= OnHintTick;
        _loadingTimer.Stop();
        _loadingTimer.Tick -= OnLoadingTick;

        Closed -= OnClosed;
        Activated -= OnActivated;
        AppWindow.Closing -= OnAppWindowClosing;
        _owner.Closed -= OnOwnerClosed;
        _viewModel.PropertyChanged -= OnViewModelChanged;
        Root.Loaded -= OnRootLoaded;
        Root.SizeChanged -= OnRootSizeChanged;
        Root.KeyDown -= OnKeyDown;
        Root.PointerPressed -= OnPointerPressed;
        Root.PointerReleased -= OnPointerReleased;
        Root.PointerCanceled -= OnPointerCanceled;

        // Detach the images before the view model frees them: XAML fails fast on a displayed source that gets closed.
        LoadingRing.IsActive = false;
        Clear(ImageLayer);
        Clear(PlaceholderLayer);
        Content = null;
        _viewModel.Dispose();
    }

    // ------------------------------------------------------------------ Input

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        e.Handled = true;
        if (!e.KeyStatus.WasKeyDown) Dismiss();
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        // The second half of a double click on the button that opened the preview must not close it again.
        if (Stopwatch.GetElapsedTime(_shownAt) < _doubleClickTime) return;
        _pressedPointer = e.Pointer.PointerId;
    }

    /// <summary>Closes on release, so the rest of the click can't land on whatever is underneath.</summary>
    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        if (_pressedPointer != e.Pointer.PointerId) return;
        _pressedPointer = null;
        Dismiss();
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e) => _pressedPointer = null;

    // ------------------------------------------------------------------ Content

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        switch (e.PropertyName)
        {
            case nameof(DesktopPreviewViewModel.Placement):
            case nameof(DesktopPreviewViewModel.Placeholder):
            case nameof(DesktopPreviewViewModel.Image):
                UpdateImages();
                break;
            case nameof(DesktopPreviewViewModel.IsLoading):
                UpdateLoading();
                break;
            case nameof(DesktopPreviewViewModel.StatusText):
                UpdateStatus();
                break;
        }
    }

    private void UpdateImages()
    {
        Arrange(PlaceholderLayer, _viewModel.Placeholder);
        Arrange(ImageLayer, _viewModel.Image);
        ImageLayer.Opacity = _viewModel.Image is null ? 0 : 1; // fades in over the placeholder
    }

    /// <summary>The scale of the screen is only certain once the window is on it, so place the images again then.</summary>
    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_closed) UpdateImages();
    }

    private void Arrange(Canvas layer, ImageSource? source)
    {
        Clear(layer);
        if (source is null) return;
        var dpi = GetDpiForWindow(_hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        foreach (var rect in _viewModel.Placement)
        {
            var (width, height) = (rect.Width / scale, rect.Height / scale);
            // Centered, not the default Stretch: a thumbnail of another shape is only cropped evenly on both sides when centered.
            var image = _viewModel.IsStretched
                ? new Image { Source = source, Stretch = Stretch.Fill }
                : new Image { Source = source, Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var frame = new Grid { Width = width, Height = height, Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) } };
            frame.Children.Add(image);
            Canvas.SetLeft(frame, rect.X / scale);
            Canvas.SetTop(frame, rect.Y / scale);
            layer.Children.Add(frame);
        }
    }

    private static void Clear(Canvas layer)
    {
        foreach (var frame in layer.Children.OfType<Grid>())
            foreach (var image in frame.Children.OfType<Image>())
                image.Source = null;
        layer.Children.Clear();
    }

    private void UpdateStatus()
    {
        StatusLabel.Text = _viewModel.StatusText ?? "";
        StatusPill.Visibility = BindHelpers.VisibleIfNotEmpty(_viewModel.StatusText);
    }

    /// <summary>The loading note appears only after a short delay, so it never flashes for a fast load.</summary>
    private void UpdateLoading()
    {
        _loadingTimer.Stop();
        if (_viewModel.IsLoading) _loadingTimer.Start();
        else ShowLoading(false);
    }

    private void OnLoadingTick(DispatcherQueueTimer sender, object args)
    {
        if (!_closed && _viewModel.IsLoading) ShowLoading(true);
    }

    private void ShowLoading(bool visible)
    {
        LoadingPill.Visibility = BindHelpers.Visible(visible);
        LoadingRing.IsActive = visible;
    }

    private void OnHintTick(DispatcherQueueTimer sender, object args)
    {
        if (!_closed) HintPill.Opacity = 0;
    }

    // ------------------------------------------------------------------ Window fade

    // A WinUI window is opaque, so fading its content would fade from black. Instead the whole window is made a layered
    // window for the duration of the fade.

    private void StartFade(byte to, TimeSpan duration, Action completed)
    {
        _fadeFrom = _alpha;
        _fadeTo = to;
        _fadeDuration = duration;
        _fadeCompleted = completed;
        _fadeStart = Stopwatch.GetTimestamp();
        _fadeTimer.Start();
    }

    private void OnFadeTick(DispatcherQueueTimer sender, object args)
    {
        if (_closed) return;
        var progress = Math.Clamp(Stopwatch.GetElapsedTime(_fadeStart) / _fadeDuration, 0, 1);
        var eased = 1 - Math.Pow(1 - progress, 2);
        SetAlpha((byte)Math.Round(_fadeFrom + (_fadeTo - _fadeFrom) * eased));
        if (progress < 1) return;

        _fadeTimer.Stop();
        var completed = _fadeCompleted;
        _fadeCompleted = null;
        completed?.Invoke();
    }

    private void SetAlpha(byte alpha)
    {
        _alpha = alpha;
        var style = GetWindowLongPtr(_hwnd, GwlExStyle);
        if ((style & WsExLayered) == 0) SetWindowLongPtr(_hwnd, GwlExStyle, style | WsExLayered);
        SetLayeredWindowAttributes(_hwnd, 0, alpha, LwaAlpha);
    }

    private void RemoveLayeredStyle() =>
        SetWindowLongPtr(_hwnd, GwlExStyle, GetWindowLongPtr(_hwnd, GwlExStyle) & ~WsExLayered);

    // ------------------------------------------------------------------ Win32

    private void HideFromSwitchers()
    {
        try
        {
            AppWindow.IsShownInSwitchers = false;
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException)
        {
            // Needs a running Explorer; without one there is no taskbar or switcher to hide from.
        }
    }

    /// <summary>Topmost only while the preview is in use: it guarantees the taskbar is covered, but must not cover other apps.</summary>
    private void SetTopmost(bool topmost) =>
        SetWindowPos(_hwnd, topmost ? HwndTopmost : HwndNoTopmost, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);

    /// <summary>The area of all screens together, in physical pixels.</summary>
    private static PixelRect VirtualScreen() =>
        new(GetSystemMetrics(SmXVirtualScreen), GetSystemMetrics(SmYVirtualScreen), GetSystemMetrics(SmCxVirtualScreen), GetSystemMetrics(SmCyVirtualScreen));

    private const int ColorDesktop = 1;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const int GwlExStyle = -20;
    private const nint WsExLayered = 0x00080000;
    private const uint LwaAlpha = 0x2;
    private const uint DwmwaTransitionsForceDisabled = 3;
    private const nint HwndTopmost = -1;
    private const nint HwndNoTopmost = -2;
    private const uint SwpNoSize = 0x1;
    private const uint SwpNoMove = 0x2;
    private const uint SwpNoActivate = 0x10;

    // The LongPtr variants only exist in 64-bit Windows; Luma ships x64 only.
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern uint GetSysColor(int index);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, uint attribute, ref int value, int size);
}
