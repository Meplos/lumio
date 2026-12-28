using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Lumio.App.Services;
using Lumio.App.Views;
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

namespace Lumio.App;

public partial class MainWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly EventStorage _storage;
    private readonly CameraManager _cameraManager;
    private readonly PhotoCaptureWorkflow _workflow;
    private readonly FrameStore _frameStore;
    private string? _lastRandomFrameId;
    private readonly SelphyPrintService _printService;
    private readonly PrintQuotaService _printQuota;
    private readonly PrinterAvailabilityTracker _printerAvailability = new();
    private DispatcherTimer? _printerStatusTimer;
    private int _isCheckingPrinterStatus;
    private bool _showingPrinterStatusFeedback;
    private bool _isGalleryPrinting;

    private readonly DateTime _startedAt = DateTime.UtcNow;
    private readonly AdminTapPolicy _adminTapPolicy;
    private DateTime _lastInteractionUtc = DateTime.UtcNow;
    private DispatcherTimer? _idleTimer;
    private DispatcherTimer? _screensaverHaloTimer;
    private DispatcherTimer? _processingSpinTimer;
    private double _processingSpinAngle;
    private long _screensaverAnimationStart;
    private int _selectedCopies = 1;
    private bool _reviewCanPrint;
    private bool _isReviewPrinting;
    private bool _adminDialogOpen;

    private ICameraService? _activeCamera;
    private WriteableBitmap? _liveBitmap;
    private DispatcherTimer? _reviewTimer;
    private int _reviewSecondsLeft;
    private bool _isCapturing;
    private byte[]? _lastResultJpeg;
    private string? _lastResultFilePath;
    private BoothMode _activeMode = BoothMode.SinglePhoto;
    private BoothTemplate _activeTemplate;

    // Dedicated Native GIF Players
    private readonly GifPlayer _reviewGifPlayer;
    private readonly GifPlayer _galleryGifPlayer;
    private readonly GifPlayer _cornerGifPlayer;

    // Gallery state
    private List<string> _galleryPhotos = [];
    private int _galleryCurrentIndex;

    // Resilient Auto-Reconnect & Watchdog
    private DateTime _lastFrameReceivedTime = DateTime.MinValue;
    private DispatcherTimer? _frameWatchdogTimer;
    private readonly object _reconnectLock = new();
    private CancellationTokenSource? _reconnectCts;
    private bool _isReconnecting;

    public MainWindow(
        SettingsService settingsService,
        EventStorage storage,
        CameraManager cameraManager,
        PhotoCaptureWorkflow workflow,
        SelphyPrintService? printService = null)
    {
        InitializeComponent();

        _reviewGifPlayer = new GifPlayer(ReviewImageControl);
        _galleryGifPlayer = new GifPlayer(GalleryMainImage);
        _cornerGifPlayer = new GifPlayer(CornerThumbnailImage);

        _settingsService = settingsService;
        _storage = storage;
        _cameraManager = cameraManager;
        _workflow = workflow;
        _frameStore = new FrameStore();
        _printService = printService ?? new SelphyPrintService();
        _printQuota = new PrintQuotaService();
        _adminTapPolicy = new AdminTapPolicy(_startedAt);
        _printQuota.Changed += (_, _) => Dispatcher.InvokeAsync(() =>
        {
            UpdateReviewPrintControls();
            UpdateGalleryPrintVisibility();
        });

        _activeTemplate = BuiltInTemplates.CreateForMode(BoothMode.SinglePhoto);

        _settingsService.Changed += OnSettingsChanged;
        ApplySettings(_settingsService.Current);
        UpdateModeSelectorButtons();

        Loaded += OnLoaded;
        Closing += OnClosing;
        SizeChanged += OnWindowSizeChanged;
        PreviewMouseDown += (_, _) => _lastInteractionUtc = DateTime.UtcNow;
        PreviewTouchDown += (_, _) => _lastInteractionUtc = DateTime.UtcNow;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateCornerGalleryThumbnail();
        UpdateChecker.UpdateAvailable += release => Dispatcher.InvokeAsync(() => ShowUpdateBanner(release));
        Localizer.Instance.LanguageChanged += (_, _) => Dispatcher.InvokeAsync(OnLanguageChanged);
        ShowUpdateBanner(UpdateChecker.AvailableUpdate);
        UpdateChecker.StartPeriodicCheck();

        ResetIdleTimer();
        StartIdleWatcher();
        _printerStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _printerStatusTimer.Tick += async (_, _) => await RefreshPrinterStatusAsync();
        _printerStatusTimer.Start();
        await InitializeCameraAsync();
        StartFrameWatchdog();

        // Warm up printer spooler RPC and storage/USB cache in background without blocking UI
        _ = Task.Run(() =>
        {
            try { SelphyPrintService.GetInstalledPrinters(); } catch { }
            try { UsbDriveDetector.DetectDrives(); } catch { }
        });
    }

    private async Task InitializeCameraAsync(bool isReconnect = false)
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

            CameraStatusIndicator.Fill = (Brush)FindResource("WarningBrush");
            CameraStatusText.Text = isReconnect ? L.T("Status.Reconnect") : L.T("Status.ConnectingShort");

            _activeCamera = await _cameraManager.GetCameraAsync(_settingsService.Current);
            _activeCamera.FrameReady += OnCameraFrameReady;
            _activeCamera.StatusChanged += OnCameraStatusChanged;

            if (LiveViewNeeded)
            {
                await _activeCamera.StartLiveViewAsync();
            }
            else
            {
                // Battery saver: camera stays connected but idle until the next countdown
                await _activeCamera.StopLiveViewAsync();
                LiveViewImageControl.Source = null;
            }

            _lastFrameReceivedTime = DateTime.UtcNow;

            if (_cameraManager.FallbackReason is not null)
            {
                CameraStatusIndicator.Fill = (Brush)FindResource("AccentOrangeBrush");
                CameraStatusText.Text = L.T("Status.CameraNotice");
                CameraStatusText.ToolTip = _cameraManager.FallbackReason;
            }
            else
            {
                CameraStatusIndicator.Fill = (Brush)FindResource("SuccessBrush");
                CameraStatusText.Text = _activeCamera.DisplayName;
                CameraStatusText.ToolTip = _activeCamera.DisplayName;
            }
        }
        catch (Exception ex)
        {
            CameraStatusIndicator.Fill = (Brush)FindResource("DangerBrush");
            CameraStatusText.Text = L.T("Status.DisconnectedShort");

            if (!isReconnect)
            {
                MessageBox.Show(this, L.F("Error.CameraInitFailed", ex.Message), L.T("Common.Error"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void StartFrameWatchdog()
    {
        _frameWatchdogTimer?.Stop();
        _frameWatchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _frameWatchdogTimer.Tick += (s, e) =>
        {
            if (_isCapturing || !LiveViewNeeded || ReviewGrid.Visibility == Visibility.Visible || GalleryOverlayGrid.Visibility == Visibility.Visible)
                return;

            if (_activeCamera is not null && _activeCamera is not SimulatedCamera && _activeCamera.Status == CameraStatus.Connected && !_isReconnecting)
            {
                if (_lastFrameReceivedTime != DateTime.MinValue && (DateTime.UtcNow - _lastFrameReceivedTime) > TimeSpan.FromSeconds(12))
                {
                    TriggerAutoReconnect(L.T("Reconnect.NoFrames"));
                }
            }
        };
        _frameWatchdogTimer.Start();
    }

    private void TriggerAutoReconnect(string reason)
    {
        lock (_reconnectLock)
        {
            if (_isCapturing || _isReconnecting)
                return;

            _isReconnecting = true;
            _reconnectCts?.Cancel();
            _reconnectCts = new CancellationTokenSource();
        }

        var token = _reconnectCts.Token;

        Dispatcher.InvokeAsync(() =>
        {
            CameraStatusIndicator.Fill = (Brush)FindResource("AccentOrangeBrush");
            CameraStatusText.Text = L.T("Status.Reconnect");
            CameraStatusText.ToolTip = L.F("Status.ReconnectReason", reason);
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500, token);

                // Try reconnecting up to 2 times, never infinite loop
                for (int attempt = 0; attempt < 2 && !token.IsCancellationRequested; attempt++)
                {
                    bool reconnected = false;
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        try
                        {
                            await InitializeCameraAsync(isReconnect: true);
                            if (_activeCamera?.Status == CameraStatus.Connected && _cameraManager.FallbackReason is null)
                            {
                                reconnected = true;
                            }
                        }
                        catch
                        {
                            // Ignore during background auto-reconnect
                        }
                    });

                    if (reconnected)
                    {
                        break;
                    }

                    await Task.Delay(3000, token);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                lock (_reconnectLock)
                {
                    _isReconnecting = false;
                }
            }
        }, token);
    }

    private void OnCameraFrameReady(object? sender, LiveViewFrame frame)
    {
        _lastFrameReceivedTime = DateTime.UtcNow;
        _firstLiveViewFrame?.TrySetResult();
        if (!LiveViewNeeded)
            return;

        if (_isReconnecting)
        {
            lock (_reconnectLock)
            {
                _isReconnecting = false;
                _reconnectCts?.Cancel();
            }
        }

        Dispatcher.InvokeAsync(() =>
        {
            if (_isCapturing && ReviewGrid.Visibility == Visibility.Visible)
                return;

            // A frame queued while the capture session ended must not stay on screen as background
            if (!LiveViewNeeded)
                return;

            if (GalleryOverlayGrid.Visibility == Visibility.Visible)
                return;

            if (frame.Format == FrameFormat.Jpeg)
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.StreamSource = new MemoryStream(frame.Data);
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();
                LiveViewImageControl.Source = bi;
                return;
            }

            if (_liveBitmap is null || _liveBitmap.PixelWidth != frame.Width || _liveBitmap.PixelHeight != frame.Height)
            {
                _liveBitmap = new WriteableBitmap(
                    frame.Width,
                    frame.Height,
                    96,
                    96,
                    PixelFormats.Bgr32,
                    null);
                LiveViewImageControl.Source = _liveBitmap;
            }

            var rect = new Int32Rect(0, 0, frame.Width, frame.Height);
            _liveBitmap.WritePixels(rect, frame.Data, frame.Stride, 0);
        }, DispatcherPriority.Render);
    }

    private void OnCameraStatusChanged(object? sender, CameraStatus status)
    {
        Dispatcher.InvokeAsync(() =>
        {
            switch (status)
            {
                case CameraStatus.Connected:
                    CameraStatusIndicator.Fill = (Brush)FindResource("SuccessBrush");
                    CameraStatusText.Text = _activeCamera?.DisplayName ?? L.T("Status.Connected");
                    break;
                case CameraStatus.Connecting:
                    CameraStatusIndicator.Fill = (Brush)FindResource("WarningBrush");
                    CameraStatusText.Text = L.T("Status.ConnectingDots");
                    break;
                case CameraStatus.Error:
                case CameraStatus.Disconnected:
                default:
                    CameraStatusIndicator.Fill = (Brush)FindResource("AccentOrangeBrush");
                    CameraStatusText.Text = L.T("Status.Reconnecting");
                    TriggerAutoReconnect(L.F("Reconnect.Status", status));
                    break;
            }
        });
    }

    private void ApplySettings(BoothSettings settings)
    {
        WpfThemeApplier.Apply(settings.ThemeId);
        if (ActualWidth > 0 && ActualHeight > 0)
            UpdateBackdrop(new Size(ActualWidth, ActualHeight));
        EventTitleText.Text = settings.EventName.ToUpperInvariant();
        LiveViewScaleTransform.ScaleX = settings.MirrorLiveView ? -1 : 1;
        UpdateModeSelectorButtons();
        UpdateCornerGalleryThumbnail();
        UpdateReviewPrintControls();
    }

    private void OnSettingsChanged(object? sender, BoothSettings newSettings)
    {
        Dispatcher.InvokeAsync(async () =>
        {
            ApplySettings(newSettings);
            UpdateBackdrop(new Size(ActualWidth, ActualHeight));
            await InitializeCameraAsync();
        });
    }

    private void OnSelectModeSingleClick(object sender, RoutedEventArgs e) => SetMode(BoothMode.SinglePhoto);

    private void OnSelectModeStripClick(object sender, RoutedEventArgs e) => SetMode(BoothMode.CollageStrip);

    private void OnSelectModeGifClick(object sender, RoutedEventArgs e) => SetMode(BoothMode.Gif);

    private void OnSelectModeBoomerangClick(object sender, RoutedEventArgs e) => SetMode(BoothMode.Boomerang);

    private void OnSelectModeVideoClick(object sender, RoutedEventArgs e) => SetMode(BoothMode.VideoMessage);

    private void SetMode(BoothMode mode)
    {
        _activeMode = mode;
        // The capture mode is authoritative; previous template-selection settings must never override it.
        _activeTemplate = BuiltInTemplates.CreateForMode(mode);
        UpdateModeSelectorButtons();
    }

    private void UpdateModeSelectorButtons()
    {
        var settings = _settingsService.Current;
        ModeSingleButton.Visibility = settings.EnableSinglePhoto ? Visibility.Visible : Visibility.Collapsed;
        ModeStripButton.Visibility = settings.EnableDoubleStrip ? Visibility.Visible : Visibility.Collapsed;
        ModeGifButton.Visibility = settings.EnableGif ? Visibility.Visible : Visibility.Collapsed;
        ModeBoomerangButton.Visibility = settings.EnableBoomerang ? Visibility.Visible : Visibility.Collapsed;
        ModeVideoButton.Visibility = settings.EnableVideoMessages ? Visibility.Visible : Visibility.Collapsed;

        if (!settings.IsModeEnabled(_activeMode))
        {
            var fallback = new[] { BoothMode.SinglePhoto, BoothMode.CollageStrip, BoothMode.Gif, BoothMode.Boomerang, BoothMode.VideoMessage }
                .Cast<BoothMode?>()
                .FirstOrDefault(mode => settings.IsModeEnabled(mode!.Value));
            if (fallback is { } next)
            {
                SetMode(next);
                return;
            }
        }

        var accentBrush = (Brush)FindResource("AccentBrush");
        var highlightBrush = (Brush)FindResource("AccentOrangeBrush");
        var glassBorderBrush = (Brush)FindResource("GlassBorderBrush");
        var primaryText = (Brush)FindResource("TextPrimaryBrush");
        var selectedBackground = (Brush)FindResource("GoldTintBrush");

        void StyleModeButton(Button button, bool selected)
        {
            button.BorderBrush = selected ? accentBrush : glassBorderBrush;
            button.Foreground = selected ? highlightBrush : primaryText;
            button.Background = selected ? selectedBackground : Brushes.Transparent;
            button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Medium;
        }

        StyleModeButton(ModeSingleButton, _activeMode == BoothMode.SinglePhoto);
        StyleModeButton(ModeStripButton, _activeMode == BoothMode.CollageStrip);
        StyleModeButton(ModeGifButton, _activeMode == BoothMode.Gif);
        StyleModeButton(ModeBoomerangButton, _activeMode == BoothMode.Boomerang);
        StyleModeButton(ModeVideoButton, _activeMode == BoothMode.VideoMessage);

        switch (_activeMode)
        {
            case BoothMode.SinglePhoto:
                StartButtonIcon.Data = (Geometry)FindResource("IconCamera");
                StartButtonLabel.Text = L.T("Start.Photo");
                StartSubtitleText.Text = L.T("Main.StartHint");
                break;
            case BoothMode.CollageStrip:
                StartButtonIcon.Data = (Geometry)FindResource("IconFilm");
                StartButtonLabel.Text = L.T("Start.StripWin");
                StartSubtitleText.Text = L.T("Start.HintStrip");
                break;
            case BoothMode.Gif:
                StartButtonIcon.Data = (Geometry)FindResource("IconClapperboard");
                StartButtonLabel.Text = L.T("Start.Gif");
                StartSubtitleText.Text = L.T("Start.HintGif");
                break;
            case BoothMode.Boomerang:
                StartButtonIcon.Data = (Geometry)FindResource("IconRepeat");
                StartButtonLabel.Text = L.T("Start.Boomerang");
                StartSubtitleText.Text = L.T("Start.HintBoomerang");
                break;
            case BoothMode.VideoMessage:
                StartButtonIcon.Data = (Geometry)FindResource("IconVideo");
                StartButtonLabel.Text = L.T("Start.Video");
                StartSubtitleText.Text = L.T("Start.HintVideo");
                break;
        }
    }

    private async void OnStartCaptureClick(object sender, RoutedEventArgs e)
    {
        if (_isCapturing || _activeCamera is null)
            return;

        _isCapturing = true;
        _captureSessionActive = true;
        IdleOverlayGrid.Visibility = Visibility.Collapsed;
        ReviewGrid.Visibility = Visibility.Collapsed;
        CountdownOverlayGrid.Visibility = Visibility.Visible;
        CornerGalleryBorder.Visibility = Visibility.Collapsed;
        SeriesPreviewBorder.Visibility = Visibility.Collapsed;
        CountdownNumberBorder.Visibility = Visibility.Visible;
        PrintStatusFeedbackText.Visibility = Visibility.Collapsed;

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
            MessageBox.Show(this, L.F("Error.CaptureFailed", ex.Message), L.T("Common.Error"), MessageBoxButton.OK, MessageBoxImage.Error);
            StopProcessingAnimation();
            ReturnToIdle();
        }
        finally
        {
            _isCapturing = false;
        }
    }

    private CancellationTokenSource? _videoRecordingCts;

    private async Task RunVideoMessageWorkflowAsync()
    {
        MultiShotStepText.Visibility = Visibility.Collapsed;

        // 1. Countdown: 3... 2... 1...
        for (var r = _settingsService.Current.CountdownSeconds; r > 0; r--)
        {
            ShowCountdownNumber(r.ToString());
            CountdownStatusText.Text = r == 1 ? L.T("Video.GetReady") : L.T("Video.StartingSoon");
            await Task.Delay(1000);
        }

        // 2. Hide countdown overlay and show active video recording overlay
        CountdownOverlayGrid.Visibility = Visibility.Collapsed;
        VideoRecordingOverlayGrid.Visibility = Visibility.Visible;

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
        catch (OperationCanceledException)
        {
        }

        // 3. Processing overlay
        VideoRecordingOverlayGrid.Visibility = Visibility.Collapsed;
        CountdownOverlayGrid.Visibility = Visibility.Visible;
        ShowProcessingGear();
        CountdownStatusText.Text = L.T("Video.Saving");

        var result = await recorder.StopRecordingAsync();

        // 4. Move to event storage
        var extension = Path.GetExtension(result.VideoPath).TrimStart('.');
        var finalPath = await _storage.MoveVideoAsync(result.VideoPath, DateTimeOffset.Now, extension: extension, posterJpeg: result.ThumbnailJpeg);

        _lastResultFilePath = finalPath;
        _lastResultJpeg = result.ThumbnailJpeg;

        ShowReview(finalPath, result.ThumbnailJpeg, isGif: false, isBoomerang: false, isVideo: true);
    }

    private void OnStopRecordingClick(object sender, RoutedEventArgs e)
    {
        _videoRecordingCts?.Cancel();
    }

    private async Task RunBoomerangWorkflowAsync()
    {
        MultiShotStepText.Visibility = Visibility.Collapsed;

        // 1. Countdown: 3... 2... 1...
        for (var r = _settingsService.Current.CountdownSeconds; r > 0; r--)
        {
            ShowCountdownNumber(r.ToString());
            CountdownStatusText.Text = r == 1 ? L.T("Boomerang.GetReadyShort") : L.T("Boomerang.StartingSoon");
            await Task.Delay(1000);
        }

        // 2. Action Burst Capture
        ShowCameraIcon();
        CountdownStatusText.Text = L.T("Boomerang.MoveNow");
        TriggerFlash();

        var burstFrames = new List<LiveViewFrame>();
        var lockObj = new object();
        var lastCapture = DateTime.MinValue;

        void OnBoomerangFrame(object? sender, LiveViewFrame f)
        {
            var now = DateTime.UtcNow;
            lock (lockObj)
            {
                // Capture ~12-16 frames spaced roughly 75ms apart
                if ((now - lastCapture).TotalMilliseconds >= 75 && burstFrames.Count < 16)
                {
                    lastCapture = now;
                    var copyData = f.Data.ToArray();
                    burstFrames.Add(new LiveViewFrame(copyData, f.Format, f.Width, f.Height, f.Stride));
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

        // Resilient fallback if stream was empty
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

        _lastResultFilePath = path;
        _lastResultJpeg = null;
        ShowReview(path, null, isGif: true, isBoomerang: true);
    }

    private async Task RunGifWorkflowAsync()
    {
        const int gifShotsCount = 4;
        var capturedPhotos = new List<byte[]>();

        for (var shotIndex = 1; shotIndex <= gifShotsCount; shotIndex++)
        {
            MultiShotStepText.Visibility = Visibility.Visible;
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
                    var previewBmp = new BitmapImage();
                    previewBmp.BeginInit();
                    previewBmp.CacheOption = BitmapCacheOption.OnLoad;
                    previewBmp.StreamSource = previewStream;
                    previewBmp.EndInit();
                    previewBmp.Freeze();
                    SeriesPreviewImage.Source = previewBmp;
                }

                SeriesPreviewBorder.Visibility = Visibility.Visible;
                CountdownNumberBorder.Visibility = Visibility.Collapsed;
                CountdownStatusText.Text = L.T("Gif.NextPoseIn2");
                await Task.Delay(1500);

                SeriesPreviewBorder.Visibility = Visibility.Collapsed;
                CountdownNumberBorder.Visibility = Visibility.Visible;
            }
        }

        ShowProcessingGear();
        CountdownStatusText.Text = L.T("Gif.Processing");

        var overlay = $"{_settingsService.Current.EventName} · {DateTime.Now:yyyy}";
        var gifBytes = await Task.Run(() => GifEncoder.EncodeFromJpegs(capturedPhotos, frameDelayMs: 250, overlayText: overlay));
        var path = await _storage.SaveGifAsync(gifBytes, DateTimeOffset.Now, prefix: "GIF");

        _lastResultFilePath = path;
        _lastResultJpeg = capturedPhotos[0];
        ShowReview(path, capturedPhotos[0], isGif: true, isBoomerang: false);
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
        string? finalPath = null;

        for (var shotIndex = 1; shotIndex <= totalShots; shotIndex++)
        {
            if (totalShots > 1)
            {
                MultiShotStepText.Visibility = Visibility.Visible;
                MultiShotStepText.Text = L.F("Capture.PhotoOf", shotIndex, totalShots);
            }
            else
            {
                MultiShotStepText.Visibility = Visibility.Collapsed;
            }

            var progress = new Progress<CaptureProgress>(p =>
            {
                switch (p.Stage)
                {
                    case CaptureStage.Countdown:
                        ShowCountdownNumber(p.SecondsRemaining.ToString());
                        CountdownStatusText.Text = p.SecondsRemaining == 1 ? L.T("Capture.Smile") : L.T("Capture.GetReady");
                        break;
                    case CaptureStage.Capturing:
                        ShowCameraIcon();
                        CountdownStatusText.Text = L.T("Capture.HoldStill");
                        TriggerFlash();
                        break;
                    case CaptureStage.Saving:
                        ShowProcessingGear();
                        CountdownStatusText.Text = L.T("Capture.ProcessingShort");
                        break;
                }
            });

            var captureResult = await _workflow.RunAsync(_activeCamera!, _settingsService.Current.CountdownSeconds, progress);
            capturedPhotos.Add(captureResult.Photo.JpegData);
            finalPath = captureResult.FilePath;

            // Between-shots preview and configurable pause
            if (totalShots > 1 && shotIndex < totalShots)
            {
                using (var previewStream = new MemoryStream(captureResult.Photo.JpegData))
                {
                    var previewBmp = new BitmapImage();
                    previewBmp.BeginInit();
                    previewBmp.CacheOption = BitmapCacheOption.OnLoad;
                    previewBmp.StreamSource = previewStream;
                    previewBmp.EndInit();
                    previewBmp.Freeze();
                    SeriesPreviewImage.Source = previewBmp;
                }

                SeriesPreviewBorder.Visibility = Visibility.Visible;
                CountdownNumberBorder.Visibility = Visibility.Collapsed;

                var pauseSeconds = _settingsService.Current.MultiShotPauseSeconds;
                for (var p = pauseSeconds; p > 0; p--)
                {
                    CountdownStatusText.Text = L.F("Capture.NextIn", shotIndex + 1, p);
                    await Task.Delay(1000);
                }

                SeriesPreviewBorder.Visibility = Visibility.Collapsed;
                CountdownNumberBorder.Visibility = Visibility.Visible;
            }
        }

        // Render collage if multi-shot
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

        var renderer = new CollageRenderer();
        var template = BuiltInTemplates.MatchPhotoOrientation(_activeTemplate, capturedPhotos[0]);
        _lastResultJpeg = await Task.Run(() => renderer.Render(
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
            var collage = _lastResultJpeg;
            _lastResultJpeg = await Task.Run(() => BeautyFilter.Apply(collage, strength));
        }

        finalPath = await _storage.SaveCollageAsync(_lastResultJpeg, DateTimeOffset.Now);

        _lastResultFilePath = finalPath;
        ShowReview(finalPath!, _lastResultJpeg, isGif: false, isBoomerang: false);
        if (settings.GuestLooksEnabled)
            ShowLookBar(_lastResultJpeg, finalPath!);

        // Auto-Print: always exactly one copy
        if (_settingsService.Current.AutoPrint && _reviewCanPrint)
        {
            _selectedCopies = 1;
            UpdateReviewPrintControls();
            _ = PrintCurrentPhotoAsync();
        }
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

    private async Task RefreshPrinterStatusAsync(bool force = false)
    {
        if (!force && ReviewGrid.Visibility != Visibility.Visible && GalleryOverlayGrid.Visibility != Visibility.Visible)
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

    private void UpdateReviewPrintControls()
    {
        if (ReviewGrid.Visibility != Visibility.Visible)
            return;

        var printerAvailable = IsPrinterAvailableNow();
        var canPrint = _reviewCanPrint && HasPrintQuotaLeft() && printerAvailable;
        var maxAllowed = _reviewCanPrint ? MaxCopiesAllowedNow() : 0;
        if (_reviewCanPrint && maxAllowed > 0)
            _selectedCopies = Math.Clamp(_selectedCopies, 1, maxAllowed);

        PrintButton.Visibility = canPrint ? Visibility.Visible : Visibility.Collapsed;
        CopiesPanel.Visibility = _reviewCanPrint && maxAllowed > 0 && printerAvailable ? Visibility.Visible : Visibility.Collapsed;
        PrintButton.IsEnabled = canPrint && !_isReviewPrinting;
        ReviewDoneButton.IsEnabled = !_isReviewPrinting;

        if (_reviewCanPrint && maxAllowed <= 0)
        {
            PrintStatusFeedbackText.Text = L.T("Review.QuotaReached");
            PrintStatusFeedbackText.Visibility = Visibility.Visible;
            _showingPrinterStatusFeedback = false;
        }
        else if (_reviewCanPrint && !printerAvailable)
        {
            PrintStatusFeedbackText.Text = PrinterStatusMessage();
            PrintStatusFeedbackText.Visibility = Visibility.Visible;
            _showingPrinterStatusFeedback = true;
        }
        else if (_showingPrinterStatusFeedback && !_isReviewPrinting)
        {
            PrintStatusFeedbackText.Visibility = Visibility.Collapsed;
            _showingPrinterStatusFeedback = false;
        }

        var copies = Math.Max(1, maxAllowed);
        CopiesCountText.Text = _selectedCopies.ToString();
        CopiesMinusButton.IsEnabled = _selectedCopies > 1 && !_isReviewPrinting;
        CopiesPlusButton.IsEnabled = _selectedCopies < copies && !_isReviewPrinting;
    }

    private void OnCopiesMinusClick(object sender, RoutedEventArgs e)
    {
        if (_selectedCopies > 1)
            _selectedCopies--;
        _lastInteractionUtc = DateTime.UtcNow;
        _reviewSecondsLeft = Math.Max(_reviewSecondsLeft, _settingsService.Current.ReviewSeconds);
        UpdateReviewTimerText();
        UpdateReviewPrintControls();
    }

    private void OnCopiesPlusClick(object sender, RoutedEventArgs e)
    {
        if (_selectedCopies < MaxCopiesAllowedNow())
            _selectedCopies++;
        _lastInteractionUtc = DateTime.UtcNow;
        _reviewSecondsLeft = Math.Max(_reviewSecondsLeft, _settingsService.Current.ReviewSeconds);
        UpdateReviewTimerText();
        UpdateReviewPrintControls();
    }

    private void TriggerFlash()
    {
        var anim = new DoubleAnimation
        {
            From = 0.9,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(400),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        FlashBorder.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private void ShowReview(string filePath, byte[]? jpegBytes, bool isGif, bool isBoomerang, bool isVideo = false)
    {
        HideLookBar();
        StopProcessingAnimation();
        CountdownOverlayGrid.Visibility = Visibility.Collapsed;
        VideoRecordingOverlayGrid.Visibility = Visibility.Collapsed;

        if (isVideo)
        {
            _reviewGifPlayer.Stop();
            if (jpegBytes is not null)
            {
                using var stream = new MemoryStream(jpegBytes);
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
                bitmap.Freeze();
                ReviewImageControl.Source = bitmap;
            }
            PrintButton.Visibility = Visibility.Collapsed;
            ReviewStatusTitleText.Text = L.T("Review.VideoSaved");
            _reviewCanPrint = false;
        }
        else if (isGif)
        {
            _reviewGifPlayer.Play(filePath);
            PrintButton.Visibility = Visibility.Collapsed;
            ReviewStatusTitleText.Text = isBoomerang ? L.T("Review.BoomerangSaved") : L.T("Review.GifSaved");
            _reviewCanPrint = false;
        }
        else
        {
            _reviewGifPlayer.Stop();
            using var stream = jpegBytes is not null
                ? (Stream)new MemoryStream(jpegBytes)
                : new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();

            ReviewImageControl.Source = bitmap;
            PrintButton.Visibility = Visibility.Visible;
            ReviewStatusTitleText.Text = L.T("Review.Saved");
            _reviewCanPrint = true;
        }

        _selectedCopies = 1;
        PrintStatusFeedbackText.Visibility = Visibility.Collapsed;
        _showingPrinterStatusFeedback = false;
        ReviewGrid.Visibility = Visibility.Visible;
        UpdateReviewPrintControls();
        _ = RefreshPrinterStatusAsync(force: true);

        _reviewSecondsLeft = _settingsService.Current.ReviewSeconds;
        UpdateReviewTimerText();

        _reviewTimer?.Stop();
        _reviewTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _reviewTimer.Tick += (_, _) =>
        {
            if (_isReviewPrinting)
                return;
            _reviewSecondsLeft--;
            if (_reviewSecondsLeft <= 0)
            {
                _reviewTimer.Stop();
                ReturnToIdle();
            }
            else
            {
                UpdateReviewTimerText();
            }
        };
        _reviewTimer.Start();
    }

    // ==================== LOOKS (GUEST FILTERS) ====================

    private byte[]? _lookBaseJpeg;
    private string? _lookTargetPath;
    private int _lookVersion;
    private const int MinLookReviewSeconds = 20;
    private static readonly Thickness ReviewImageMargin = new(40, 60, 40, 140);
    private const double LookBarHeight = 130;

    private void ShowLookBar(byte[] baseJpeg, string savedPath)
    {
        _lookVersion++;
        _lookBaseJpeg = baseJpeg;
        _lookTargetPath = savedPath;
        LookButtonsPanel.Children.Clear();
        LookBar.Visibility = Visibility.Visible;
        ReviewImageControl.Margin = new Thickness(ReviewImageMargin.Left, ReviewImageMargin.Top, ReviewImageMargin.Right, ReviewImageMargin.Bottom + LookBarHeight);

        var previews = new List<(PhotoLook Look, Image Image)>();
        foreach (var (look, name) in PhotoLooks.All)
        {
            var image = new Image { Width = 96, Height = 66, Stretch = Stretch.UniformToFill };
            var panel = new StackPanel();
            panel.Children.Add(new Border { CornerRadius = new CornerRadius(2), ClipToBounds = true, Child = image });
            panel.Children.Add(new TextBlock
            {
                Text = name,
                FontFamily = (FontFamily)FindResource("BodyFont"),
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                Foreground = (Brush)FindResource("TextPrimaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 5, 0, 0),
            });

            var button = new Button
            {
                Content = panel,
                Tag = look,
                Padding = new Thickness(4),
                Margin = new Thickness(4, 0, 4, 0),
                Background = (Brush)FindResource("GlassBrush"),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
            };
            button.Click += (_, _) => _ = SelectLookAsync(look);
            previews.Add((look, image));
            LookButtonsPanel.Children.Add(button);
        }
        HighlightLook(PhotoLook.Original);

        // Picking a look takes a moment: at least 20 s while the looks are offered
        _reviewSecondsLeft = Math.Max(_reviewSecondsLeft, MinLookReviewSeconds);
        UpdateReviewTimerText();

        // Previews from a small copy: decoding the full collage six times would be slow
        var version = _lookVersion;
        _ = Task.Run(() =>
        {
            try
            {
                var small = PhotoLooks.Preview(baseJpeg, PhotoLook.Original, 220);
                foreach (var (look, image) in previews)
                {
                    var bytes = PhotoLooks.Preview(small, look, 192);
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (version == _lookVersion)
                            image.Source = LoadBitmap(bytes);
                    });
                }
            }
            catch { }
        });
    }

    private void HideLookBar()
    {
        _lookVersion++;
        _lookBaseJpeg = null;
        LookBar.Visibility = Visibility.Collapsed;
        ReviewImageControl.Margin = ReviewImageMargin;
    }

    private void HighlightLook(PhotoLook selected)
    {
        foreach (var button in LookButtonsPanel.Children.OfType<Button>())
        {
            button.BorderBrush = button.Tag is PhotoLook look && look == selected
                ? (Brush)FindResource("AccentBrush")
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

        // Give guests time to look at it
        _reviewSecondsLeft = Math.Max(_settingsService.Current.ReviewSeconds, MinLookReviewSeconds);
        UpdateReviewTimerText();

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

        _lastResultJpeg = result;
        ReviewImageControl.Source = LoadBitmap(result);

        try
        {
            await File.WriteAllBytesAsync(path, result);
            EventStorage.NotifyFileSaved(path);
            UpdateCornerGalleryThumbnail();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Saving look failed: {ex.Message}");
        }
    }

    private void UpdateReviewTimerText()
    {
        ReviewTimerText.Text = L.F("Review.BackInSeconds", _reviewSecondsLeft);
    }

    private void OnDoneReviewClick(object sender, RoutedEventArgs e)
    {
        StopProcessingAnimation();
        _reviewTimer?.Stop();
        ReturnToIdle();
    }

    private void OnPrintPhotoClick(object sender, RoutedEventArgs e)
    {
        _lastInteractionUtc = DateTime.UtcNow;
        _reviewSecondsLeft = Math.Max(_reviewSecondsLeft, _settingsService.Current.ReviewSeconds);
        UpdateReviewTimerText();
        _ = PrintCurrentPhotoAsync();
    }

    private async Task PrintCurrentPhotoAsync()
    {
        if (_lastResultJpeg is null || _isReviewPrinting || !_reviewCanPrint)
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

            PrintStatusFeedbackText.Visibility = Visibility.Visible;
            PrintStatusFeedbackText.Text = L.T("Print.SendingSelphy");
            _showingPrinterStatusFeedback = false;
            for (var i = 0; i < requested; i++)
            {
                // One sheet per call (double strip sheet = one print).
                if (!_printQuota.CanPrint(1, settings.PrintQuotaLimit, settings.PrintQuotaEnabled))
                    break;
                await _printService.PrintPhotoAsync(_lastResultJpeg, settings.SelectedPrinter, copies: 1, borderless: settings.BorderlessPrint);
                // Only accepted jobs are counted; a failed print never uses quota.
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
                    PrintStatusFeedbackText.Visibility = Visibility.Visible;
                    _showingPrinterStatusFeedback = false;
                }
                else if (printed < requested)
                {
                    PrintStatusFeedbackText.Text = L.F("Print.QuotaPartial", printed, requested);
                    PrintStatusFeedbackText.Visibility = Visibility.Visible;
                    _showingPrinterStatusFeedback = false;
                }
                else
                {
                    PrintStatusFeedbackText.Text = L.T("Print.SentPrinter");
                    PrintStatusFeedbackText.Visibility = Visibility.Visible;
                    _showingPrinterStatusFeedback = false;
                }
            }
            UpdateReviewPrintControls();
            if (error is not null)
                _ = RefreshPrinterStatusAsync(force: true);
            if (ReviewGrid.IsVisible)
            {
                _reviewSecondsLeft = Math.Max(_reviewSecondsLeft, _settingsService.Current.ReviewSeconds);
                UpdateReviewTimerText();
            }
        }
    }

    // ==================== BATTERY SAVER LIVE VIEW ====================

    /// <summary>From the start of a capture until the booth is back on the start screen.</summary>
    private bool _captureSessionActive;
    private TaskCompletionSource? _firstLiveViewFrame;

    /// <summary>The live view runs permanently, or only during a capture session in battery saver mode.</summary>
    private bool LiveViewNeeded => !_settingsService.Current.LiveViewOnlyDuringCapture || _captureSessionActive;

    private async Task StartCaptureLiveViewAsync()
    {
        if (_activeCamera is null)
            return;

        MultiShotStepText.Visibility = Visibility.Collapsed;
        ShowCameraIcon();
        CountdownStatusText.Text = L.T("Capture.Preparing");

        _firstLiveViewFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _lastFrameReceivedTime = DateTime.UtcNow;
        await _activeCamera.StartLiveViewAsync();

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
        _liveBitmap = null;
        _ = Task.Run(async () =>
        {
            try { await camera.StopLiveViewAsync(); } catch { }
        });
    }

    /// <summary>
    /// Live view fills a landscape screen; on a portrait screen the whole camera frame is shown across the
    /// full width, otherwise only a narrow middle strip of the (landscape) photo would be visible.
    /// </summary>
    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var portrait = e.NewSize.Height > e.NewSize.Width;
        LiveViewImageControl.Stretch = portrait ? Stretch.Uniform : Stretch.UniformToFill;

        UpdateBackdrop(e.NewSize);
    }


    private (int Width, int Height) _backdropPixels;
    private int _backdropGeneration;
    private string? _backdropAccentKey;

    /// <summary>
    /// Renders the party backdrop in the window's real pixel resolution (incl. Windows display scaling, up to 4K),
    /// so the light strings and bulbs stay crisp in fullscreen. Only re-rendered when the orientation or the active
    /// theme accents change, or the window got noticeably bigger.
    /// </summary>
    private void UpdateBackdrop(Size size)
    {
        if (size.Width <= 0 || size.Height <= 0)
            return;

        const double MaxLongSide = 3840;
        var dpi = VisualTreeHelper.GetDpi(this);
        var pixelWidth = size.Width * Math.Max(1, dpi.DpiScaleX);
        var pixelHeight = size.Height * Math.Max(1, dpi.DpiScaleY);
        var cap = Math.Min(1, MaxLongSide / Math.Max(pixelWidth, pixelHeight));
        var width = Math.Max(16, (int)(pixelWidth * cap));
        var height = Math.Max(16, (int)(pixelHeight * cap));

        var accents = GetThemeAccents();
        var accentKey = string.Join(",", accents.Select(color => color.ToString()));
        var sameOrientation = (width > height) == (_backdropPixels.Width > _backdropPixels.Height);
        if (sameOrientation
            && accentKey == _backdropAccentKey
            && Math.Max(width, height) <= Math.Max(_backdropPixels.Width, _backdropPixels.Height) * 1.1)
            return;
        _backdropPixels = (width, height);
        _backdropAccentKey = accentKey;

        var generation = ++_backdropGeneration;
        _ = Task.Run(() =>
        {
            try
            {
                var (background, bulbsA, bulbsB) = PartyScene.RenderLayeredPng(width, height, accents);
                Dispatcher.InvokeAsync(() =>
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

    /// <summary>XAML texts follow the language by binding; texts set in code are set again here.</summary>
    private void OnLanguageChanged()
    {
        UpdateModeSelectorButtons();
        UpdateCornerGalleryThumbnail();
        ShowUpdateBanner(UpdateChecker.AvailableUpdate);
        if (_activeCamera is { Status: CameraStatus.Connected } camera)
            CameraStatusText.Text = camera.DisplayName;
    }

    private void ShowUpdateBanner(ReleaseInfo? release)
    {
        UpdateBanner.Visibility = release is not null && !UpdateChecker.IsDismissed(release) ? Visibility.Visible : Visibility.Collapsed;
        if (release is not null)
            UpdateBannerText.Text = L.F("Update.AvailableVersionIcon", release.DisplayVersion);
    }

    private void OnDismissUpdateClick(object sender, RoutedEventArgs e)
    {
        UpdateBanner.Visibility = Visibility.Collapsed;
        if (UpdateChecker.AvailableUpdate is { } release)
            UpdateChecker.Dismiss(release);
    }

    private static BitmapImage LoadBitmap(byte[] png)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = new MemoryStream(png);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>Accent colors of the active WPF theme, used to tint the party garlands.</summary>
    private SKColor[] GetThemeAccents()
    {
        var colors = new List<SKColor>();
        void AddColor(System.Windows.Media.Color color)
        {
            var skColor = new SKColor(color.R, color.G, color.B, color.A);
            if (colors.All(existing => existing != skColor))
                colors.Add(skColor);
        }

        foreach (var key in new[] { "AccentGradientBrush", "AccentVioletBrush", "AccentPinkBrush", "AccentBrush", "AccentOrangeBrush" })
        {
            switch (TryFindResource(key))
            {
                case SolidColorBrush solid:
                    AddColor(solid.Color);
                    break;
                case GradientBrush gradient:
                    foreach (var stop in gradient.GradientStops)
                        AddColor(stop.Color);
                    break;
            }
        }

        return colors.Count > 0 ? colors.ToArray() : PartyScene.DefaultAccents.ToArray();
    }

    private bool _bulbAnimationRunning;

    /// <summary>Lets the fairy lights breathe by gently fading the two bulb layers against each other (GPU composited).</summary>
    private void StartBulbAnimation()
    {
        if (_bulbAnimationRunning)
            return;
        _bulbAnimationRunning = true;

        AnimateBulbs(IdleBulbsAImage, from: 0.72, to: 1.0, seconds: 3.9);
        AnimateBulbs(IdleBulbsBImage, from: 0.76, to: 1.0, seconds: 4.6);
    }

    private static void AnimateBulbs(UIElement layer, double from, double to, double seconds)
    {
        var animation = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Timeline.SetDesiredFrameRate(animation, 20);
        layer.BeginAnimation(UIElement.OpacityProperty, animation);
    }

    private void ReturnToIdle()
    {
        HideLookBar();
        EndCaptureSession();
        _reviewTimer?.Stop();
        _reviewGifPlayer.Stop();
        ReviewImageControl.Source = null;

        ReviewGrid.Visibility = Visibility.Collapsed;
        CountdownOverlayGrid.Visibility = Visibility.Collapsed;
        VideoRecordingOverlayGrid.Visibility = Visibility.Collapsed;
        IdleOverlayGrid.Visibility = Visibility.Visible;
        PrintButton.IsEnabled = true;
        PrintButtonLabelText.Text = L.T("Review.Print");
        PrintStatusFeedbackText.Visibility = Visibility.Collapsed;
        UpdateCornerGalleryThumbnail();
        ResetIdleTimer();
    }

    // ==================== CORNER GALLERY & GALLERY VIEWER ====================

    private void UpdateCornerGalleryThumbnail()
    {
        try
        {
            if (!_settingsService.Current.EnableGallery)
            {
                _cornerGifPlayer.Stop();
                CornerGalleryBorder.Visibility = Visibility.Collapsed;
                if (GalleryOverlayGrid.Visibility == Visibility.Visible)
                    OnCloseGalleryClick(null!, new RoutedEventArgs());
                return;
            }

            var photos = _storage.GetEventPhotos();
            if (photos.Count == 0)
            {
                _cornerGifPlayer.Stop();
                CornerGalleryBorder.Visibility = Visibility.Collapsed;
                return;
            }

            // Older video messages have no poster image: show the newest item that has a picture
            var latest = photos.FirstOrDefault(p => !IsVideoFile(p) || EventStorage.FindPoster(p) is not null) ?? photos[0];
            var isGif = latest.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
            if (IsVideoFile(latest))
                latest = EventStorage.FindPoster(latest) ?? latest; // poster image saved with the video message

            if (isGif)
            {
                _cornerGifPlayer.Play(latest);
            }
            else
            {
                _cornerGifPlayer.Stop();
                using var fileStream = new FileStream(latest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.DecodePixelWidth = 160; // fast thumbnail
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = fileStream;
                bmp.EndInit();
                bmp.Freeze();
                CornerThumbnailImage.Source = bmp;
            }

            GalleryCountText.Text = photos.Count == 1 ? L.T("Gallery.ItemsOne") : L.F("Gallery.ItemsMany", photos.Count);
            CornerGalleryBorder.Visibility = Visibility.Visible;
        }
        catch
        {
            CornerGalleryBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCornerGalleryClick(object sender, MouseButtonEventArgs e)
    {
        if (!_settingsService.Current.EnableGallery)
            return;
        _galleryPhotos = _storage.GetEventPhotos().ToList();
        if (_galleryPhotos.Count == 0)
            return;

        _galleryCurrentIndex = 0;
        GalleryOverlayGrid.Visibility = Visibility.Visible;
        DisplayGalleryPhoto(_galleryCurrentIndex);
    }

    private void DisplayGalleryPhoto(int index)
    {
        if (index < 0 || index >= _galleryPhotos.Count)
            return;

        var path = _galleryPhotos[index];
        try
        {
            StopGalleryVideo();
            var isGif = path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
            var isVideo = IsVideoFile(path);
            if (isVideo)
            {
                _galleryGifPlayer.Stop();
                var poster = EventStorage.FindPoster(path);
                GalleryMainImage.Source = poster is not null ? LoadBitmap(File.ReadAllBytes(poster)) : null;
                GalleryVideoPlayer.Source = new Uri(path, UriKind.Absolute);
                GalleryVideoPlayer.Visibility = Visibility.Visible;
                GalleryVideoPlayer.Play();
                GalleryPrintButton.IsEnabled = false;
                GalleryPrintButtonLabel.Text = L.T("Gallery.VideoLabel");
            }
            else if (isGif)
            {
                _galleryGifPlayer.Play(path);
                GalleryPrintButton.IsEnabled = false;
                GalleryPrintButtonLabel.Text = L.T("Gallery.GifLabel");
            }
            else
            {
                _galleryGifPlayer.Stop();
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = stream;
                bmp.EndInit();
                bmp.Freeze();

                GalleryMainImage.Source = bmp;
                GalleryPrintButton.IsEnabled = true;
                GalleryPrintButtonLabel.Text = L.T("Gallery.PrintSelphy");
            }

            var canPrint = !isVideo && !isGif && HasPrintQuotaLeft() && IsPrinterAvailableNow();
            GalleryPrintButton.Visibility = canPrint ? Visibility.Visible : Visibility.Collapsed;
            GalleryIndexTitleText.Text = L.F(isVideo ? "Gallery.ItemVideo" : isGif ? "Gallery.ItemAnimation" : "Gallery.ItemPhoto", index + 1, _galleryPhotos.Count);
            GalleryPhotoInfoText.Text = Path.GetFileName(path);
            GalleryPrintStatusText.Visibility = Visibility.Collapsed;
            if (!isVideo && !isGif && HasPrintQuotaLeft() && !IsPrinterAvailableNow())
            {
                GalleryPrintStatusText.Text = PrinterStatusMessage();
                GalleryPrintStatusText.Visibility = Visibility.Visible;
            }
            _ = RefreshPrinterStatusAsync(force: true);
        }
        catch (Exception ex)
        {
            GalleryPhotoInfoText.Text = L.F("Gallery.LoadError", ex.Message);
        }
    }

    private void UpdateGalleryPrintVisibility()
    {
        if (GalleryOverlayGrid.Visibility != Visibility.Visible || _galleryPhotos.Count == 0
            || _galleryCurrentIndex < 0 || _galleryCurrentIndex >= _galleryPhotos.Count || _isGalleryPrinting)
            return;

        var path = _galleryPhotos[_galleryCurrentIndex];
        var isGif = path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
        var isVideo = IsVideoFile(path);
        if (isVideo || isGif)
            return;

        var canPrint = HasPrintQuotaLeft() && IsPrinterAvailableNow();
        GalleryPrintButton.Visibility = canPrint ? Visibility.Visible : Visibility.Collapsed;
        if (canPrint && GalleryPrintStatusText.Visibility == Visibility.Visible && IsPrinterStatusText(GalleryPrintStatusText.Text))
            GalleryPrintStatusText.Visibility = Visibility.Collapsed;
        else if (!canPrint && HasPrintQuotaLeft())
        {
            GalleryPrintStatusText.Text = PrinterStatusMessage();
            GalleryPrintStatusText.Visibility = Visibility.Visible;
        }
    }

    private static bool IsPrinterStatusText(string? text) =>
        !string.IsNullOrEmpty(text)
        && (text == Lumio.Core.Localization.L.T("Print.PrinterOutOfPaper")
            || text == Lumio.Core.Localization.L.T("Print.PrinterPaperJam")
            || text == Lumio.Core.Localization.L.T("Print.PrinterUnavailable"));

    private void OnGalleryNextClick(object sender, RoutedEventArgs e)
    {
        if (_galleryPhotos.Count == 0) return;
        _galleryCurrentIndex = (_galleryCurrentIndex + 1) % _galleryPhotos.Count;
        DisplayGalleryPhoto(_galleryCurrentIndex);
    }

    private void OnGalleryPrevClick(object sender, RoutedEventArgs e)
    {
        if (_galleryPhotos.Count == 0) return;
        _galleryCurrentIndex = (_galleryCurrentIndex - 1 + _galleryPhotos.Count) % _galleryPhotos.Count;
        DisplayGalleryPhoto(_galleryCurrentIndex);
    }

    /// <summary>Deletes the shown gallery item after the delete PIN (by default the admin PIN) was entered.</summary>
    private void OnGalleryDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_galleryPhotos.Count == 0)
            return;
        var file = _galleryPhotos[_galleryCurrentIndex];

        var pinDialog = new AdminPinDialog(
            _settingsService.Current.EffectiveDeletePin,
            title: L.T("Gallery.Delete"),
            subtitle: L.F("Gallery.DeleteSubtitle", Path.GetFileName(file)),
            hint: L.T("Gallery.DeletePinHint"))
        {
            Owner = this,
        };
        if (pinDialog.ShowDialog() != true || !pinDialog.IsAuthenticated)
            return;

        // Release the file: the GIF player / video player keep it open while showing it
        StopGalleryVideo();
        _galleryGifPlayer.Stop();
        GalleryMainImage.Source = null;

        try
        {
            EventStorage.DeleteMedia(file);
        }
        catch (Exception ex)
        {
            DisplayGalleryPhoto(_galleryCurrentIndex);
            GalleryPrintStatusText.Text = L.F("Gallery.DeleteFailed", ex.Message);
            GalleryPrintStatusText.Visibility = Visibility.Visible;
            return;
        }

        _galleryPhotos.RemoveAt(_galleryCurrentIndex);
        UpdateCornerGalleryThumbnail();
        if (_galleryPhotos.Count == 0)
        {
            GalleryOverlayGrid.Visibility = Visibility.Collapsed;
            return;
        }

        _galleryCurrentIndex = Math.Min(_galleryCurrentIndex, _galleryPhotos.Count - 1);
        DisplayGalleryPhoto(_galleryCurrentIndex);
        GalleryPrintStatusText.Text = L.F("Gallery.DeletedIcon", Path.GetFileName(file));
        GalleryPrintStatusText.Visibility = Visibility.Visible;
    }

    private static bool IsVideoFile(string path) =>
        path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".avi", StringComparison.OrdinalIgnoreCase);

    private void StopGalleryVideo()
    {
        GalleryVideoPlayer.Stop();
        GalleryVideoPlayer.Source = null;
        GalleryVideoPlayer.Visibility = Visibility.Collapsed;
    }

    private void OnGalleryVideoEnded(object sender, RoutedEventArgs e)
    {
        GalleryVideoPlayer.Position = TimeSpan.Zero;
        GalleryVideoPlayer.Play();
    }

    private void OnCloseGalleryClick(object sender, RoutedEventArgs e)
    {
        StopGalleryVideo();
        _galleryGifPlayer.Stop();
        GalleryMainImage.Source = null;
        GalleryOverlayGrid.Visibility = Visibility.Collapsed;
        UpdateCornerGalleryThumbnail();
    }

    private async void OnGalleryPrintClick(object sender, RoutedEventArgs e)
    {
        if (_galleryPhotos.Count == 0 || _galleryCurrentIndex < 0 || _galleryCurrentIndex >= _galleryPhotos.Count)
            return;

        var path = _galleryPhotos[_galleryCurrentIndex];
        if (path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            GalleryPrintStatusText.Visibility = Visibility.Visible;
            GalleryPrintStatusText.Text = L.T("Gallery.GifNoPrintPaper");
            return;
        }

        var currentSettings = _settingsService.Current;
        if (!_printQuota.CanPrint(1, currentSettings.PrintQuotaLimit, currentSettings.PrintQuotaEnabled))
        {
            GalleryPrintButton.Visibility = Visibility.Collapsed;
            GalleryPrintStatusText.Visibility = Visibility.Visible;
            GalleryPrintStatusText.Text = L.T("Print.QuotaReachedShort");
            return;
        }

        if (!IsPrinterAvailableNow())
        {
            GalleryPrintButton.Visibility = Visibility.Collapsed;
            GalleryPrintStatusText.Visibility = Visibility.Visible;
            GalleryPrintStatusText.Text = PrinterStatusMessage();
            _ = RefreshPrinterStatusAsync(force: true);
            return;
        }

        _isGalleryPrinting = true;
        GalleryPrintButton.IsEnabled = false;
        GalleryPrintButtonLabel.Text = L.T("Print.Printing");
        GalleryPrintStatusText.Visibility = Visibility.Visible;
        GalleryPrintStatusText.Text = L.T("Print.SendingSelphy");

        try
        {
            var bytes = await File.ReadAllBytesAsync(path);
            await _printService.PrintPhotoAsync(bytes, currentSettings.SelectedPrinter, copies: 1, borderless: currentSettings.BorderlessPrint);
            _printerAvailability.ReportPrintSuccess();
            _printQuota.RecordPrintedSheets(1);
            GalleryPrintStatusText.Text = L.T("Print.SentSelphyOk");
            GalleryPrintButtonLabel.Text = L.T("Print.Printed");
        }
        catch (Exception ex)
        {
            _printerAvailability.ReportPrintFailure(DateTime.UtcNow);
            GalleryPrintStatusText.Text = L.F("Print.Error", ex.Message);
            GalleryPrintButtonLabel.Text = L.T("Gallery.PrintSelphy");
            GalleryPrintButton.IsEnabled = true;
        }
        finally
        {
            _isGalleryPrinting = false;
            GalleryPrintButton.Visibility = HasPrintQuotaLeft() && IsPrinterAvailableNow() ? Visibility.Visible : Visibility.Collapsed;
            if (!IsPrinterAvailableNow())
                _ = RefreshPrinterStatusAsync(force: true);
        }
    }

    private void OnCameraStatusClick(object sender, MouseButtonEventArgs e)
    {
        if (_cameraManager.FallbackReason is not null)
        {
            MessageBox.Show(this, _cameraManager.FallbackReason, L.T("Camera.InfoTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (_activeCamera is not null)
        {
            MessageBox.Show(this, L.F("Camera.InfoText", _activeCamera.DisplayName, _activeCamera.Status), L.T("Camera.InfoTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void OnAboutClick(object sender, RoutedEventArgs e)
    {
        var aboutDialog = new AboutDialog
        {
            Owner = this
        };
        aboutDialog.ShowDialog();
    }

    private void OnAdminTapZoneClick(object sender, MouseButtonEventArgs e)
    {
        _lastInteractionUtc = DateTime.UtcNow;
        if (!_adminTapPolicy.RegisterTap(DateTime.UtcNow))
            return;
        e.Handled = true;
        OpenAdminMenu();
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        _lastInteractionUtc = DateTime.UtcNow;
        // Secret shortcut: Esc or Ctrl+A opens Admin PIN dialog
        if (e.Key == Key.Escape || (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control))
        {
            OpenAdminMenu();
            e.Handled = true;
        }
        else if (GalleryOverlayGrid.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Left)
            {
                OnGalleryPrevClick(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (e.Key == Key.Right)
            {
                OnGalleryNextClick(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }
    }

    private async void OpenAdminMenu()
    {
        if (_adminDialogOpen)
            return;
        HideScreensaver();
        _adminDialogOpen = true;
        ResetIdleTimer();

        var pinDialog = new AdminPinDialog(_settingsService.Current.AdminPin)
        {
            Owner = this,
        };

        if (pinDialog.ShowDialog() == true && pinDialog.IsAuthenticated)
        {
            var adminDashboard = new AdminDashboardDialog(_settingsService, _storage, _printService, _cameraManager, _printQuota, _frameStore)
            {
                Owner = this,
            };

            adminDashboard.ShowDialog();

            if (adminDashboard.ExitRequested)
            {
                _adminDialogOpen = false;
                Close();
                return;
            }

            SetMode(_activeMode);
            UpdateModeSelectorButtons();
            UpdateCornerGalleryThumbnail();
            UpdateReviewPrintControls();
        }

        _adminDialogOpen = false;
        ResetIdleTimer();
    }


    // ==================== IDLE SCREENSAVER (90 s) ====================

    private void ResetIdleTimer() => _lastInteractionUtc = DateTime.UtcNow;

    private bool IsOperationInProgress() =>
        _adminDialogOpen
        || _isReviewPrinting
        || _isCapturing
        || !IdleOverlayGrid.IsVisible
        || ReviewGrid.IsVisible
        || GalleryOverlayGrid.IsVisible
        || CountdownOverlayGrid.Visibility == Visibility.Visible
        || VideoRecordingOverlayGrid.Visibility == Visibility.Visible;

    private void StartIdleWatcher()
    {
        if (_idleTimer is not null)
            return;
        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _idleTimer.Tick += (_, _) =>
        {
            if (ScreensaverGrid.Visibility == Visibility.Visible)
                return;
            if (ScreensaverPolicy.ShouldShow(DateTime.UtcNow - _lastInteractionUtc, IsOperationInProgress()))
                ShowScreensaver();
        };
        _idleTimer.Start();
    }

    private void ShowScreensaver()
    {
        if (ScreensaverGrid.Visibility == Visibility.Visible)
            return;
        ScreensaverGrid.Visibility = Visibility.Visible;
        _screensaverAnimationStart = Environment.TickCount64;
        ScreensaverPromptScale.ScaleX = 1;
        ScreensaverPromptScale.ScaleY = 1;
        if (_screensaverHaloTimer is null)
        {
            _screensaverHaloTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            _screensaverHaloTimer.Tick += (_, _) =>
            {
                if (ScreensaverGrid.Visibility != Visibility.Visible)
                    return;
                var t = (Environment.TickCount64 - _screensaverAnimationStart) / 1000.0;
                ScreensaverHaloOuter.Opacity = 0.45 + 0.20 * Math.Sin(t * 0.7);
                ScreensaverHaloInner.Opacity = 0.35 + 0.25 * Math.Sin(t * 1.1 + 1.3);
                // Gentle breathing scale: always visible (no opacity flicker).
                var breath = 1.0 + 0.07 * (0.5 - 0.5 * Math.Cos(t * 1.6));
                ScreensaverPromptScale.ScaleX = breath;
                ScreensaverPromptScale.ScaleY = breath;
            };
        }
        _screensaverHaloTimer.Start();
    }

    private void HideScreensaver()
    {
        ScreensaverGrid.Visibility = Visibility.Collapsed;
        _screensaverHaloTimer?.Stop();
        ScreensaverPromptScale.ScaleX = 1;
        ScreensaverPromptScale.ScaleY = 1;
        ResetIdleTimer();
    }

    private void OnScreensaverDismiss(object sender, MouseButtonEventArgs e)
    {
        HideScreensaver();
        e.Handled = true;
    }

    // ==================== COUNTDOWN ICONS ====================
    private void ShowCountdownNumber(string text)
    {
        StopProcessingAnimation();
        CountdownNumberText.Text = text;
        CountdownNumberText.Visibility = Visibility.Visible;
        CountdownCameraIcon.Visibility = Visibility.Collapsed;
        CountdownGearIcon.Visibility = Visibility.Collapsed;
    }

    private void ShowCameraIcon()
    {
        StopProcessingAnimation();
        CountdownNumberText.Visibility = Visibility.Collapsed;
        CountdownCameraIcon.Visibility = Visibility.Visible;
        CountdownGearIcon.Visibility = Visibility.Collapsed;
    }

    private void ShowProcessingGear()
    {
        CountdownNumberText.Visibility = Visibility.Collapsed;
        CountdownCameraIcon.Visibility = Visibility.Collapsed;
        CountdownGearIcon.Visibility = Visibility.Visible;
        if (_processingSpinTimer is null)
        {
            _processingSpinTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _processingSpinTimer.Tick += (_, _) =>
            {
                _processingSpinAngle = (_processingSpinAngle + 12) % 360;
                CountdownGearRotate.Angle = _processingSpinAngle;
            };
        }
        _processingSpinTimer.Start();
    }

    private void StopProcessingAnimation()
    {
        _processingSpinTimer?.Stop();
        _processingSpinAngle = 0;
        if (CountdownGearRotate is not null)
            CountdownGearRotate.Angle = 0;
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _reviewGifPlayer.Dispose();
        _galleryGifPlayer.Dispose();
        _cornerGifPlayer.Dispose();

        _frameWatchdogTimer?.Stop();
        _idleTimer?.Stop();
        _screensaverHaloTimer?.Stop();
        _processingSpinTimer?.Stop();
        _printerStatusTimer?.Stop();
        _reconnectCts?.Cancel();

        if (_activeCamera is not null)
        {
            _activeCamera.FrameReady -= OnCameraFrameReady;
            _activeCamera.StatusChanged -= OnCameraStatusChanged;
        }
        await _cameraManager.DisposeAsync();
    }
}
