using System;
using Avalonia;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Lumio.Camera;
using Lumio.Core.Camera;
using Lumio.Core.Localization;
using Lumio.Core.Session;
using Lumio.Core.Settings;
using Lumio.Core.Storage;
using Lumio.Core.Updates;
using Lumio.Imaging;
using Lumio.Printing;
using SkiaSharp;

namespace Lumio.App.Avalonia.Views;

public partial class MainView : UserControl
{
    private readonly SettingsService _settingsService;
    private readonly EventStorage _storage;
    private readonly CameraManager _cameraManager;
    private readonly FrameStore _frameStore;
    private string? _lastRandomFrameId;
    private readonly SelphyPrintService _printService;
    private readonly PrintQuotaService _printQuota;
    private readonly PrinterAvailabilityTracker _printerAvailability = new();
    private readonly CollageRenderer _renderer = new();
    private UiTimer? _printerStatusTimer;
    private int _isCheckingPrinterStatus;
    private bool _showingPrinterStatusFeedback;
    private bool _isGalleryPrinting;

    private readonly DateTime _startedAt = DateTime.UtcNow;
    private AdminTapPolicy _adminTapPolicy;
    private DateTime _lastInteractionUtc = DateTime.UtcNow;
    private UiTimer? _idleTimer;
    private UiTimer? _screensaverHaloTimer;
    private UiTimer? _processingSpinTimer;
    private double _processingSpinAngle;
    private long _screensaverAnimationStart;
    private int _selectedCopies = 1;
    private bool _reviewCanPrint;
    private bool _isReviewPrinting;
    private bool _adminOpen;

    private ICameraService? _activeCamera;
    private BoothMode _activeMode = BoothMode.SinglePhoto;
    private BoothTemplate _activeTemplate;

    private byte[]? _currentReviewJpeg;
    private int _reviewRemainingSeconds;
    private UiTimer? _reviewTimer;
    private AdminPinDialog? _activePinDialog;
    private int _galleryCurrentIndex;
    private List<string> _galleryFiles = [];
    private GalleryMediaPlayer? _galleryPlayer;

    // Resilient Auto-Reconnect
    private readonly object _reconnectLock = new();
    private CancellationTokenSource? _reconnectCts;
    private bool _isReconnecting;
    private DateTime _lastFrameTime = DateTime.MinValue;
    private UiTimer? _watchdogTimer;
    private int _noFrameReconnects;
    private const int MaxNoFrameReconnects = 3;
    private UiTimer? _bulbTimer;
    private int _isRenderingFrame = 0;
    private long _lastFrameRenderTicks = 0;

    public MainView()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, OnModalOverlayPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        _galleryPlayer = new GalleryMediaPlayer(GalleryMainImage, GalleryVideoHost);

        var timeProvider = TimeProvider.System;
        var settingsStore = new SettingsStore();
        _settingsService = new SettingsService(settingsStore);
        _storage = new EventStorage(_settingsService, timeProvider);
        _cameraManager = new CameraManager();
        _frameStore = new FrameStore();
        _printService = new SelphyPrintService();
        _printQuota = new PrintQuotaService();
        _adminTapPolicy = new AdminTapPolicy(_startedAt);

        _activeTemplate = BuiltInTemplates.CreateForMode(BoothMode.SinglePhoto);

    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SetupEdgeToEdge();
        AddHandler(PointerPressedEvent, OnUserActivity, global::Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnUserActivity, global::Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnUserActivity, global::Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        ResetIdleTimer();
        StartIdleWatcher();
        Focus();
        InitializeBooth();
    }

    protected override async void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        await TeardownBoothAsync();
    }

    public void ShowModal(Control content)
    {
        // Remember the dialog's designed size so it can shrink on small screens and grow back on rotation
        _modalDesignWidth = content.Width;
        _modalDesignMaxHeight = content.MaxHeight;
        ModalOverlayContent.Content = content;
        _activePinDialog = content as AdminPinDialog;
        ModalOverlayGrid.IsVisible = true;
        FitModalToScreen();
    }

    private void OnModalOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_activePinDialog is null || !ModalOverlayGrid.IsVisible)
            return;

        var position = e.GetPosition(ModalOverlayContent);
        var inside = position.X >= 0 && position.Y >= 0
                     && position.X <= ModalOverlayContent.Bounds.Width
                     && position.Y <= ModalOverlayContent.Bounds.Height;
        if (inside)
            return;

        _activePinDialog.Cancel();
        e.Handled = true;
    }

    private double _modalDesignWidth = double.NaN;
    private double _modalDesignMaxHeight = double.PositiveInfinity;
    private bool? _isPortraitLayout;

    private void FitModalToScreen()
    {
        if (ModalOverlayContent.Content is not Control content || Bounds.Width <= 0)
            return;

        var availableWidth = Math.Max(200, Bounds.Width - 24);
        var availableHeight = Math.Max(200, Bounds.Height - 24);
        if (!double.IsNaN(_modalDesignWidth))
            content.Width = Math.Min(_modalDesignWidth, availableWidth);
        // Dialogs with their own scrolling (admin menu) are capped to the screen; the others scroll as a whole
        if (!double.IsPositiveInfinity(_modalDesignMaxHeight))
            content.MaxHeight = Math.Min(_modalDesignMaxHeight, availableHeight);
    }

    // ==================== EDGE TO EDGE ====================

    /// <summary>Space taken by the camera cutout / system bars (Android); zero on desktops.</summary>
    private Thickness _safeArea;

    /// <summary>
    /// Backgrounds and live view reach into the camera cutout area (instead of a black bar there),
    /// while buttons and texts are kept out of it.
    /// </summary>
    private void SetupEdgeToEdge()
    {
        // Avalonia would otherwise pad the whole view, leaving a bare strip around the cutout
        TopLevel.SetAutoSafeAreaPadding(this, false);
        if (TopLevel.GetTopLevel(this)?.InsetsManager is not { } insets)
            return;

        insets.DisplayEdgeToEdgePreference = true;
        insets.SafeAreaChanged += (_, e) => ApplySafeArea(e.SafeAreaPadding);
        ApplySafeArea(insets.SafeAreaPadding);
    }

    private void ApplySafeArea(Thickness safe)
    {
        _safeArea = safe;
        TopBarGrid.Margin = new Thickness(24 + safe.Left, 20 + safe.Top, 24 + safe.Right, 0);
        UpdateBanner.Margin = new Thickness(16 + safe.Left, 84 + safe.Top, 16 + safe.Right, 0);
        UpdateIdleLayout();
        CornerGalleryBorder.Margin = new Thickness(24 + safe.Left, 0, 0, 20 + safe.Bottom);
        GalleryHeaderGrid.Margin = new Thickness(28 + safe.Left, 20 + safe.Top, 28 + safe.Right, 20);
        GalleryFooterBorder.Padding = new Thickness(28 + safe.Left, 16, 28 + safe.Right, 16 + safe.Bottom);

        // Review layout depends on the orientation: lay it out again with the new insets
        _isPortraitLayout = null;
        if (Bounds.Width > 0)
            ApplyOrientationLayout(Bounds.Size);
    }

    /// <summary>
    /// Start screen: centered block in landscape. In portrait the title and mode buttons move to the top and the
    /// start button to the bottom, so the camera picture in the middle is not covered by buttons.
    /// </summary>
    private void UpdateIdleLayout()
    {
        var portrait = _isPortraitLayout == true;
        IdleLayoutGrid.RowDefinitions = portrait ? new RowDefinitions("Auto,*,Auto") : new RowDefinitions("Auto,20,Auto");
        IdleLayoutGrid.VerticalAlignment = portrait
            ? global::Avalonia.Layout.VerticalAlignment.Stretch
            : global::Avalonia.Layout.VerticalAlignment.Center;
        // Portrait: below the status bar, above the gallery thumbnail in the bottom left corner
        IdleLayoutGrid.Margin = portrait
            ? new Thickness(0, 88 + _safeArea.Top, 0, 120 + _safeArea.Bottom)
            : new Thickness(0);
    }

    private Thickness WithSafeArea(Thickness margin, bool top = true) => new(
        margin.Left + _safeArea.Left,
        margin.Top + (top ? _safeArea.Top : 0),
        margin.Right + _safeArea.Right,
        margin.Bottom + _safeArea.Bottom);

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ApplyOrientationLayout(e.NewSize);
        UpdateBackdrop(e.NewSize);
        FitModalToScreen();
    }

    /// <summary>
    /// Rearranges the kiosk UI for portrait screens (phones/tablets held upright, portrait monitors)
    /// and back to the original landscape layout.
    /// </summary>
    private void ApplyOrientationLayout(Size size)
    {
        var portrait = size.Height > size.Width;
        var width = size.Width;

        // Size-dependent limits
        StartSubtitleText.MaxWidth = Math.Max(200, width - 48);
        EventTitleBorder.MaxWidth = Math.Max(160, width - 48);
        EventTitleText.MaxWidth = Math.Max(120, width - 180);
        EventTitleText.FontSize = portrait ? 32 : 44;
        CameraStatusText.MaxWidth = Math.Max(100, width - 230);
        var previewWidth = Math.Min(480, width - 48);
        SeriesPreviewBorder.Width = previewWidth;
        SeriesPreviewBorder.Height = previewWidth * 2 / 3;

        if (_isPortraitLayout == portrait)
            return;
        _isPortraitLayout = portrait;

        UpdateIdleLayout();

        // Mode buttons: one row in landscape, 2 equal columns x 3 rows in portrait
        Button[] modeButtons = [ModeSingleButton, ModeStripButton, ModeGifButton, ModeBoomerangButton, ModeVideoButton];
        ModeSelectorGrid.HorizontalAlignment = portrait ? global::Avalonia.Layout.HorizontalAlignment.Stretch : global::Avalonia.Layout.HorizontalAlignment.Center;
        ModeSelectorGrid.MaxWidth = portrait ? 520 : double.PositiveInfinity;
        var columns = portrait ? 2 : modeButtons.Length;
        ModeSelectorGrid.ColumnDefinitions.Clear();
        ModeSelectorGrid.RowDefinitions.Clear();
        for (var c = 0; c < columns; c++)
            ModeSelectorGrid.ColumnDefinitions.Add(new ColumnDefinition(portrait ? GridLength.Star : GridLength.Auto));
        for (var r = 0; r < (modeButtons.Length + columns - 1) / columns; r++)
            ModeSelectorGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (var i = 0; i < modeButtons.Length; i++)
        {
            PlaceInGrid(modeButtons[i], row: i / columns, column: i % columns);
            modeButtons[i].HorizontalAlignment = portrait ? global::Avalonia.Layout.HorizontalAlignment.Stretch : global::Avalonia.Layout.HorizontalAlignment.Left;
            modeButtons[i].HorizontalContentAlignment = global::Avalonia.Layout.HorizontalAlignment.Center;
            modeButtons[i].FontSize = portrait ? 14 : 15;
            modeButtons[i].Padding = portrait ? new Thickness(10, 11) : new Thickness(18, 12);
        }

        // Start button: imposing and comfortable to tap on touchscreens
        StartCaptureButton.Height = portrait ? 76 : 88;
        StartCaptureButton.MinWidth = portrait ? 280 : 420;
        StartCaptureButton.CornerRadius = new CornerRadius(4);
        StartCaptureButton.Padding = portrait ? new Thickness(28, 0) : new Thickness(48, 0);
        StartButtonLabel.FontSize = portrait ? 22 : 26;
        StopRecordingLabel.FontSize = portrait ? 16 : 18;

        // Review bar: one row in landscape; status on top and both buttons side by side below in portrait
        ReviewActionsGrid.ColumnDefinitions.Clear();
        ReviewActionsGrid.RowDefinitions.Clear();
        if (portrait)
        {
            ReviewActionsGrid.ColumnDefinitions = new ColumnDefinitions("*,12,*");
            ReviewActionsGrid.RowDefinitions = new RowDefinitions("Auto,12,Auto,10,Auto");
            PlaceInGrid(ReviewStatusPanel, row: 0, column: 0, columnSpan: 3);
            PlaceInGrid(CopiesPanel, row: 2, column: 0);
            PlaceInGrid(PrintButton, row: 2, column: 2);
            PlaceInGrid(ReviewDoneButton, row: 4, column: 0, columnSpan: 3);
            ReviewActionsBar.Padding = WithSafeArea(new Thickness(20, 16), top: false);
        }
        else
        {
            ReviewActionsGrid.ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,12,Auto,12,Auto");
            PlaceInGrid(ReviewStatusPanel, row: 0, column: 0);
            PlaceInGrid(CopiesPanel, row: 0, column: 2);
            PlaceInGrid(PrintButton, row: 0, column: 4);
            PlaceInGrid(ReviewDoneButton, row: 0, column: 6);
            ReviewActionsBar.Padding = WithSafeArea(new Thickness(36, 20), top: false);
        }
        ReviewDoneButton.Content = L.T("Review.Back");
        UpdateReviewImageMargin();
        foreach (var button in new[] { PrintButton, ReviewDoneButton })
        {
            button.HorizontalAlignment = portrait ? global::Avalonia.Layout.HorizontalAlignment.Stretch : global::Avalonia.Layout.HorizontalAlignment.Left;
            button.HorizontalContentAlignment = global::Avalonia.Layout.HorizontalAlignment.Center;
        }

        // Live view: fill the screen in landscape; in portrait show the whole camera frame across the full width,
        // otherwise only a narrow middle strip of the (landscape) photo would be visible
        LiveViewImageControl.Stretch = portrait ? Stretch.Uniform : Stretch.UniformToFill;

        // Fullscreen gallery: no room for side margins next to the arrows in portrait
        GalleryMainImage.Margin = portrait ? new Thickness(0, 10) : new Thickness(80, 10);
        // A native video view is drawn above everything: keep the arrow buttons next to it visible
        GalleryVideoHost.Margin = portrait ? new Thickness(64, 10) : GalleryMainImage.Margin;

        // Gallery footer: file name above the buttons on narrow portrait screens
        GalleryFooterGrid.RowDefinitions = portrait ? new RowDefinitions("Auto,10,Auto") : new RowDefinitions("Auto");
        PlaceInGrid(GalleryInfoPanel, row: 0, column: 0, columnSpan: portrait ? 3 : 1);
        PlaceInGrid(GalleryDeleteButton, row: portrait ? 2 : 0, column: 1);
        PlaceInGrid(GalleryPrintButton, row: portrait ? 2 : 0, column: 2);
        GalleryFooterGrid.ColumnDefinitions = portrait ? new ColumnDefinitions("0,*,*") : new ColumnDefinitions("*,Auto,Auto");
        GalleryDeleteButton.HorizontalAlignment = GalleryPrintButton.HorizontalAlignment = portrait
            ? global::Avalonia.Layout.HorizontalAlignment.Stretch
            : global::Avalonia.Layout.HorizontalAlignment.Left;
        GalleryDeleteButton.HorizontalContentAlignment = GalleryPrintButton.HorizontalContentAlignment = global::Avalonia.Layout.HorizontalAlignment.Center;
    }

    private PixelSize _backdropPixels;
    private int _backdropGeneration;
    private string? _backdropAccentKey;

    /// <summary>
    /// Renders the party backdrop in the screen's real pixel resolution (incl. display scaling, up to 4K), so the
    /// light strings and bulbs stay crisp in fullscreen. Only re-rendered when the orientation or the active theme
    /// accents change, or the screen got noticeably bigger.
    /// </summary>
    private void UpdateBackdrop(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0)
            return;

        var (width, height) = BackdropPixels(size.Width, size.Height, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0);
        var accents = GetThemeAccents();
        var accentKey = string.Join(",", accents.Select(color => color.ToString()));
        var sameOrientation = (width > height) == (_backdropPixels.Width > _backdropPixels.Height);
        if (sameOrientation
            && accentKey == _backdropAccentKey
            && Math.Max(width, height) <= Math.Max(_backdropPixels.Width, _backdropPixels.Height) * 1.1)
            return;
        _backdropPixels = new PixelSize(width, height);
        _backdropAccentKey = accentKey;

        var generation = ++_backdropGeneration;
        _ = Task.Run(() =>
        {
            try
            {
                var (background, bulbsA, bulbsB) = PartyScene.RenderLayeredPng(width, height, accents);
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _backdropGeneration)
                        return; // a newer (e.g. larger) render is on its way
                    IdleBackdropImage.Source = LoadBitmap(background);
                    IdleBulbsAImage.Source = LoadBitmap(bulbsA);
                    IdleBulbsBImage.Source = LoadBitmap(bulbsB);
                    StartBulbAnimation();
                });
            }
            catch
            {
                // Decorative only
            }
        });
    }

    /// <summary>Pixel size for the backdrop: the physical screen size, capped at 4K on the long side.</summary>
    private static (int Width, int Height) BackdropPixels(double width, double height, double scaling)
    {
        const double MaxLongSide = 3840;
        var pixelWidth = width * Math.Max(1, scaling);
        var pixelHeight = height * Math.Max(1, scaling);
        var cap = Math.Min(1, MaxLongSide / Math.Max(pixelWidth, pixelHeight));
        return (Math.Max(16, (int)(pixelWidth * cap)), Math.Max(16, (int)(pixelHeight * cap)));
    }

    private static Bitmap LoadBitmap(byte[] png)
    {
        using var stream = new MemoryStream(png);
        return new Bitmap(stream);
    }

    /// <summary>Accent colors of the active Avalonia theme, used to tint the party garlands.</summary>
    private SKColor[] GetThemeAccents()
    {
        var colors = new List<SKColor>();
        void AddColor(Color color)
        {
            var skColor = new SKColor(color.R, color.G, color.B, color.A);
            if (colors.All(existing => existing != skColor))
                colors.Add(skColor);
        }

        foreach (var key in new[] { "AccentGradientBrush", "AccentVioletBrush", "AccentPinkBrush", "AccentBrush", "AccentOrangeBrush" })
        {
            try
            {
                switch (this.FindResource(key))
                {
                    case ISolidColorBrush solid:
                        AddColor(solid.Color);
                        break;
                    case LinearGradientBrush gradient:
                        foreach (var stop in gradient.GradientStops)
                            AddColor(stop.Color);
                        break;
                }
            }
            catch
            {
                // Optional resource: not every platform theme defines every accent key.
            }
        }

        return colors.Count > 0 ? colors.ToArray() : PartyScene.DefaultAccents.ToArray();
    }

    /// <summary>
    /// Lets the fairy lights breathe by gently fading the two bulb layers against each other. Runs at ~12 fps and
    /// only while the backdrop is actually visible (no live view), so it costs next to nothing.
    /// </summary>
    private void StartBulbAnimation()
    {
        if (_bulbTimer is not null)
            return;

        var start = Environment.TickCount64;
        _bulbTimer = new UiTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _bulbTimer.Tick += (_, _) =>
        {
            if (LiveViewImageControl.Source is not null || ReviewGrid.IsVisible || GalleryOverlayGrid.IsVisible)
                return;

            var t = (Environment.TickCount64 - start) / 1000.0;
            IdleBulbsAImage.Opacity = 0.86 + 0.14 * Math.Sin(t * 0.8);
            IdleBulbsBImage.Opacity = 0.86 + 0.14 * Math.Sin(t * 0.68 + 2.2);
        };
        _bulbTimer.Start();
    }

    private static void PlaceInGrid(Control control, int row, int column, int columnSpan = 1)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        Grid.SetColumnSpan(control, columnSpan);
    }

    public void CloseModal()
    {
        _activePinDialog = null;
        ModalOverlayContent.Content = null;
        ModalOverlayGrid.IsVisible = false;
    }

    private void InitializeBooth()
    {
        Lumio.App.Avalonia.Theming.AvaloniaThemeApplier.Apply(_settingsService.Current.ThemeId);
        UpdateLiveViewMirror();
        EventTitleText.Text = _settingsService.Current.EventName.ToUpperInvariant();
        UpdateModeButtons();
        CameraManager.OnHardwareChanged += OnHardwareChanged;
        _ = StartCameraAsync();
        StartWatchdog();
        RefreshGalleryCorner();

        UpdateChecker.UpdateAvailable += OnUpdateAvailable;
        ShowUpdateBanner(UpdateChecker.AvailableUpdate);
        UpdateChecker.StartPeriodicCheck();
        Localizer.Instance.LanguageChanged += OnLanguageChanged;
        _printQuota.Changed += OnPrintQuotaChanged;
        _printerStatusTimer = new UiTimer { Interval = TimeSpan.FromSeconds(3) };
        _printerStatusTimer.Tick += async (_, _) => await RefreshPrinterStatusAsync();
        _printerStatusTimer.Start();
    }

    private void OnPrintQuotaChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        UpdateReviewPrintControls();
        UpdateGalleryPrintVisibility();
    });

    private async Task RefreshPrinterStatusAsync(bool force = false)
    {
        if (!force && !ReviewGrid.IsVisible && !GalleryOverlayGrid.IsVisible)
            return;
        if (Interlocked.Exchange(ref _isCheckingPrinterStatus, 1) != 0)
            return;

        try
        {
            var status = await _printService.GetPrinterStatusAsync(_settingsService.Current.SelectedPrinter);
            _printerAvailability.ApplyStatus(status, DateTime.UtcNow);
            UpdateReviewPrintControls();
            UpdateGalleryPrintVisibility();
        }
        catch
        {
            // Keep the last known status when a probe fails unexpectedly.
        }
        finally
        {
            Interlocked.Exchange(ref _isCheckingPrinterStatus, 0);
        }
    }

    private bool IsPrinterAvailableNow() => _printerAvailability.CanPrint(DateTime.UtcNow);

    private string PrinterStatusMessage()
    {
        return _printerAvailability.Status.Kind switch
        {
            PrinterStatusKind.PaperOut => L.T("Print.PrinterOutOfPaper"),
            PrinterStatusKind.PaperJam => L.T("Print.PrinterPaperJam"),
            _ => L.T("Print.PrinterUnavailable"),
        };
    }

    /// <summary>XAML texts follow the language by binding; texts set in code are set again here.</summary>
    private void OnLanguageChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        UpdateModeButtons();
        RefreshGalleryCorner();
        ShowUpdateBanner(UpdateChecker.AvailableUpdate);
        if (Bounds.Size is { Width: > 0, Height: > 0 } size)
            ApplyOrientationLayout(size);
        if (_activeCamera is { Status: CameraStatus.Connected } camera)
            CameraStatusText.Text = L.F("Status.CameraReady", camera.DisplayName);
    });

    private void OnUpdateAvailable(ReleaseInfo release) => Dispatcher.UIThread.Post(() => ShowUpdateBanner(release));

    private void ShowUpdateBanner(ReleaseInfo? release)
    {
        UpdateBanner.IsVisible = release is not null && !UpdateChecker.IsDismissed(release);
        if (release is not null)
            UpdateBannerText.Text = L.F("Update.AvailableVersion", release.DisplayVersion);
    }

    private void OnDismissUpdateClick(object? sender, RoutedEventArgs e)
    {
        UpdateBanner.IsVisible = false;
        if (UpdateChecker.AvailableUpdate is { } release)
            UpdateChecker.Dismiss(release);
    }

    private void OnHardwareChanged(bool devicesChanged)
    {
        // If already connected to a healthy real camera, ignore - unless a camera was plugged in or removed,
        // because an external camera takes priority over the built-in ones
        if (!devicesChanged && _activeCamera is not null && _activeCamera.Status == CameraStatus.Connected && _cameraManager.FallbackReason is null && _settingsService.Current.CameraBackend != CameraBackend.Simulated)
        {
            return;
        }

        if (devicesChanged)
        {
            _cameraManager.Invalidate();
        }

        Dispatcher.UIThread.Post(() =>
        {
            _noFrameReconnects = 0;
            TriggerAutoReconnect(L.T("Reconnect.HardwareChanged"), cameraSwitch: devicesChanged);
        });
    }

    private async Task<bool> StartCameraAsync(bool isReconnect = false)
    {
        try
        {
            if (_activeCamera is not null)
            {
                _activeCamera.FrameReady -= OnCameraFrameReady;
                _activeCamera.StatusChanged -= OnCameraStatusChanged;
                try
                {
                    await _activeCamera.StopLiveViewAsync();
                }
                catch { }
            }

            Dispatcher.UIThread.Post(() =>
            {
                CameraStatusText.Text = isReconnect ? L.T("Status.Connecting") : L.T("Status.Initializing");
            });

            // Perform camera discovery and connection in background thread so UI stays 100% fluid
            var camera = await Task.Run(() => _cameraManager.GetCameraAsync(_settingsService.Current));
            _activeCamera = camera;
            _activeCamera.FrameReady += OnCameraFrameReady;
            _activeCamera.StatusChanged += OnCameraStatusChanged;

            if (LiveViewNeeded)
            {
                await Task.Run(() => _activeCamera.StartLiveViewAsync());
            }
            else
            {
                // Battery saver: camera stays connected but idle until the next countdown
                await Task.Run(() => _activeCamera.StopLiveViewAsync());
                Dispatcher.UIThread.Post(() => LiveViewImageControl.Source = null);
            }
            _lastFrameTime = DateTime.UtcNow;

            Dispatcher.UIThread.Post(() =>
            {
                CameraStatusText.Text = L.F("Status.CameraReady", _activeCamera.DisplayName);
            });

            return _activeCamera.Status == CameraStatus.Connected && _cameraManager.FallbackReason is null;
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                CameraStatusText.Text = isReconnect ? L.T("Status.Disconnected") : L.F("Status.CameraError", ex.Message);
            });
            return false;
        }
    }

    private void StartWatchdog()
    {
        _watchdogTimer?.Stop();
        _watchdogTimer = new UiTimer { Interval = TimeSpan.FromSeconds(5) };
        _watchdogTimer.Tick += (s, e) =>
        {
            if (!_isReconnecting && LiveViewNeeded)
            {
                // Only monitor if a REAL camera is currently connected and supposed to be sending frames
                // Never poll or loop when in simulated fallback mode. Hardware change events handle reconnect!
                if (_activeCamera is not null &&
                    _activeCamera.Status == CameraStatus.Connected &&
                    _cameraManager.FallbackReason is null &&
                    _settingsService.Current.CameraBackend != CameraBackend.Simulated)
                {
                    if (_lastFrameTime != DateTime.MinValue && (DateTime.UtcNow - _lastFrameTime) > TimeSpan.FromSeconds(6))
                    {
                        // A camera that is connected but never delivers a picture is not reconnected forever
                        if (++_noFrameReconnects <= MaxNoFrameReconnects)
                            TriggerAutoReconnect(L.T("Reconnect.NoFrames"));
                        else
                            CameraStatusText.Text = L.F("Status.NoFrames", _activeCamera.DisplayName);
                    }
                }
            }
        };
        _watchdogTimer.Start();
    }

    // A camera switch (device plugged in/out) must not be ended by frames of the still running old camera,
    // and a switch requested during a running reconnect is repeated afterwards instead of being dropped.
    private bool _reconnectIsCameraSwitch;
    private bool _cameraSwitchPending;

    private void TriggerAutoReconnect(string reason, bool cameraSwitch = false)
    {
        lock (_reconnectLock)
        {
            if (_isReconnecting)
            {
                _cameraSwitchPending |= cameraSwitch;
                return;
            }

            _isReconnecting = true;
            _reconnectIsCameraSwitch = cameraSwitch;
            _reconnectCts?.Cancel();
            _reconnectCts = new CancellationTokenSource();
        }

        var token = _reconnectCts.Token;
        Dispatcher.UIThread.Post(() =>
        {
            CameraStatusText.Text = L.T("Status.Connecting");
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1000, token);
                int attempts = 0;
                while (!token.IsCancellationRequested && attempts++ < 2)
                {
                    bool reconnected = await StartCameraAsync(isReconnect: true);
                    if (reconnected) break;
                    if (attempts < 2) await Task.Delay(2000, token);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                bool switchAgain;
                lock (_reconnectLock)
                {
                    _isReconnecting = false;
                    switchAgain = _cameraSwitchPending;
                    _cameraSwitchPending = false;
                }

                if (switchAgain)
                {
                    _cameraManager.Invalidate();
                    Dispatcher.UIThread.Post(() => TriggerAutoReconnect(L.T("Reconnect.HardwareChanged"), cameraSwitch: true));
                }
            }
        }, token);
    }

    private void OnCameraStatusChanged(object? sender, CameraStatus status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (status == CameraStatus.Error || status == CameraStatus.Disconnected)
            {
                CameraStatusText.Text = L.T("Status.Reconnecting");
                TriggerAutoReconnect(L.F("Reconnect.Status", status));
            }
            else if (status == CameraStatus.Connected)
            {
                CameraStatusText.Text = L.F("Status.CameraReady", _activeCamera?.DisplayName ?? L.T("Status.CameraFallbackName"));
            }
        });
    }

    private void OnCameraFrameReady(object? sender, LiveViewFrame frame)
    {
        _lastFrameTime = DateTime.UtcNow;
        _noFrameReconnects = 0;
        _firstLiveViewFrame?.TrySetResult();
        if (!LiveViewNeeded)
            return;

        if (_isReconnecting && !_reconnectIsCameraSwitch)
        {
            lock (_reconnectLock)
            {
                _isReconnecting = false;
                _reconnectCts?.Cancel();
            }
        }

        // Throttle live view rendering to max ~15 FPS (every 66ms) to keep touch input 100% responsive
        var nowTicks = Environment.TickCount64;
        if (nowTicks - Interlocked.Read(ref _lastFrameRenderTicks) < 66)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _isRenderingFrame, 1, 0) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _lastFrameRenderTicks, nowTicks);

        var frameData = frame.Data.ToArray();
        var isJpeg = frame.Format == FrameFormat.Jpeg;
        var width = frame.Width;
        var height = frame.Height;
        var stride = frame.Stride;

        // Decode the image OFF the UI thread!
        Task.Run(() =>
        {
            try
            {
                Bitmap? bitmap = null;
                if (isJpeg)
                {
                    using var ms = new MemoryStream(frameData);
                    bitmap = new Bitmap(ms);
                }
                else
                {
                    var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
                    using var skImage = SKImage.FromPixelCopy(info, frameData, stride);
                    using var data = skImage.Encode(SKEncodedImageFormat.Jpeg, 60);
                    using var ms = new MemoryStream(data.ToArray());
                    bitmap = new Bitmap(ms);
                }

                // Post ONLY the bitmap reference swap at Background priority (priority 4, below Input priority 5!)
                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        if (ReviewGrid.IsVisible || GalleryOverlayGrid.IsVisible || !LiveViewNeeded)
                        {
                            bitmap.Dispose();
                            return;
                        }

                        var old = LiveViewImageControl.Source as Bitmap;
                        LiveViewImageControl.Source = bitmap;
                        old?.Dispose();
                    }
                    catch { }
                    finally
                    {
                        Interlocked.Exchange(ref _isRenderingFrame, 0);
                    }
                }, DispatcherPriority.Background);
            }
            catch
            {
                Interlocked.Exchange(ref _isRenderingFrame, 0);
            }
        });
    }

    private async void OnStartCaptureClick(object? sender, RoutedEventArgs e)
    {
        if (_activeCamera is null)
        {
            CameraStatusText.Text = L.T("Status.Initializing");
            await StartCameraAsync();
            if (_activeCamera is null)
            {
                CameraStatusText.Text = L.T("Status.NoCamera");
                return;
            }
        }

        if (_captureSessionActive)
            return;
        _captureSessionActive = true;

        IdleOverlayGrid.IsVisible = false;
        CornerGalleryBorder.IsVisible = false;
        CountdownOverlayGrid.IsVisible = true;

        try
        {
            if (_settingsService.Current.LiveViewOnlyDuringCapture)
            {
                await StartCaptureLiveViewAsync();
            }

            if (_activeMode == BoothMode.VideoMessage)
            {
                await RunVideoMessageWorkflowAsync();
            }
            else if (_activeMode == BoothMode.Boomerang)
            {
                await RunBoomerangWorkflowAsync();
            }
            else if (_activeMode == BoothMode.Gif)
            {
                await RunGifWorkflowAsync();
            }
            else
            {
                await RunPhotoWorkflowAsync();
            }
        }
        catch (Exception ex)
        {
            StopProcessingAnimation();
            CountdownOverlayGrid.IsVisible = false;
            VideoRecordingOverlayGrid.IsVisible = false;
            IdleOverlayGrid.IsVisible = true;
            CornerGalleryBorder.IsVisible = true;
            Console.Error.WriteLine($"Capture workflow failed: {ex}");
            CameraStatusText.Text = L.F("Status.Error", ex.Message);
            RefreshGalleryCorner();
            EndCaptureSession();
            ResetIdleTimer();
        }
    }

    // ==================== BATTERY SAVER LIVE VIEW ====================

    /// <summary>From the start of a capture until the result is dismissed.</summary>
    private bool _captureSessionActive;
    private TaskCompletionSource? _firstLiveViewFrame;

    /// <summary>The live view runs permanently, or only during a capture session in battery saver mode.</summary>
    private bool LiveViewNeeded => !_settingsService.Current.LiveViewOnlyDuringCapture || _captureSessionActive;

    private async Task StartCaptureLiveViewAsync()
    {
        if (_activeCamera is null)
            return;

        MultiShotStepText.IsVisible = false;
        ShowCameraIcon();
        CountdownStatusText.Text = L.T("Capture.Preparing");

        _firstLiveViewFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _lastFrameTime = DateTime.UtcNow;
        await Task.Run(() => _activeCamera.StartLiveViewAsync());

        // Start the countdown once guests can see themselves (DSLRs need a moment to raise the mirror)
        await Task.WhenAny(_firstLiveViewFrame.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        _firstLiveViewFrame = null;
    }

    private void EndCaptureSession()
    {
        _captureSessionActive = false;
        if (!_settingsService.Current.LiveViewOnlyDuringCapture || _activeCamera is null)
            return;

        var camera = _activeCamera;
        LiveViewImageControl.Source = null;
        _ = Task.Run(async () =>
        {
            try { await camera.StopLiveViewAsync(); } catch { }
        });
    }

    private CancellationTokenSource? _videoRecordingCts;

    private async Task RunVideoMessageWorkflowAsync()
    {
        MultiShotStepText.IsVisible = false;
        SeriesPreviewBorder.IsVisible = false;

        // 1. Countdown: 3... 2... 1...
        for (var r = _settingsService.Current.CountdownSeconds; r > 0; r--)
        {
            ShowCountdownNumber(r.ToString());
            CountdownStatusText.Text = r == 1 ? L.T("Video.GetReady") : L.T("Video.StartingSoon");
            await Task.Delay(1000);
        }

        // 2. Switch to active video recording overlay
        CountdownOverlayGrid.IsVisible = false;
        VideoRecordingOverlayGrid.IsVisible = true;

        var maxDurationSec = _settingsService.Current.VideoMessageDurationSeconds;
        using var recorder = new VideoRecorder(_activeCamera!);
        _videoRecordingCts = new CancellationTokenSource();

        recorder.StartRecording();
        var startTime = DateTime.UtcNow;

        try
        {
            while (!_videoRecordingCts.IsCancellationRequested)
            {
                var elapsed = DateTime.UtcNow - startTime;
                var totalSeconds = (int)elapsed.TotalSeconds;

                if (totalSeconds >= maxDurationSec)
                    break;

                VideoTimerText.Text = $"{elapsed.Minutes:D2}:{elapsed.Seconds:D2} / {maxDurationSec / 60:D2}:{maxDurationSec % 60:D2}";
                RecBlinkDot.Opacity = (elapsed.Milliseconds < 500) ? 1.0 : 0.2;

                await Task.Delay(100);
            }
        }
        catch (OperationCanceledException) { }

        // 3. Processing overlay
        VideoRecordingOverlayGrid.IsVisible = false;
        CountdownOverlayGrid.IsVisible = true;
        ShowProcessingGear();
        CountdownStatusText.Text = L.T("Video.Saving");

        var result = await recorder.StopRecordingAsync();

        // 4. Move to storage
        var extension = Path.GetExtension(result.VideoPath).TrimStart('.');
        var finalPath = await _storage.MoveVideoAsync(result.VideoPath, DateTimeOffset.Now, extension: extension, posterJpeg: result.ThumbnailJpeg);

        if (result.ThumbnailJpeg is not null)
        {
            ShowReview(result.ThumbnailJpeg);
        }
        else
        {
            OnDoneReviewClick(null, new RoutedEventArgs());
        }
    }

    private void OnStopRecordingClick(object? sender, RoutedEventArgs e)
    {
        _videoRecordingCts?.Cancel();
    }

    // ==================== COUNTDOWN ICONS ====================
    private void ShowCountdownNumber(string text)
    {
        StopProcessingAnimation();
        CountdownNumberText.Text = text;
        CountdownNumberText.IsVisible = true;
        CountdownCameraIcon.IsVisible = false;
        CountdownGearIcon.IsVisible = false;
    }

    private void ShowCameraIcon()
    {
        StopProcessingAnimation();
        CountdownNumberText.IsVisible = false;
        CountdownCameraIcon.IsVisible = true;
        CountdownGearIcon.IsVisible = false;
    }

    private void ShowProcessingGear()
    {
        CountdownNumberText.IsVisible = false;
        CountdownCameraIcon.IsVisible = false;
        CountdownGearIcon.IsVisible = true;
        if (_processingSpinTimer is null)
        {
            _processingSpinTimer = new UiTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _processingSpinTimer.Tick += (_, _) =>
            {
                _processingSpinAngle = (_processingSpinAngle + 12) % 360;
                if (CountdownGearIcon.RenderTransform is RotateTransform rotate)
                    rotate.Angle = _processingSpinAngle;
            };
        }
        _processingSpinTimer.Start();
    }

    private void StopProcessingAnimation()
    {
        _processingSpinTimer?.Stop();
        _processingSpinAngle = 0;
        if (CountdownGearIcon.RenderTransform is RotateTransform rotate)
            rotate.Angle = 0;
    }

    private async Task RunBoomerangWorkflowAsync()
    {
        for (var r = 3; r > 0; r--)
        {
            ShowCountdownNumber(r.ToString());
            CountdownStatusText.Text = r == 1 ? L.T("Boomerang.Action") : L.T("Boomerang.GetReady");
            await Task.Delay(1000);
        }

        ShowCameraIcon();
        CountdownStatusText.Text = L.T("Boomerang.Recording");
        TriggerFlash();

        var burstFrames = new List<LiveViewFrame>();
        var lockObj = new object();
        var lastCapture = DateTime.MinValue;

        void OnBoomerangFrame(object? s, LiveViewFrame f)
        {
            var now = DateTime.UtcNow;
            lock (lockObj)
            {
                if ((now - lastCapture).TotalMilliseconds >= 75 && burstFrames.Count < 16)
                {
                    lastCapture = now;
                    var copy = f.Data.ToArray();
                    burstFrames.Add(new LiveViewFrame(copy, f.Format, f.Width, f.Height, f.Stride));
                }
            }
        }

        _activeCamera!.FrameReady += OnBoomerangFrame;
        try
        {
            var start = DateTime.UtcNow;
            while ((DateTime.UtcNow - start).TotalMilliseconds < 1300 && burstFrames.Count < 16)
            {
                await Task.Delay(25);
            }
        }
        finally
        {
            _activeCamera.FrameReady -= OnBoomerangFrame;
        }

        if (burstFrames.Count < 3)
        {
            var photo = await _activeCamera.CapturePhotoAsync();
            burstFrames.Add(new LiveViewFrame(photo.JpegData, FrameFormat.Jpeg, 1200, 800, 0));
        }

        ShowProcessingGear();
        CountdownStatusText.Text = L.T("Boomerang.Processing");

        var overlay = $"{_settingsService.Current.EventName} · {DateTime.Now:yyyy}";
        var gifBytes = await Task.Run(() => GifEncoder.EncodeBoomerang(burstFrames, frameDelayMs: 90, overlayText: overlay));
        var path = await _storage.SaveGifAsync(gifBytes, DateTimeOffset.Now, prefix: "BOOM");

        ShowReview(gifBytes);
    }

    private async Task RunGifWorkflowAsync()
    {
        const int gifShotsCount = 4;
        var capturedPhotos = new List<byte[]>();

        for (var shotIndex = 1; shotIndex <= gifShotsCount; shotIndex++)
        {
            MultiShotStepText.IsVisible = true;
            MultiShotStepText.Text = L.F("Gif.PoseOf", shotIndex, gifShotsCount);

            var countdownSec = shotIndex == 1 ? _settingsService.Current.CountdownSeconds : 2;
            for (var r = countdownSec; r > 0; r--)
            {
                ShowCountdownNumber(r.ToString());
                CountdownStatusText.Text = r == 1 ? L.T("Gif.Hold") : L.F("Gif.Pose", shotIndex);
                await Task.Delay(1000);
            }

            ShowCameraIcon();
            CountdownStatusText.Text = L.T("Capture.HoldStill");
            TriggerFlash();

            var photo = await _activeCamera!.CapturePhotoAsync();
            capturedPhotos.Add(photo.JpegData);

            if (shotIndex < gifShotsCount)
            {
                using (var previewStream = new MemoryStream(photo.JpegData))
                {
                    SeriesPreviewImage.Source = new Bitmap(previewStream);
                }

                SeriesPreviewBorder.IsVisible = true;
                CountdownStatusText.Text = L.T("Gif.NextPose");
                await Task.Delay(1500);
                SeriesPreviewBorder.IsVisible = false;
            }
        }

        ShowProcessingGear();
        CountdownStatusText.Text = L.T("Gif.Processing");

        var overlay = $"{_settingsService.Current.EventName} · {DateTime.Now:yyyy}";
        var gifBytes = await Task.Run(() => GifEncoder.EncodeFromJpegs(capturedPhotos, frameDelayMs: 250, overlayText: overlay));
        var path = await _storage.SaveGifAsync(gifBytes, DateTimeOffset.Now, prefix: "GIF");

        ShowReview(capturedPhotos[0]);
    }

    /// <summary>
    /// Returns the frame for the next photo according to the active capture mode: classic mode only uses
    /// classic frames and double-strip mode only uses strip frames.
    /// </summary>
    private BoothFrame? ResolveFrameForPhoto(BoothSettings settings)
    {
        var category = _activeMode == BoothMode.CollageStrip ? FrameCategory.Strip : FrameCategory.Classic;
        var selectedFrameId = category == FrameCategory.Strip ? settings.SelectedStripFrameId : settings.SelectedFrameId;
        if (!settings.RandomFrameEnabled)
            return _frameStore.GetById(selectedFrameId, category);

        var frame = _frameStore.GetRandomFrame(_lastRandomFrameId, category: category);
        _lastRandomFrameId = frame?.Id;
        return frame;
    }

    private async Task RunPhotoWorkflowAsync()
    {
        var totalShots = _activeTemplate.RequiredPhotosCount;
        var capturedPhotos = new List<byte[]>();

        for (var shotIndex = 1; shotIndex <= totalShots; shotIndex++)
        {
            if (totalShots > 1)
            {
                MultiShotStepText.IsVisible = true;
                MultiShotStepText.Text = L.F("Capture.PhotoOf", shotIndex, totalShots);
            }

            var countdownSec = shotIndex == 1 ? _settingsService.Current.CountdownSeconds : _settingsService.Current.MultiShotPauseSeconds;
            for (var r = countdownSec; r > 0; r--)
            {
                ShowCountdownNumber(r.ToString());
                CountdownStatusText.Text = r == 1 ? L.T("Capture.Smile") : L.F("Capture.PhotoOf", shotIndex, totalShots);
                await Task.Delay(1000);
            }

            ShowCameraIcon();
            CountdownStatusText.Text = L.T("Capture.HoldStill");
            TriggerFlash();

            var photo = await _activeCamera!.CapturePhotoAsync();
            capturedPhotos.Add(photo.JpegData);
            await _storage.SaveOriginalAsync(photo);

            if (shotIndex < totalShots)
            {
                using (var previewStream = new MemoryStream(photo.JpegData))
                {
                    SeriesPreviewImage.Source = new Bitmap(previewStream);
                }

                SeriesPreviewBorder.IsVisible = true;
                CountdownStatusText.Text = L.T("Capture.NextPhoto");
                await Task.Delay(Math.Max(1000, _settingsService.Current.MultiShotPauseSeconds * 1000));
                SeriesPreviewBorder.IsVisible = false;
            }
        }

        ShowProcessingGear();
        CountdownStatusText.Text = L.T("Capture.Processing");

        var settings = _settingsService.Current;
        var formattedEvent = PhotoBrandingHelper.FormatEventText(settings.EventName, settings.EventTextFormat);
        var metadata = new Dictionary<string, string>
        {
            ["EventName"] = formattedEvent,
            ["Date"] = settings.EventTextFormat == "EventAndDate" ? DateTime.Now.ToString(L.T("Format.Date")) : string.Empty,
            ["Year"] = DateTime.Now.Year.ToString(),
        };

        var template = BuiltInTemplates.MatchPhotoOrientation(_activeTemplate, capturedPhotos[0]);
        var finalJpeg = await Task.Run(() => _renderer.Render(
            template,
            capturedPhotos,
            metadata,
            jpegQuality: 98,
            embedLogo: settings.EmbedLogoOnPhotos,
            logoPosition: settings.LogoPosition,
            embedEventText: settings.EmbedEventTextOnPhotos,
            renderScale: 2.0f,
            frame: ResolveFrameForPhoto(settings),
            logoImagePath: settings.CustomLogoPath));

        if (settings.BeautyFilterStrength > 0)
        {
            var strength = settings.BeautyFilterStrength;
            finalJpeg = await Task.Run(() => BeautyFilter.Apply(finalJpeg, strength));
        }

        var collagePath = await _storage.SaveCollageAsync(finalJpeg, DateTimeOffset.Now);
        ShowReview(finalJpeg, looksFor: settings.GuestLooksEnabled ? collagePath : null);
    }

    private void TriggerFlash()
    {
        Dispatcher.UIThread.Post(async () =>
        {
            FlashBorder.Opacity = 1;
            await Task.Delay(100);
            FlashBorder.Opacity = 0;
        });
    }

    /// <param name="looksFor">Saved collage the guests may put a look on (it is overwritten with their choice).</param>
    private void ShowReview(byte[] displayJpeg, string? looksFor = null)
    {
        ShowLookBar(displayJpeg, looksFor);
        StopProcessingAnimation();
        CountdownOverlayGrid.IsVisible = false;
        MultiShotStepText.IsVisible = false;
        SeriesPreviewBorder.IsVisible = false;

        _currentReviewJpeg = displayJpeg;
        try
        {
            using var ms = new MemoryStream(displayJpeg);
            ReviewImageControl.Source = new Bitmap(ms);
        }
        catch { }

        _reviewCanPrint = _activeMode != BoothMode.Gif && _activeMode != BoothMode.Boomerang && _activeMode != BoothMode.VideoMessage;
        _selectedCopies = 1;
        ReviewGrid.IsVisible = true;
        PrintStatusFeedbackText.IsVisible = false;
        _showingPrinterStatusFeedback = false;
        UpdateReviewPrintControls();
        _ = RefreshPrinterStatusAsync(force: true);
        StartReviewCountdown();
        RefreshGalleryCorner();

        if (_settingsService.Current.AutoPrint && _reviewCanPrint)
        {
            // Automatic printing always orders exactly one copy.
            _selectedCopies = 1;
            UpdateReviewPrintControls();
            _ = AutoPrintAsync();
        }
    }

    private async Task AutoPrintAsync()
    {
        await RefreshPrinterStatusAsync(force: true);
        if (ReviewGrid.IsVisible && _reviewCanPrint && _printerAvailability.CanPrint(DateTime.UtcNow))
            await PrintCurrentPhotoAsync();
    }

    // ==================== COPIES & QUOTA ====================

    private int MaxCopiesAllowedNow()
    {
        var settings = _settingsService.Current;
        var max = Math.Clamp(settings.MaxPrintCopiesPerSession, BoothSettings.MinPrintCopies, BoothSettings.MaxPrintCopies);
        if (!settings.PrintQuotaEnabled)
            return max;
        return Math.Min(max, _printQuota.Remaining(settings.PrintQuotaLimit));
    }

    private bool HasPrintQuotaLeft()
    {
        var settings = _settingsService.Current;
        return !settings.PrintQuotaEnabled || _printQuota.Remaining(settings.PrintQuotaLimit) > 0;
    }

    private void UpdateReviewPrintControls()
    {
        if (!ReviewGrid.IsVisible)
            return;

        var printerAvailable = IsPrinterAvailableNow();
        var canPrint = _reviewCanPrint && HasPrintQuotaLeft() && printerAvailable;
        var maxAllowed = _reviewCanPrint ? MaxCopiesAllowedNow() : 0;
        if (_reviewCanPrint && maxAllowed > 0)
            _selectedCopies = Math.Clamp(_selectedCopies, 1, maxAllowed);

        PrintButton.IsVisible = canPrint;
        CopiesPanel.IsVisible = _reviewCanPrint && maxAllowed > 0 && printerAvailable;
        PrintButton.IsEnabled = canPrint && !_isReviewPrinting;
        ReviewDoneButton.IsEnabled = !_isReviewPrinting;

        if (_reviewCanPrint && maxAllowed <= 0)
        {
            PrintStatusFeedbackText.Text = L.T("Review.QuotaReached");
            PrintStatusFeedbackText.IsVisible = true;
            _showingPrinterStatusFeedback = false;
        }
        else if (_reviewCanPrint && !printerAvailable)
        {
            PrintStatusFeedbackText.Text = PrinterStatusMessage();
            PrintStatusFeedbackText.IsVisible = true;
            _showingPrinterStatusFeedback = true;
        }
        else if (_showingPrinterStatusFeedback && !_isReviewPrinting)
        {
            PrintStatusFeedbackText.IsVisible = false;
            _showingPrinterStatusFeedback = false;
        }

        var copies = Math.Max(1, maxAllowed);
        CopiesCountText.Text = _selectedCopies.ToString();
        CopiesMinusButton.IsEnabled = _selectedCopies > 1 && !_isReviewPrinting;
        CopiesPlusButton.IsEnabled = _selectedCopies < copies && !_isReviewPrinting;
    }

    private void OnCopiesMinusClick(object? sender, RoutedEventArgs e)
    {
        if (_selectedCopies > 1)
            _selectedCopies--;
        ResetIdleTimer();
        UpdateReviewPrintControls();
        if (ReviewGrid.IsVisible) StartReviewCountdown();
    }

    private void OnCopiesPlusClick(object? sender, RoutedEventArgs e)
    {
        if (_selectedCopies < MaxCopiesAllowedNow())
            _selectedCopies++;
        ResetIdleTimer();
        UpdateReviewPrintControls();
        if (ReviewGrid.IsVisible) StartReviewCountdown();
    }

    private void StartReviewCountdown()
    {
        // Picking a look takes a moment: at least 20 s while the looks are offered
        _reviewRemainingSeconds = Math.Max(LookBar.IsVisible ? MinLookReviewSeconds : 5, _settingsService.Current.ReviewSeconds);
        ReviewTimerText.Text = L.F("Review.BackInSeconds", _reviewRemainingSeconds);

        _reviewTimer?.Stop();
        _reviewTimer = new UiTimer { Interval = TimeSpan.FromSeconds(1) };
        _reviewTimer.Tick += (s, e) =>
        {
            if (_isReviewPrinting)
                return;
            _reviewRemainingSeconds--;
            ReviewTimerText.Text = L.F("Review.BackInSeconds", _reviewRemainingSeconds);
            if (_reviewRemainingSeconds <= 0)
            {
                _reviewTimer.Stop();
                OnDoneReviewClick(null, new RoutedEventArgs());
            }
        };
        _reviewTimer.Start();
    }

    // ==================== LOOKS (GUEST FILTERS) ====================

    private byte[]? _lookBaseJpeg;
    private string? _lookTargetPath;
    private int _lookVersion;
    private const int MinLookReviewSeconds = 20;
    private double LookBarHeight => LookButtonsPanel.Rows * 100 + 10;

    private void ShowLookBar(byte[] baseJpeg, string? savedPath)
    {
        _lookVersion++;
        _lookBaseJpeg = savedPath is null ? null : baseJpeg;
        _lookTargetPath = savedPath;
        LookButtonsPanel.Children.Clear();
        LookBar.IsVisible = savedPath is not null;
        UpdateReviewImageMargin();
        if (savedPath is null)
            return;

        var buttons = new List<(PhotoLook Look, Image Preview)>();
        foreach (var (look, name) in PhotoLooks.All)
        {
            var preview = new Image { Height = 58, Stretch = Stretch.UniformToFill };
            var button = new Button
            {
                Padding = new Thickness(4),
                Margin = new Thickness(4),
                HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = global::Avalonia.Layout.HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(4),
                Background = (IBrush)this.FindResource("GlassBrush")!,
                BorderThickness = new Thickness(1),
                Tag = look,
                Content = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new Border { CornerRadius = new CornerRadius(2), ClipToBounds = true, Child = preview },
                        new TextBlock { Text = name, FontSize = 12, FontWeight = FontWeight.Medium, Foreground = (IBrush)this.FindResource("TextPrimaryBrush")!, HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center },
                    },
                },
            };
            button.Click += (_, _) => _ = SelectLookAsync(look);
            buttons.Add((look, preview));
            LookButtonsPanel.Children.Add(button);
        }
        HighlightLook(PhotoLook.Original);

        // Previews from a small copy: decoding the full collage six times would be slow on phones
        var version = _lookVersion;
        _ = Task.Run(() =>
        {
            try
            {
                var small = PhotoLooks.Preview(baseJpeg, PhotoLook.Original, 200);
                foreach (var (look, image) in buttons)
                {
                    var bytes = PhotoLooks.Preview(small, look, 168);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (version != _lookVersion) return;
                        using var stream = new MemoryStream(bytes);
                        image.Source = new Bitmap(stream);
                    });
                }
            }
            catch { }
        });
    }

    private void HighlightLook(PhotoLook selected)
    {
        foreach (var button in LookButtonsPanel.Children.OfType<Button>())
        {
            button.BorderBrush = button.Tag is PhotoLook look && look == selected
                ? (IBrush)this.FindResource("AccentBrush")!
                : Brushes.Transparent;
        }
    }

    /// <summary>Applies the guest's look: shown, printed and saved (overwrites the collage; originals stay untouched).</summary>
    private async Task SelectLookAsync(PhotoLook look)
    {
        if (_lookBaseJpeg is not { } baseJpeg || _lookTargetPath is not { } path)
            return;

        var version = ++_lookVersion;
        HighlightLook(look);
        StartReviewCountdown(); // give guests time to look at it

        byte[] result;
        try
        {
            result = await Task.Run(() => PhotoLooks.Apply(baseJpeg, look));
        }
        catch
        {
            return;
        }
        if (version != _lookVersion)
            return; // another look was tapped meanwhile

        _currentReviewJpeg = result;
        using (var stream = new MemoryStream(result))
            ReviewImageControl.Source = new Bitmap(stream);

        try
        {
            await File.WriteAllBytesAsync(path, result);
            EventStorage.NotifyFileSaved(path);
            RefreshGalleryCorner();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Saving look failed: {ex.Message}");
        }
    }

    /// <summary>The review photo keeps clear of the bottom bar (and the look bar when shown).</summary>
    private void UpdateReviewImageMargin()
    {
        var portrait = _isPortraitLayout == true;
        LookButtonsPanel.Rows = portrait ? 2 : 1;
        LookButtonsPanel.Columns = portrait ? 3 : PhotoLooks.All.Count;
        var margin = portrait ? new Thickness(16, 90, 16, 220) : new Thickness(40, 50, 40, 130);
        if (LookBar.IsVisible)
            margin = new Thickness(margin.Left, margin.Top, margin.Right, margin.Bottom + LookBarHeight);
        ReviewImageControl.Margin = WithSafeArea(margin);
    }

    private void OnDoneReviewClick(object? sender, RoutedEventArgs e)
    {
        StopProcessingAnimation();
        _lookVersion++;
        LookBar.IsVisible = false;
        _reviewTimer?.Stop();
        ReviewGrid.IsVisible = false;
        VideoRecordingOverlayGrid.IsVisible = false;
        CountdownOverlayGrid.IsVisible = false;
        IdleOverlayGrid.IsVisible = true;
        RefreshGalleryCorner();
        EndCaptureSession();
        ResetIdleTimer();
    }

    private async void OnPrintPhotoClick(object? sender, RoutedEventArgs e)
    {
        ResetIdleTimer();
        if (ReviewGrid.IsVisible) StartReviewCountdown();
        await PrintCurrentPhotoAsync();
    }

    private async Task PrintCurrentPhotoAsync()
    {
        if (_currentReviewJpeg is null || _isReviewPrinting || !_reviewCanPrint)
            return;

        _isReviewPrinting = true;
        PrintButtonLabelText.Text = L.T("Print.Printing");
        UpdateReviewPrintControls();

        var printed = 0;
        var requested = 0;
        string? error = null;
        var skippedUnavailable = false;
        try
        {
            await RefreshPrinterStatusAsync(force: true);
            if (!_printerAvailability.CanPrint(DateTime.UtcNow))
            {
                skippedUnavailable = true;
                return;
            }

            var settings = _settingsService.Current;
            requested = Math.Clamp(_selectedCopies, 1, Math.Clamp(settings.MaxPrintCopiesPerSession, BoothSettings.MinPrintCopies, BoothSettings.MaxPrintCopies));
            if (settings.PrintQuotaEnabled)
                requested = Math.Min(requested, _printQuota.Remaining(settings.PrintQuotaLimit));
            if (requested <= 0)
                return;

            PrintStatusFeedbackText.IsVisible = false;
            _showingPrinterStatusFeedback = false;
            for (var i = 0; i < requested; i++)
            {
                // One sheet per call: the double strip sheet with two strips counts as one print.
                if (!_printQuota.CanPrint(1, settings.PrintQuotaLimit, settings.PrintQuotaEnabled))
                    break;
                await _printService.PrintPhotoAsync(_currentReviewJpeg, settings.SelectedPrinter, copies: 1, borderless: settings.BorderlessPrint);
                // Only a sheet the printer accepted is counted; failed prints never reduce the quota.
                _printerAvailability.ReportPrintSuccess();
                _printQuota.RecordPrintedSheets(1);
                printed++;
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            _printerAvailability.ReportPrintFailure(DateTime.UtcNow);
        }
        finally
        {
            _isReviewPrinting = false;
            PrintButtonLabelText.Text = L.T("Review.Print");
            if (!skippedUnavailable && requested > 0)
            {
                if (error is not null)
                {
                    PrintStatusFeedbackText.Text = L.F("Print.Error", error);
                    PrintStatusFeedbackText.IsVisible = true;
                    _showingPrinterStatusFeedback = false;
                }
                else if (printed < requested)
                {
                    PrintStatusFeedbackText.Text = L.F("Print.QuotaPartial", printed, requested);
                    PrintStatusFeedbackText.IsVisible = true;
                    _showingPrinterStatusFeedback = false;
                }
                else
                {
                    PrintStatusFeedbackText.Text = L.T("Print.SentSelphy");
                    PrintStatusFeedbackText.IsVisible = true;
                    _showingPrinterStatusFeedback = false;
                }
            }
            UpdateReviewPrintControls();
            if (error is not null)
                _ = RefreshPrinterStatusAsync(force: true);
            if (ReviewGrid.IsVisible)
                StartReviewCountdown();
        }
    }

    // ==================== MODES ====================
    private void OnSelectModeSingleClick(object? sender, RoutedEventArgs e) => SetMode(BoothMode.SinglePhoto);
    private void OnSelectModeStripClick(object? sender, RoutedEventArgs e) => SetMode(BoothMode.CollageStrip);
    private void OnSelectModeGifClick(object? sender, RoutedEventArgs e) => SetMode(BoothMode.Gif);
    private void OnSelectModeBoomerangClick(object? sender, RoutedEventArgs e) => SetMode(BoothMode.Boomerang);
    private void OnSelectModeVideoClick(object? sender, RoutedEventArgs e) => SetMode(BoothMode.VideoMessage);

    private void SetMode(BoothMode mode)
    {
        _activeMode = mode;
        // The capture mode is authoritative; previous template-selection settings must never override it.
        _activeTemplate = BuiltInTemplates.CreateForMode(mode);
        UpdateModeButtons();
    }

    private void UpdateModeButtons()
    {
        var settings = _settingsService.Current;
        ModeSingleButton.IsVisible = settings.EnableSinglePhoto;
        ModeStripButton.IsVisible = settings.EnableDoubleStrip;
        ModeGifButton.IsVisible = settings.EnableGif;
        ModeBoomerangButton.IsVisible = settings.EnableBoomerang;
        ModeVideoButton.IsVisible = settings.EnableVideoMessages;

        if (!settings.IsModeEnabled(_activeMode))
        {
            var fallback = new[] { BoothMode.SinglePhoto, BoothMode.CollageStrip, BoothMode.Gif, BoothMode.Boomerang, BoothMode.VideoMessage }
                .Cast<BoothMode?>()
                .FirstOrDefault(m => settings.IsModeEnabled(m!.Value));
            if (fallback is { } next)
            {
                SetMode(next);
                return;
            }
        }

        void StyleModeButton(Button button, bool selected) => button.Classes.Set("active", selected);
        StyleModeButton(ModeSingleButton, _activeMode == BoothMode.SinglePhoto);
        StyleModeButton(ModeStripButton, _activeMode == BoothMode.CollageStrip);
        StyleModeButton(ModeGifButton, _activeMode == BoothMode.Gif);
        StyleModeButton(ModeBoomerangButton, _activeMode == BoothMode.Boomerang);
        StyleModeButton(ModeVideoButton, _activeMode == BoothMode.VideoMessage);

        StartButtonLabel.Text = _activeMode switch
        {
            BoothMode.CollageStrip => L.T("Start.Strip"),
            BoothMode.Gif => L.T("Start.Gif"),
            BoothMode.Boomerang => L.T("Start.Boomerang"),
            BoothMode.VideoMessage => L.T("Start.Video"),
            _ => L.T("Start.Photo")
        };
        StartButtonIcon.Data = _activeMode switch
        {
            BoothMode.CollageStrip => (Geometry)this.FindResource("IconFilm")!,
            BoothMode.Gif => (Geometry)this.FindResource("IconClapperboard")!,
            BoothMode.Boomerang => (Geometry)this.FindResource("IconRepeat")!,
            BoothMode.VideoMessage => (Geometry)this.FindResource("IconVideo")!,
            _ => (Geometry)this.FindResource("IconCamera")!
        };
    }

    // ==================== GALLERY ====================
    private void RefreshGalleryCorner()
    {
        try
        {
            if (!_settingsService.Current.EnableGallery)
            {
                CornerGalleryBorder.IsVisible = false;
                if (GalleryOverlayGrid.IsVisible)
                {
                    _galleryPlayer?.Stop();
                    GalleryOverlayGrid.IsVisible = false;
                }
                return;
            }

            var files = _storage.GetEventPhotos();
            if (files.Count > 0)
            {
                // GIFs decode to their first frame, video messages show their poster image
                var latest = files.FirstOrDefault(f => !GalleryMediaPlayer.IsVideo(f) || File.Exists(GalleryMediaPlayer.PosterPath(f))) ?? files[0];
                var thumbnail = GalleryMediaPlayer.IsVideo(latest) ? GalleryMediaPlayer.PosterPath(latest) : latest;
                if (File.Exists(thumbnail))
                {
                    using var ms = new MemoryStream(File.ReadAllBytes(thumbnail));
                    CornerThumbnailImage.Source = Bitmap.DecodeToWidth(ms, 400);
                }
                GalleryCountText.Text = files.Count == 1 ? L.T("Gallery.CountOne") : L.F("Gallery.CountMany", files.Count);
                // Only on the start screen - in the review it would cover the status text
                CornerGalleryBorder.IsVisible = IdleOverlayGrid.IsVisible;
            }
        }
        catch { }
    }

    private void OnCornerGalleryClick(object? sender, PointerReleasedEventArgs e)
    {
        if (!_settingsService.Current.EnableGallery)
            return;
        _galleryFiles = _storage.GetEventPhotos().ToList();
        if (_galleryFiles.Count == 0)
            return;

        _galleryCurrentIndex = 0;
        DisplayGalleryPhoto();
        GalleryOverlayGrid.IsVisible = true;
    }

    private void DisplayGalleryPhoto()
    {
        if (_galleryFiles.Count == 0 || _galleryCurrentIndex < 0 || _galleryCurrentIndex >= _galleryFiles.Count)
            return;

        var file = _galleryFiles[_galleryCurrentIndex];
        var isVideo = GalleryMediaPlayer.IsVideo(file);
        var isAnimation = GalleryMediaPlayer.IsGif(file);
        var titleKey = isVideo ? "Gallery.ItemVideo" : isAnimation ? "Gallery.ItemAnimation" : "Gallery.ItemPhoto";
        GalleryIndexTitleText.Text = L.F(titleKey, _galleryCurrentIndex + 1, _galleryFiles.Count);
        GalleryPhotoInfoText.Text = Path.GetFileName(file);
        GalleryPrintStatusText.IsVisible = false;
        GalleryPrintButton.IsVisible = !isVideo && !isAnimation && HasPrintQuotaLeft() && IsPrinterAvailableNow();
        if (!isVideo && !isAnimation && HasPrintQuotaLeft() && !IsPrinterAvailableNow())
        {
            GalleryPrintStatusText.Text = PrinterStatusMessage();
            GalleryPrintStatusText.IsVisible = true;
        }
        _ = RefreshPrinterStatusAsync(force: true);
        try
        {
            _galleryPlayer?.Show(file);
        }
        catch { }
    }

    private void UpdateGalleryPrintVisibility()
    {
        if (!GalleryOverlayGrid.IsVisible || _galleryFiles.Count == 0
            || _galleryCurrentIndex < 0 || _galleryCurrentIndex >= _galleryFiles.Count || _isGalleryPrinting)
            return;

        var file = _galleryFiles[_galleryCurrentIndex];
        var isVideo = GalleryMediaPlayer.IsVideo(file);
        var isAnimation = GalleryMediaPlayer.IsGif(file);
        if (isVideo || isAnimation)
            return;

        var canPrint = HasPrintQuotaLeft() && IsPrinterAvailableNow();
        GalleryPrintButton.IsVisible = canPrint;
        if (canPrint && GalleryPrintStatusText.IsVisible && IsPrinterStatusText(GalleryPrintStatusText.Text))
        {
            GalleryPrintStatusText.IsVisible = false;
        }
        else if (!canPrint && HasPrintQuotaLeft())
        {
            GalleryPrintStatusText.Text = PrinterStatusMessage();
            GalleryPrintStatusText.IsVisible = true;
        }
    }

    private static bool IsPrinterStatusText(string? text) =>
        !string.IsNullOrEmpty(text)
        && (text == L.T("Print.PrinterOutOfPaper")
            || text == L.T("Print.PrinterPaperJam")
            || text == L.T("Print.PrinterUnavailable"));

    private void OnGalleryPrevClick(object? sender, RoutedEventArgs e)
    {
        if (_galleryFiles.Count == 0) return;
        _galleryCurrentIndex = (_galleryCurrentIndex - 1 + _galleryFiles.Count) % _galleryFiles.Count;
        DisplayGalleryPhoto();
    }

    private void OnGalleryNextClick(object? sender, RoutedEventArgs e)
    {
        if (_galleryFiles.Count == 0) return;
        _galleryCurrentIndex = (_galleryCurrentIndex + 1) % _galleryFiles.Count;
        DisplayGalleryPhoto();
    }

    private async void OnGalleryPrintClick(object? sender, RoutedEventArgs e)
    {
        if (_galleryFiles.Count == 0) return;
        var file = _galleryFiles[_galleryCurrentIndex];
        if (file.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            GalleryPrintStatusText.Text = L.T("Gallery.GifNoPrint");
            GalleryPrintStatusText.IsVisible = true;
            return;
        }

        var currentSettings = _settingsService.Current;
        if (!_printQuota.CanPrint(1, currentSettings.PrintQuotaLimit, currentSettings.PrintQuotaEnabled))
        {
            GalleryPrintButton.IsVisible = false;
            GalleryPrintStatusText.Text = L.T("Print.QuotaReachedShort");
            GalleryPrintStatusText.IsVisible = true;
            return;
        }

        if (!IsPrinterAvailableNow())
        {
            GalleryPrintButton.IsVisible = false;
            GalleryPrintStatusText.Text = PrinterStatusMessage();
            GalleryPrintStatusText.IsVisible = true;
            _ = RefreshPrinterStatusAsync(force: true);
            return;
        }

        _isGalleryPrinting = true;
        GalleryPrintButtonLabel.Text = L.T("Print.Printing");
        GalleryPrintButton.IsEnabled = false;
        try
        {
            var bytes = await File.ReadAllBytesAsync(file);
            await _printService.PrintPhotoAsync(bytes, currentSettings.SelectedPrinter, copies: 1, borderless: currentSettings.BorderlessPrint);
            _printerAvailability.ReportPrintSuccess();
            _printQuota.RecordPrintedSheets(1);
            GalleryPrintStatusText.Text = L.T("Print.Sent");
            GalleryPrintStatusText.IsVisible = true;
        }
        catch (Exception ex)
        {
            _printerAvailability.ReportPrintFailure(DateTime.UtcNow);
            GalleryPrintStatusText.Text = L.F("Status.Error", ex.Message);
            GalleryPrintStatusText.IsVisible = true;
        }
        finally
        {
            _isGalleryPrinting = false;
            GalleryPrintButtonLabel.Text = L.T("Gallery.Print");
            GalleryPrintButton.IsEnabled = true;
            GalleryPrintButton.IsVisible = HasPrintQuotaLeft() && IsPrinterAvailableNow();
            if (!IsPrinterAvailableNow())
                _ = RefreshPrinterStatusAsync(force: true);
        }
    }

    /// <summary>Deletes the shown gallery item after the delete PIN (by default the admin PIN) was entered.</summary>
    private async void OnGalleryDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (_galleryFiles.Count == 0)
            return;
        var file = _galleryFiles[_galleryCurrentIndex];

        // A native video view would cover the PIN dialog
        _galleryPlayer?.Stop();

        var pinTcs = new TaskCompletionSource<bool>();
        var pinDialog = new AdminPinDialog(
            _settingsService.Current.EffectiveDeletePin,
            title: L.T("Gallery.Delete"),
            subtitle: L.F("Gallery.DeleteSubtitle", Path.GetFileName(file)),
            hint: L.T("Gallery.DeletePinHint"));
        pinDialog.Completed += ok =>
        {
            CloseModal();
            pinTcs.TrySetResult(ok);
        };
        ShowModal(pinDialog);

        if (!await pinTcs.Task)
        {
            DisplayGalleryPhoto();
            return;
        }

        try
        {
            EventStorage.DeleteMedia(file);
        }
        catch (Exception ex)
        {
            DisplayGalleryPhoto();
            GalleryPrintStatusText.Text = L.F("Gallery.DeleteFailed", ex.Message);
            GalleryPrintStatusText.IsVisible = true;
            return;
        }

        _galleryFiles.RemoveAt(_galleryCurrentIndex);
        RefreshGalleryCorner();
        if (_galleryFiles.Count == 0)
        {
            CornerGalleryBorder.IsVisible = false;
            GalleryOverlayGrid.IsVisible = false;
            return;
        }

        _galleryCurrentIndex = Math.Min(_galleryCurrentIndex, _galleryFiles.Count - 1);
        DisplayGalleryPhoto();
        GalleryPrintStatusText.Text = L.F("Gallery.Deleted", Path.GetFileName(file));
        GalleryPrintStatusText.IsVisible = true;
    }

    private void OnCloseGalleryClick(object? sender, RoutedEventArgs e)
    {
        _galleryPlayer?.Stop();
        GalleryOverlayGrid.IsVisible = false;
    }

    // ==================== ADMIN & ABOUT ====================
    private void OnAboutClick(object? sender, RoutedEventArgs e)
    {
        var about = new AboutDialog();
        about.Closed += CloseModal;
        ShowModal(about);
    }

    private void OnAdminTapZonePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ResetIdleTimer();
        if (!_adminTapPolicy.RegisterTap(DateTime.UtcNow))
            return;
        e.Handled = true;
        _ = OpenAdminMenuAsync();
    }

    private async Task OpenAdminMenuAsync()
    {
        if (_adminOpen)
            return;
        HideScreensaver();
        _adminOpen = true;
        ResetIdleTimer();
        var pinTcs = new TaskCompletionSource<bool>();
        var pinDialog = new AdminPinDialog(_settingsService.Current.AdminPin);
        pinDialog.Completed += auth =>
        {
            CloseModal();
            pinTcs.TrySetResult(auth);
        };

        ShowModal(pinDialog);
        var isAuthenticated = await pinTcs.Task;

        if (isAuthenticated)
        {
            var dashTcs = new TaskCompletionSource<bool>();
            var dashboard = new AdminDashboardDialog(_settingsService, _storage, _printService, _printQuota, _frameStore);

            dashboard.AboutRequested += () =>
            {
                var about = new AboutDialog();
                about.Closed += () => ShowModal(dashboard);
                ShowModal(about);
            };

            dashboard.Closed += (s, e) =>
            {
                CloseModal();
                dashTcs.TrySetResult(dashboard.ExitRequested);
            };

            ShowModal(dashboard);
            var exitRequested = await dashTcs.Task;

            if (exitRequested)
            {
                if (VisualRoot is Window window)
                {
                    window.Close();
                }
                else
                {
                    Environment.Exit(0);
                }
            }
            else
            {
                Lumio.App.Avalonia.Theming.AvaloniaThemeApplier.Apply(_settingsService.Current.ThemeId);
                UpdateLiveViewMirror();
                EventTitleText.Text = _settingsService.Current.EventName.ToUpperInvariant();
                SetMode(_activeMode);
                UpdateModeButtons();
                RefreshGalleryCorner();
                UpdateBackdrop(Bounds.Size);
                UpdateReviewPrintControls();
                await StartCameraAsync();
            }
        }

        _adminOpen = false;
        ResetIdleTimer();
    }

    private void UpdateLiveViewMirror()
    {
        LiveViewImageControl.RenderTransform = new ScaleTransform(_settingsService.Current.MirrorLiveView ? -1 : 1, 1);
    }

    private async void OnControlKeyDown(object? sender, KeyEventArgs e)
    {
        ResetIdleTimer();
        if (e.Key == Key.Escape || (e.Key == Key.A && (e.KeyModifiers & KeyModifiers.Control) == KeyModifiers.Control))
        {
            await OpenAdminMenuAsync();
            e.Handled = true;
        }
        else if (GalleryOverlayGrid.IsVisible)
        {
            if (e.Key == Key.Left) OnGalleryPrevClick(null, new RoutedEventArgs());
            else if (e.Key == Key.Right) OnGalleryNextClick(null, new RoutedEventArgs());
        }
    }


    // ==================== IDLE SCREENSAVER (90 s) ====================

    private void OnUserActivity(object? sender, RoutedEventArgs e)
    {
        _lastInteractionUtc = DateTime.UtcNow;
    }

    private void ResetIdleTimer()
    {
        _lastInteractionUtc = DateTime.UtcNow;
    }

    private bool IsOperationInProgress() =>
        _adminOpen
        || _isReviewPrinting
        || _captureSessionActive
        || ModalOverlayGrid.IsVisible
        || !IdleOverlayGrid.IsVisible
        || ReviewGrid.IsVisible
        || GalleryOverlayGrid.IsVisible
        || CountdownOverlayGrid.IsVisible
        || VideoRecordingOverlayGrid.IsVisible;

    private void StartIdleWatcher()
    {
        if (_idleTimer is not null)
            return;
        _idleTimer = new UiTimer { Interval = TimeSpan.FromSeconds(1) };
        _idleTimer.Tick += (_, _) =>
        {
            if (ScreensaverGrid.IsVisible)
                return;
            if (ScreensaverPolicy.ShouldShow(DateTime.UtcNow - _lastInteractionUtc, IsOperationInProgress()))
                ShowScreensaver();
        };
        _idleTimer.Start();
    }

    private void ShowScreensaver()
    {
        if (ScreensaverGrid.IsVisible)
            return;
        ScreensaverGrid.IsVisible = true;
        _screensaverAnimationStart = Environment.TickCount64;
        SetScreensaverPromptScale(1);
        if (_screensaverHaloTimer is null)
        {
            _screensaverHaloTimer = new UiTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _screensaverHaloTimer.Tick += (_, _) =>
            {
                if (!ScreensaverGrid.IsVisible)
                    return;
                var t = (Environment.TickCount64 - _screensaverAnimationStart) / 1000.0;
                ScreensaverHaloOuter.Opacity = 0.45 + 0.20 * Math.Sin(t * 0.7);
                ScreensaverHaloInner.Opacity = 0.35 + 0.25 * Math.Sin(t * 1.1 + 1.3);
                // Gentle breathing scale: always visible (no opacity flicker).
                SetScreensaverPromptScale(1.0 + 0.07 * (0.5 - 0.5 * Math.Cos(t * 1.6)));
            };
        }
        _screensaverHaloTimer.Start();
    }

    private void SetScreensaverPromptScale(double scale)
    {
        if (ScreensaverPromptText.RenderTransform is ScaleTransform transform)
        {
            transform.ScaleX = scale;
            transform.ScaleY = scale;
        }
    }

    private void HideScreensaver()
    {
        ScreensaverGrid.IsVisible = false;
        _screensaverHaloTimer?.Stop();
        SetScreensaverPromptScale(1);
        ResetIdleTimer();
    }

    private void OnScreensaverDismiss(object? sender, PointerPressedEventArgs e)
    {
        HideScreensaver();
        e.Handled = true;
    }

    private async Task TeardownBoothAsync()
    {
        CameraManager.OnHardwareChanged -= OnHardwareChanged;
        UpdateChecker.UpdateAvailable -= OnUpdateAvailable;
        Localizer.Instance.LanguageChanged -= OnLanguageChanged;
        _printQuota.Changed -= OnPrintQuotaChanged;
        _idleTimer?.Stop();
        _idleTimer = null;
        _printerStatusTimer?.Stop();
        _printerStatusTimer = null;
        _screensaverHaloTimer?.Stop();
        _screensaverHaloTimer = null;
        _processingSpinTimer?.Stop();
        _processingSpinTimer = null;
        _watchdogTimer?.Stop();
        _reconnectCts?.Cancel();

        if (_activeCamera is not null)
        {
            _activeCamera.FrameReady -= OnCameraFrameReady;
            _activeCamera.StatusChanged -= OnCameraStatusChanged;
            await _activeCamera.DisposeAsync();
        }
    }
}
