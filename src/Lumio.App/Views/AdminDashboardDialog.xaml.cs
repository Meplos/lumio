using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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

namespace Lumio.App.Views;

public sealed record CameraOptionItem(string DisplayName, CameraBackend Backend, string? DeviceId)
{
    public override string ToString() => DisplayName;
}

public sealed record PrinterOptionItem(string DisplayName, string Name)
{
    public override string ToString() => DisplayName;
}

/// <summary>Entry of the language list; <see cref="Code"/> is stored ("auto" = system language).</summary>
public sealed record LanguageOptionItem(string DisplayName, string Code, LanguageInfo? Language)
{
    public override string ToString() => DisplayName;
}

public sealed record LogoPositionOption(string DisplayName, string Id)
{
    public override string ToString() => DisplayName;
}

public sealed record EventTextFormatOption(string DisplayName, string Id)
{
    public override string ToString() => DisplayName;
}

public partial class AdminDashboardDialog : Window
{
    private readonly SettingsService _settingsService;
    private readonly EventStorage _storage;
    private readonly FrameStore _frameStore;
    private readonly LogoStore _logoStore;
    private readonly SelphyPrintService _printService;
    private readonly CameraManager? _cameraManager;
    private readonly PrintQuotaService _printQuota;
    private TextBox? _currentFocusedTextBox;
    private System.Windows.Threading.DispatcherTimer? _hardwareScanTimer;
    private int _isScanningHardware;
    private string? _selectedFrameId;
    private string? _selectedStripFrameId;
    private BoothFrame? _editingFrame;
    private int _editingSlotIndex;
    private double _framePreviewScale = 1.0;
    private bool _updatingFrameEditor;
    private bool _updatingCameraSelection;
    private bool _useSimulatedCamera;
    private readonly SemaphoreSlim _previewGate = new(1, 1);
    private ICameraService? _previewCamera;
    private bool _previewCameraOwned;
    private int _previewVersion;
    private int _previewRendering;
    private long _previewLastRenderTicks;
    private WriteableBitmap? _previewBitmap;
    private string? _customLogoPath;
    private readonly List<Border> _frameSlotBorders = [];

    public bool ExitRequested { get; private set; }

    public AdminDashboardDialog(
        SettingsService settingsService,
        EventStorage storage,
        SelphyPrintService? printService = null,
        CameraManager? cameraManager = null,
        PrintQuotaService? printQuota = null,
        FrameStore? frameStore = null,
        LogoStore? logoStore = null)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _storage = storage;
        _frameStore = frameStore ?? new FrameStore();
        _logoStore = logoStore ?? new LogoStore();
        _printService = printService ?? new SelphyPrintService();
        _cameraManager = cameraManager;
        _printQuota = printQuota ?? new PrintQuotaService();
        _updatingCameraSelection = true;
        _useSimulatedCamera = _settingsService.Current.CameraBackend == CameraBackend.Simulated;
        SimulationCameraCheckBox.IsChecked = _useSimulatedCamera;
        UpdateSimulationCameraUi();
        _updatingCameraSelection = false;
        _selectedFrameId = _frameStore.GetById(_settingsService.Current.SelectedFrameId, FrameCategory.Classic)?.Id;
        _selectedStripFrameId = _frameStore.GetById(_settingsService.Current.SelectedStripFrameId, FrameCategory.Strip)?.Id;
        var configuredLogo = _settingsService.Current.CustomLogoPath;
        _customLogoPath = !string.IsNullOrWhiteSpace(configuredLogo) && File.Exists(configuredLogo)
            ? configuredLogo
            : _logoStore.GetLogoPath();
        _printQuota.Changed += OnPrintQuotaChanged;

        LoadCurrentSettings();
        _ = ShowVersionInfoAsync();
        PopulateInitialDropdowns();
        PopulateDslrOptions();
        PopulateFramesList();
        PopulateBrandingOptions();

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void PopulateInitialDropdowns()
    {
        // 1. Connected cameras are listed only after discovery (no fake/disconnected entries)
        _updatingCameraSelection = true;
        CameraSelectionComboBox.ItemsSource = Array.Empty<CameraOptionItem>();
        CameraSelectionComboBox.SelectedItem = null;
        _updatingCameraSelection = false;

        // 2. Instant printer placeholder
        var currentPrinter = _settingsService.Current.SelectedPrinter;
        var initialPrinterText = !string.IsNullOrWhiteSpace(currentPrinter)
            ? $"🖨️ {currentPrinter}"
            : L.T("Printer.Searching");
        PrinterSelectionComboBox.ItemsSource = new List<PrinterOptionItem> { new(initialPrinterText, currentPrinter ?? string.Empty) };
        PrinterSelectionComboBox.SelectedIndex = 0;

        // 3. Instant USB placeholder
        UsbDrivesComboBox.ItemsSource = new List<string> { L.T("Admin.UsbSearching") };
        UsbDrivesComboBox.SelectedIndex = 0;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await PopulateCameraOptionsAsync();
        await UpdateCameraPreviewAsync();
        _ = ScanHardwareAsync();

        // Auto-refresh USB, Camera, Printer and DSLR every 3 seconds while Admin menu is open
        _hardwareScanTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _hardwareScanTimer.Tick += async (_, _) => await ScanHardwareAsync();
        _hardwareScanTimer.Start();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _hardwareScanTimer?.Stop();
        _hardwareScanTimer = null;
        _printQuota.Changed -= OnPrintQuotaChanged;
        DetachCameraPreview();
    }

    private async void OnRefreshHardwareClick(object sender, RoutedEventArgs e)
    {
        await ScanHardwareAsync();
    }

    private async Task ScanHardwareAsync()
    {
        if (Interlocked.CompareExchange(ref _isScanningHardware, 1, 0) != 0)
            return;

        try
        {
            await PopulateUsbDrivesAsync();
            await PopulateCameraOptionsAsync();
            await PopulatePrinterOptionsAsync();
            await CheckDigiCamStatusAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Hardware scan error: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _isScanningHardware, 0);
        }
    }

    private void LoadCurrentSettings()
    {
        var current = _settingsService.Current;
        EventNameTextBox.Text = current.EventName;
        ShowEventFolderInfo();
        OutputFolderTextBox.Text = current.OutputRoot;
        CountdownTextBox.Text = current.CountdownSeconds.ToString();
        MultiShotPauseTextBox.Text = current.MultiShotPauseSeconds.ToString();
        ReviewTextBox.Text = current.ReviewSeconds.ToString();
        ModeSingleCheckBox.IsChecked = current.EnableSinglePhoto;
        ModeDoubleStripCheckBox.IsChecked = current.EnableDoubleStrip;
        ModeGifCheckBox.IsChecked = current.EnableGif;
        ModeBoomerangCheckBox.IsChecked = current.EnableBoomerang;
        ModeVideoCheckBox.IsChecked = current.EnableVideoMessages;
        EnableGalleryCheckBox.IsChecked = current.EnableGallery;
        VideoDurationTextBox.Text = current.VideoMessageDurationSeconds.ToString();
        MaxCopiesTextBox.Text = current.MaxPrintCopiesPerSession.ToString();
        QuotaLimitComboBox.ItemsSource = BoothSettings.PrintQuotaOptions.Cast<object>().ToList();
        QuotaLimitComboBox.SelectedItem = current.PrintQuotaLimit;
        UpdateQuotaStatus();
        MirrorLiveViewCheckBox.IsChecked = current.MirrorLiveView;
        LiveViewPowerSavingCheckBox.IsChecked = current.LiveViewOnlyDuringCapture;
        GuestLooksCheckBox.IsChecked = current.GuestLooksEnabled;
        RandomFrameCheckBox.IsChecked = current.RandomFrameEnabled;
        BeautyFilterComboBox.ItemsSource = BeautyFilterLevels;
        BeautyFilterComboBox.SelectedIndex = Math.Clamp(current.BeautyFilterStrength, 0, BeautyFilterLevels.Length - 1);
        PopulateLanguageOptions(current.Language);
        AdminPinTextBox.Text = current.AdminPin;
        DeletePinTextBox.Text = current.DeletePin ?? string.Empty;
        AutoPrintCheckBox.IsChecked = current.AutoPrint;
        BorderlessPrintCheckBox.IsChecked = current.BorderlessPrint;
        OnScreenKeyboardCheckBox.IsChecked = current.OnScreenKeyboardEnabled;
    }

    private async Task PopulateCameraOptionsAsync()
    {
        try
        {
            var options = new List<CameraOptionItem>();
            try
            {
                var webcams = await WebcamCamera.FindDevicesAsync();
                foreach (var cam in webcams)
                {
                    options.Add(new($"🎥 {cam.Name}", CameraBackend.Webcam, cam.Id));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Webcam discovery error: {ex.Message}");
            }

            var currentOptions = CameraSelectionComboBox.ItemsSource as IReadOnlyList<CameraOptionItem>
                                 ?? (CameraSelectionComboBox.ItemsSource as List<CameraOptionItem>);

            bool changed = currentOptions is null || currentOptions.Count != options.Count;
            if (!changed && currentOptions is not null)
            {
                for (var i = 0; i < options.Count; i++)
                {
                    if (currentOptions[i].Backend != options[i].Backend || currentOptions[i].DeviceId != options[i].DeviceId)
                    {
                        changed = true;
                        break;
                    }
                }
            }

            if (!changed && currentOptions is not null)
            {
                UpdateCameraDetectionStatus(options.Count);
                return;
            }

            var selectedItem = CameraSelectionComboBox.SelectedItem as CameraOptionItem;
            _updatingCameraSelection = true;
            try
            {
                CameraSelectionComboBox.ItemsSource = options;

                var current = _settingsService.Current;
                CameraOptionItem? matching = null;
                if (selectedItem is not null)
                {
                    matching = options.FirstOrDefault(o => o.Backend == selectedItem.Backend && o.DeviceId == selectedItem.DeviceId);
                }
                if (matching is null && current.CameraBackend == CameraBackend.Webcam && current.WebcamDeviceId is not null)
                {
                    matching = options.FirstOrDefault(o => o.Backend == CameraBackend.Webcam && o.DeviceId == current.WebcamDeviceId);
                }
                matching ??= options.FirstOrDefault(o => o.Backend == current.CameraBackend);
                if (matching is null && (current.CameraBackend == CameraBackend.Nikon || current.CameraBackend == CameraBackend.Dslr))
                {
                    matching = options.FirstOrDefault(o => o.Backend == CameraBackend.Dslr);
                }
                matching ??= options.FirstOrDefault();

                CameraSelectionComboBox.SelectedItem = matching;
            }
            finally
            {
                _updatingCameraSelection = false;
            }
            UpdateCameraDetectionStatus(options.Count);
            _ = UpdateCameraPreviewAsync();
        }
        catch (Exception ex)
        {
            CameraDetectionStatusText.Text = L.F("Admin.CameraDetectionError", ex.Message);
        }
    }

    private void UpdateCameraDetectionStatus(int count) =>
        CameraDetectionStatusText.Text = count == 0
            ? L.T("Admin.NoCameraDetected")
            : L.F("Admin.CameraOptionsCount", count);

    private void OnCameraSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingCameraSelection)
            return;
        if (CameraSelectionComboBox.SelectedItem is CameraOptionItem && _useSimulatedCamera)
        {
            _useSimulatedCamera = false;
            _updatingCameraSelection = true;
            try { SimulationCameraCheckBox.IsChecked = false; }
            finally { _updatingCameraSelection = false; }
            UpdateSimulationCameraUi();
        }
        _ = UpdateCameraPreviewAsync();
    }

    private void OnSimulationCameraChanged(object sender, RoutedEventArgs e)
    {
        if (_updatingCameraSelection)
            return;
        _useSimulatedCamera = SimulationCameraCheckBox.IsChecked == true;
        UpdateSimulationCameraUi();
        _ = UpdateCameraPreviewAsync();
    }

    private void UpdateSimulationCameraUi()
    {
        if (CameraSelectionComboBox is not null)
            CameraSelectionComboBox.IsEnabled = !_useSimulatedCamera;
    }

    // ==================== CAMERA PREVIEW ====================

    private BoothSettings? BuildCameraPreviewSettings()
    {
        var tempSettings = _settingsService.Current.Clone();
        if (SimulationCameraCheckBox.IsChecked == true)
        {
            tempSettings.CameraBackend = CameraBackend.Simulated;
            tempSettings.WebcamDeviceId = null;
        }
        else if (CameraSelectionComboBox.SelectedItem is CameraOptionItem selectedCam)
        {
            tempSettings.CameraBackend = selectedCam.Backend;
            tempSettings.WebcamDeviceId = selectedCam.DeviceId;
        }
        else
        {
            return null;
        }

        if (CameraIsoComboBox.SelectedItem is DslrOption iso) tempSettings.CameraControl.Iso = iso.Value;
        if (CameraShutterComboBox.SelectedItem is DslrOption shutter) tempSettings.CameraControl.ShutterSpeed = shutter.Value;
        if (CameraApertureComboBox.SelectedItem is DslrOption aperture) tempSettings.CameraControl.Aperture = aperture.Value;
        if (CameraWhiteBalanceComboBox.SelectedItem is DslrOption wb) tempSettings.CameraControl.WhiteBalance = wb.Value;
        if (CameraExposureCompComboBox.SelectedItem is DslrOption ev) tempSettings.CameraControl.ExposureCompensation = ev.Value;
        return tempSettings;
    }

    private async Task UpdateCameraPreviewAsync()
    {
        if (CameraPreviewImage is null)
            return;

        var version = Interlocked.Increment(ref _previewVersion);
        await _previewGate.WaitAsync();
        try
        {
            if (version != _previewVersion)
                return;

            await StopCameraPreviewLockedAsync();

            var tempSettings = BuildCameraPreviewSettings();
            if (tempSettings is null)
            {
                CameraPreviewImage.Source = null;
                CameraPreviewStatusText.Text = L.T("Admin.NoCameraDetected");
                CameraPreviewStatusText.Visibility = Visibility.Visible;
                return;
            }

            CameraPreviewStatusText.Text = L.T("Admin.DetectingCameras");
            CameraPreviewStatusText.Visibility = Visibility.Visible;

            ICameraService camera;
            var owned = false;
            try
            {
                if (_cameraManager is not null)
                {
                    camera = await _cameraManager.GetCameraAsync(tempSettings);
                }
                else
                {
                    camera = CameraManager.CreateCamera(tempSettings);
                    owned = true;
                    await camera.ConnectAsync();
                }
            }
            catch (Exception ex)
            {
                CameraPreviewImage.Source = null;
                CameraPreviewStatusText.Text = L.F("Admin.CameraDetectionError", ex.Message);
                CameraPreviewStatusText.Visibility = Visibility.Visible;
                return;
            }

            if (version != _previewVersion)
            {
                if (owned)
                {
                    try { await camera.DisposeAsync(); } catch { }
                }
                return;
            }

            _previewCamera = camera;
            _previewCameraOwned = owned;
            camera.FrameReady += OnCameraPreviewFrameReady;
            try
            {
                await camera.StartLiveViewAsync();
            }
            catch (Exception ex)
            {
                camera.FrameReady -= OnCameraPreviewFrameReady;
                _previewCamera = null;
                if (owned)
                {
                    try { await camera.DisposeAsync(); } catch { }
                }
                _previewCameraOwned = false;
                CameraPreviewStatusText.Text = L.F("Admin.CameraDetectionError", ex.Message);
                CameraPreviewStatusText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _previewGate.Release();
        }
    }

    private async Task StopCameraPreviewLockedAsync()
    {
        var camera = _previewCamera;
        _previewCamera = null;
        var owned = _previewCameraOwned;
        _previewCameraOwned = false;
        if (camera is null)
            return;

        camera.FrameReady -= OnCameraPreviewFrameReady;
        try { await camera.StopLiveViewAsync(); } catch { }
        if (owned)
        {
            try { await camera.DisposeAsync(); } catch { }
        }
    }

    private void DetachCameraPreview()
    {
        Interlocked.Increment(ref _previewVersion);
        var camera = _previewCamera;
        _previewCamera = null;
        if (camera is not null)
        {
            camera.FrameReady -= OnCameraPreviewFrameReady;
            if (_previewCameraOwned)
                _ = camera.DisposeAsync().AsTask();
        }
        _previewCameraOwned = false;
        CameraPreviewImage.Source = null;
        _previewBitmap = null;
    }

    private void OnCameraPreviewFrameReady(object? sender, LiveViewFrame frame)
    {
        var version = Volatile.Read(ref _previewVersion);
        var nowTicks = Environment.TickCount64;
        if (nowTicks - Interlocked.Read(ref _previewLastRenderTicks) < 100)
            return;
        if (Interlocked.Exchange(ref _previewRendering, 1) != 0)
            return;
        Interlocked.Exchange(ref _previewLastRenderTicks, nowTicks);

        var frameData = frame.Data.ToArray();
        var isJpeg = frame.Format == FrameFormat.Jpeg;
        var width = frame.Width;
        var height = frame.Height;
        var stride = frame.Stride;

        Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (version != Volatile.Read(ref _previewVersion) || _previewCamera is null)
                    return;

                if (isJpeg)
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.StreamSource = new MemoryStream(frameData);
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.EndInit();
                    bi.Freeze();
                    CameraPreviewImage.Source = bi;
                }
                else
                {
                    if (_previewBitmap is null || _previewBitmap.PixelWidth != width || _previewBitmap.PixelHeight != height)
                    {
                        _previewBitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                        CameraPreviewImage.Source = _previewBitmap;
                    }
                    var rect = new Int32Rect(0, 0, width, height);
                    _previewBitmap.WritePixels(rect, frameData, stride, 0);
                }

                CameraPreviewStatusText.Visibility = Visibility.Collapsed;
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _previewRendering, 0);
            }
        }, System.Windows.Threading.DispatcherPriority.Render);
    }

    private void PopulateDslrOptions()
    {
        CameraIsoComboBox.ItemsSource = DslrOptions.Iso;
        CameraShutterComboBox.ItemsSource = DslrOptions.ShutterSpeeds;
        CameraApertureComboBox.ItemsSource = DslrOptions.Apertures;
        CameraWhiteBalanceComboBox.ItemsSource = DslrOptions.WhiteBalances;
        CameraExposureCompComboBox.ItemsSource = DslrOptions.ExposureCompensations;

        var dslr = _settingsService.Current.CameraControl;

        CameraIsoComboBox.SelectedItem = DslrOptions.Find(DslrOptions.Iso, dslr.Iso);
        CameraShutterComboBox.SelectedItem = DslrOptions.Find(DslrOptions.ShutterSpeeds, dslr.ShutterSpeed);
        CameraApertureComboBox.SelectedItem = DslrOptions.Find(DslrOptions.Apertures, dslr.Aperture);
        CameraWhiteBalanceComboBox.SelectedItem = DslrOptions.Find(DslrOptions.WhiteBalances, dslr.WhiteBalance);
        CameraExposureCompComboBox.SelectedItem = DslrOptions.Find(DslrOptions.ExposureCompensations, dslr.ExposureCompensation);
    }

    private async Task PopulatePrinterOptionsAsync()
    {
        try
        {
            var installed = await Task.Run(() => SelphyPrintService.GetInstalledPrinters());
            var options = new List<PrinterOptionItem>();

            foreach (var p in installed)
            {
                var label = p.IsSelphy ? $"🖨️ {p.Name}{L.T("Printer.SelphySuffix")}" : $"🖨️ {p.Name}";
                if (p.IsDefault) label += L.T("Printer.DefaultSuffix");
                options.Add(new PrinterOptionItem(label, p.Name));
            }

            if (options.Count == 0)
            {
                options.Add(new PrinterOptionItem(L.T("Printer.NoneInstalledWindows"), string.Empty));
            }

            var currentOptions = PrinterSelectionComboBox.ItemsSource as IReadOnlyList<PrinterOptionItem>
                                 ?? (PrinterSelectionComboBox.ItemsSource as List<PrinterOptionItem>);

            bool changed = currentOptions is null || currentOptions.Count != options.Count;
            if (!changed && currentOptions is not null)
            {
                for (var i = 0; i < options.Count; i++)
                {
                    if (currentOptions[i].Name != options[i].Name)
                    {
                        changed = true;
                        break;
                    }
                }
            }

            if (!changed && PrinterSelectionComboBox.SelectedItem is PrinterOptionItem)
            {
                return;
            }

            var selectedItem = PrinterSelectionComboBox.SelectedItem as PrinterOptionItem;
            PrinterSelectionComboBox.ItemsSource = options;

            var current = _settingsService.Current;
            var selected = (selectedItem is not null ? options.FirstOrDefault(o => o.Name == selectedItem.Name) : null)
                           ?? options.FirstOrDefault(o => o.Name == current.SelectedPrinter)
                           ?? options.FirstOrDefault(o => o.DisplayName.Contains("Selphy", StringComparison.OrdinalIgnoreCase))
                           ?? options.FirstOrDefault();

            PrinterSelectionComboBox.SelectedItem = selected;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Printer enumeration error: {ex.Message}");
        }
    }

    private void PopulateBrandingOptions()
    {
        var logoPositions = new List<LogoPositionOption>
        {
            new(L.T("Admin.LogoBottomRight"), "BottomRight"),
            new(L.T("Admin.LogoBottomLeft"), "BottomLeft"),
            new(L.T("Admin.LogoTopRight"), "TopRight"),
            new(L.T("Admin.LogoTopLeft"), "TopLeft"),
            new(L.T("Admin.LogoNone"), "None"),
        };
        LogoPositionComboBox.ItemsSource = logoPositions;

        var textFormats = new List<EventTextFormatOption>
        {
            new(L.T("Admin.TextEventYear"), "EventAndYear"),
            new(L.T("Admin.TextEventDate"), "EventAndDate"),
            new(L.T("Admin.TextEventOnly"), "EventOnly"),
            new(L.T("Admin.TextNone"), "None"),
        };
        EventTextFormatComboBox.ItemsSource = textFormats;

        var current = _settingsService.Current;
        LogoPositionComboBox.SelectedItem = logoPositions.FirstOrDefault(o => o.Id.Equals(current.LogoPosition, StringComparison.OrdinalIgnoreCase)) ?? logoPositions[0];
        UpdateLogoPreview();
        ShowLogoCheckBox.IsChecked = current.EmbedLogoOnPhotos && _customLogoPath is not null;

        ShowEventTextCheckBox.IsChecked = current.EmbedEventTextOnPhotos;
        EventTextFormatComboBox.SelectedItem = textFormats.FirstOrDefault(o => o.Id.Equals(current.EventTextFormat, StringComparison.OrdinalIgnoreCase)) ?? textFormats[0];
    }

    private void UpdateLogoPreview(string? statusMessage = null)
    {
        var hasLogo = !string.IsNullOrWhiteSpace(_customLogoPath) && File.Exists(_customLogoPath);
        var bitmap = hasLogo ? LoadBitmapImage(_customLogoPath) : null;
        if (bitmap is null)
            hasLogo = false;
        LogoPreviewImage.Source = bitmap;
        LogoStatusText.Text = statusMessage ?? (hasLogo
            ? L.F("Admin.LogoCurrent", Path.GetFileName(_customLogoPath!))
            : L.T("Admin.LogoNoneImported"));
        RemoveLogoButton.IsEnabled = hasLogo;
        ShowLogoCheckBox.IsEnabled = hasLogo;
    }

    private void OnImportLogoClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("Admin.LogoDialogTitle"),
            Filter = "Images (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp",
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            _customLogoPath = _logoStore.Import(dialog.FileName);
            ShowLogoCheckBox.IsChecked = true;
            UpdateLogoPreview(L.T("Admin.LogoImported"));
        }
        catch (Exception ex)
        {
            UpdateLogoPreview(L.F("Admin.LogoImportFailed", ex.Message));
        }
    }

    private void OnRemoveLogoClick(object sender, RoutedEventArgs e)
    {
        _customLogoPath = null;
        _logoStore.Delete();
        ShowLogoCheckBox.IsChecked = false;
        UpdateLogoPreview(L.T("Admin.LogoRemoved"));
    }

    private async Task PopulateUsbDrivesAsync()
    {
        try
        {
            var drives = await Task.Run(() => UsbDriveDetector.DetectDrives());

            var existingDrives = UsbDrivesComboBox.ItemsSource as IReadOnlyList<UsbDriveInfo>
                                 ?? (UsbDrivesComboBox.ItemsSource as List<UsbDriveInfo>);

            bool changed = existingDrives is null || existingDrives.Count != drives.Count;
            if (!changed && existingDrives is not null)
            {
                for (var i = 0; i < drives.Count; i++)
                {
                    if (existingDrives[i].RootPath != drives[i].RootPath)
                    {
                        changed = true;
                        break;
                    }
                }
            }

            if (!changed && UsbDrivesComboBox.SelectedItem is UsbDriveInfo)
            {
                return;
            }

            if (drives.Count > 0)
            {
                var previousRoot = (UsbDrivesComboBox.SelectedItem as UsbDriveInfo)?.RootPath;
                UsbDrivesComboBox.ItemsSource = drives;
                var currentRoot = _settingsService.Current.OutputRoot;
                var matched = (previousRoot is not null ? drives.FirstOrDefault(d => string.Equals(d.RootPath, previousRoot, StringComparison.OrdinalIgnoreCase)) : null)
                              ?? drives.FirstOrDefault(d => currentRoot.StartsWith(d.RootPath, StringComparison.OrdinalIgnoreCase))
                              ?? drives[0];

                UsbDrivesComboBox.SelectedItem = matched;
                SelectUsbButton.IsEnabled = true;
                UsbStatusText.Text = L.F("Admin.UsbFound", drives.Count);
            }
            else
            {
                UsbDrivesComboBox.ItemsSource = new List<string> { L.T("Admin.UsbNone") };
                UsbDrivesComboBox.SelectedIndex = 0;
                SelectUsbButton.IsEnabled = false;
                UsbStatusText.Text = L.T("Admin.UsbHint");
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"USB enumeration error: {ex.Message}");
        }
    }

    private System.Windows.Media.Brush GetThemeBrush(string key, System.Windows.Media.Brush fallback)
    {
        return TryFindResource(key) as System.Windows.Media.Brush ?? fallback;
    }

    private async Task CheckDigiCamStatusAsync()
    {
        try
        {
            var dslrDevices = await DslrCamera.FindConnectedDevicesAsync();
            if (dslrDevices.Count > 0)
            {
                var successBrush = GetThemeBrush("SuccessBrush", System.Windows.Media.Brushes.LightGreen);
                DigiCamStatusIndicator.Fill = successBrush;
                DigiCamStatusText.Text = L.F("Admin.DslrConnected", dslrDevices[0].Name);
                DigiCamStatusText.Foreground = successBrush;
                return;
            }
        }
        catch { }

        var mutedBrush = GetThemeBrush("TextMutedBrush", System.Windows.Media.Brushes.Gray);
        DigiCamStatusIndicator.Fill = mutedBrush;
        DigiCamStatusText.Text = L.T("Admin.DslrDriverReady");
        DigiCamStatusText.Foreground = mutedBrush;
    }

    private async void OnCheckDigiCamStatusClick(object sender, RoutedEventArgs e)
    {
        await CheckDigiCamStatusAsync();
    }

    private void OnSelectUsbDriveClick(object sender, RoutedEventArgs e)
    {
        if (UsbDrivesComboBox.SelectedItem is UsbDriveInfo drive)
        {
            OutputFolderTextBox.Text = drive.RootPath;
            UsbStatusText.Text = L.F("Admin.UsbSelected", drive.Name);
        }
    }

    private void OnBrowseOutputFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = L.T("Admin.PickFolderTitle"),
            InitialDirectory = Directory.Exists(OutputFolderTextBox.Text) ? OutputFolderTextBox.Text : null,
        };

        if (dialog.ShowDialog(this) == true)
        {
            OutputFolderTextBox.Text = dialog.FolderName;
        }
    }

    #region On-Screen Keyboard Handling

    private void OnInputGotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb)
        {
            _currentFocusedTextBox = tb;
            if (OnScreenKeyboardCheckBox.IsChecked == true)
            {
                OnScreenKeyboardBorder.Visibility = Visibility.Visible;
            }
        }
    }

    private void OnKeyboardToggleClick(object sender, RoutedEventArgs e)
    {
        if (OnScreenKeyboardCheckBox.IsChecked == true)
        {
            OnScreenKeyboardBorder.Visibility = Visibility.Visible;
            if (_currentFocusedTextBox is null)
                _currentFocusedTextBox = EventNameTextBox;
        }
        else
        {
            OnScreenKeyboardBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCloseKeyboardClick(object sender, RoutedEventArgs e)
    {
        OnScreenKeyboardBorder.Visibility = Visibility.Collapsed;
    }

    private void OnKeyClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string key && _currentFocusedTextBox is not null)
        {
            var tb = _currentFocusedTextBox;
            var caret = tb.SelectionStart;
            tb.Text = tb.Text.Insert(caret, key);
            tb.SelectionStart = caret + key.Length;
            tb.Focus();
        }
    }

    private void OnBackspaceClick(object sender, RoutedEventArgs e)
    {
        if (_currentFocusedTextBox is not null)
        {
            var tb = _currentFocusedTextBox;
            var caret = tb.SelectionStart;
            if (tb.SelectionLength > 0)
            {
                tb.Text = tb.Text.Remove(caret, tb.SelectionLength);
                tb.SelectionStart = caret;
            }
            else if (caret > 0)
            {
                tb.Text = tb.Text.Remove(caret - 1, 1);
                tb.SelectionStart = caret - 1;
            }
            tb.Focus();
        }
    }

    #endregion

    private async void OnTestPrintClick(object sender, RoutedEventArgs e)
    {
        if (PrinterSelectionComboBox.SelectedItem is not PrinterOptionItem printerOption || string.IsNullOrEmpty(printerOption.Name))
        {
            MessageBox.Show(this, L.T("Print.SelectFirst"), L.T("Print.Title"), MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var template = BuiltInTemplates.CreateForMode(BoothMode.SinglePhoto);

            var samplePhotos = new List<byte[]>();
            for (var i = 0; i < template.RequiredPhotosCount; i++)
            {
                using var bmp = new SKBitmap(1200, 800);
                using var canvas = new SKCanvas(bmp);
                canvas.Clear(i % 2 == 0 ? new SKColor(30, 41, 59) : new SKColor(71, 85, 105));
                using var font = new SKFont(SKTypeface.Default, 48);
                using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
                canvas.DrawText(L.F("Print.TestPhoto", i + 1), 400, 420, SKTextAlign.Center, font, paint);
                using var img = SKImage.FromBitmap(bmp);
                using var encoded = img.Encode(SKEncodedImageFormat.Jpeg, 90);
                samplePhotos.Add(encoded.ToArray());
            }

            var metadata = new Dictionary<string, string>
            {
                ["EventName"] = EventNameTextBox.Text.Trim(),
                ["Date"] = DateTime.Now.ToString(L.T("Format.Date")),
            };

            var renderer = new CollageRenderer();
            var testJpeg = renderer.Render(
                template,
                samplePhotos,
                metadata,
                jpegQuality: 98,
                embedLogo: _customLogoPath is not null && (ShowLogoCheckBox.IsChecked ?? false),
                logoPosition: (LogoPositionComboBox.SelectedItem as LogoPositionOption)?.Id ?? "None",
                renderScale: 2.0f,
                logoImagePath: _customLogoPath);

            await _printService.PrintPhotoAsync(testJpeg, printerOption.Name, copies: 1, borderless: BorderlessPrintCheckBox.IsChecked ?? true);

            MessageBox.Show(this,
                L.F("Print.TestSent", printerOption.Name),
                L.T("Print.JobSentTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                L.F("Print.TestFailed", ex.Message),
                L.T("Print.ErrorTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        var updated = _settingsService.Current.Clone();

        updated.EventName = EventNameTextBox.Text.Trim();
        // A new event (or a renamed one) gets its own folder, dated with its first photo
        if (_startNewEvent || updated.EventName != _settingsService.Current.EventName)
            updated.EventStartDate = null;
        updated.OutputRoot = OutputFolderTextBox.Text.Trim();
        updated.OnScreenKeyboardEnabled = OnScreenKeyboardCheckBox.IsChecked ?? false;

        if (int.TryParse(CountdownTextBox.Text, out var countdown))
            updated.CountdownSeconds = countdown;

        if (int.TryParse(MultiShotPauseTextBox.Text, out var pause))
            updated.MultiShotPauseSeconds = pause;

        if (int.TryParse(ReviewTextBox.Text, out var review))
            updated.ReviewSeconds = review;

        updated.EnableSinglePhoto = ModeSingleCheckBox.IsChecked ?? true;
        updated.EnableDoubleStrip = ModeDoubleStripCheckBox.IsChecked ?? true;
        updated.EnableGif = ModeGifCheckBox.IsChecked ?? false;
        updated.EnableBoomerang = ModeBoomerangCheckBox.IsChecked ?? false;
        updated.EnableVideoMessages = ModeVideoCheckBox.IsChecked ?? false;
        updated.EnableGallery = EnableGalleryCheckBox.IsChecked ?? false;
        if (int.TryParse(VideoDurationTextBox.Text, out var vidDur))
            updated.VideoMessageDurationSeconds = vidDur;
        if (int.TryParse(MaxCopiesTextBox.Text, out var maxCopies))
            updated.MaxPrintCopiesPerSession = maxCopies;
        updated.PrintQuotaEnabled = true;
        if (QuotaLimitComboBox.SelectedItem is int quotaLimit)
            updated.PrintQuotaLimit = quotaLimit;

        updated.MirrorLiveView = MirrorLiveViewCheckBox.IsChecked ?? false;
        updated.Language = (LanguageComboBox.SelectedItem as LanguageOptionItem)?.Code ?? Localizer.Auto;
        updated.LiveViewOnlyDuringCapture = LiveViewPowerSavingCheckBox.IsChecked ?? true;
        updated.GuestLooksEnabled = GuestLooksCheckBox.IsChecked ?? true;
        updated.RandomFrameEnabled = RandomFrameCheckBox.IsChecked ?? true;
        updated.BeautyFilterStrength = Math.Max(0, BeautyFilterComboBox.SelectedIndex);
        updated.AutoPrint = AutoPrintCheckBox.IsChecked ?? false;
        updated.BorderlessPrint = BorderlessPrintCheckBox.IsChecked ?? true;

        var pin = AdminPinTextBox.Text.Trim();
        if (pin.Length >= 4 && pin.All(char.IsAsciiDigit))
            updated.AdminPin = pin;
        var deletePin = DeletePinTextBox.Text.Trim();
        updated.DeletePin = deletePin.Length >= 4 && deletePin.All(char.IsAsciiDigit) ? deletePin : null;

        if (SimulationCameraCheckBox.IsChecked == true)
        {
            updated.CameraBackend = CameraBackend.Simulated;
            if (CameraSelectionComboBox.SelectedItem is CameraOptionItem simulatedWhileSelected)
                updated.WebcamDeviceId = simulatedWhileSelected.DeviceId;
        }
        else if (CameraSelectionComboBox.SelectedItem is CameraOptionItem selectedCam)
        {
            updated.CameraBackend = selectedCam.Backend;
            updated.WebcamDeviceId = selectedCam.DeviceId;
        }

        if (PrinterSelectionComboBox.SelectedItem is PrinterOptionItem selectedPrinter && !string.IsNullOrEmpty(selectedPrinter.Name))
        {
            updated.SelectedPrinter = selectedPrinter.Name;
        }

        updated.SelectedFrameId = _selectedFrameId;
        updated.SelectedStripFrameId = _selectedStripFrameId;

        updated.CustomLogoPath = _customLogoPath;
        updated.EmbedLogoOnPhotos = _customLogoPath is not null && (ShowLogoCheckBox.IsChecked ?? false);
        if (LogoPositionComboBox.SelectedItem is LogoPositionOption selectedLogoPos)
        {
            updated.LogoPosition = selectedLogoPos.Id;
        }

        updated.EmbedEventTextOnPhotos = ShowEventTextCheckBox.IsChecked ?? true;
        if (EventTextFormatComboBox.SelectedItem is EventTextFormatOption selectedTextFmt)
        {
            updated.EventTextFormat = selectedTextFmt.Id;
        }

        if (CameraIsoComboBox.SelectedItem is DslrOption iso) updated.CameraControl.Iso = iso.Value;
        if (CameraShutterComboBox.SelectedItem is DslrOption shutter) updated.CameraControl.ShutterSpeed = shutter.Value;
        if (CameraApertureComboBox.SelectedItem is DslrOption aperture) updated.CameraControl.Aperture = aperture.Value;
        if (CameraWhiteBalanceComboBox.SelectedItem is DslrOption wb) updated.CameraControl.WhiteBalance = wb.Value;
        if (CameraExposureCompComboBox.SelectedItem is DslrOption ev) updated.CameraControl.ExposureCompensation = ev.Value;

        _settingsService.Update(updated);

        MessageBox.Show(this, L.T("Admin.SettingsSaved"), "Lumio", MessageBoxButton.OK, MessageBoxImage.Information);
        Close();
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        var folder = _storage.GetEventFolder();
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo
        {
            FileName = folder,
            UseShellExecute = true,
        });
    }

    /// <summary>Shows the running version and, if GitHub has a newer release, a download hint (checked again on open).</summary>
    private async Task ShowVersionInfoAsync()
    {
        CurrentVersionText.Text = $"Lumio {UpdateChecker.CurrentVersion.ToString(3)}";
        ShowUpdate(UpdateChecker.AvailableUpdate);
        ShowUpdate(await UpdateChecker.CheckAsync() ?? UpdateChecker.AvailableUpdate);
    }

    private void ShowUpdate(ReleaseInfo? release)
    {
        UpdateAvailablePanel.Visibility = release is not null ? Visibility.Visible : Visibility.Collapsed;
        if (release is not null)
            UpdateAvailableText.Text = L.F("Admin.NewVersionIcon", release.DisplayVersion);
    }

    private void OnOpenReleaseClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = UpdateChecker.AvailableUpdate?.Url ?? UpdateChecker.ReleasesPage,
                UseShellExecute = true,
            });
        }
        catch { }
    }

    private bool _startNewEvent;

    // ==================== LANGUAGE ====================
    private void PopulateLanguageOptions(string? selectedCode)
    {
        var options = new List<LanguageOptionItem> { new(L.T("Admin.LanguageAuto"), Localizer.Auto, null) };
        options.AddRange(Localizer.Instance.Languages.Select(language =>
            new LanguageOptionItem(language.IsBuiltIn ? language.Name : language.Name + L.T("Admin.LanguageCustomSuffix"), language.Code, language)));
        LanguageComboBox.ItemsSource = options;
        LanguageComboBox.SelectedItem = options.FirstOrDefault(o => string.Equals(o.Code, selectedCode, StringComparison.OrdinalIgnoreCase))
                                        ?? options[0];
        UpdateRemoveLanguageButton();
        LanguageFolderText.Text = L.F("Admin.LanguageFolderHint", Localizer.Instance.CustomFolder);
    }

    private void OnLanguageSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateRemoveLanguageButton();

    private void UpdateRemoveLanguageButton()
    {
        if (RemoveLanguageButton is not null)
            RemoveLanguageButton.IsEnabled = LanguageComboBox.SelectedItem is LanguageOptionItem { Language.IsBuiltIn: false };
    }

    private void ShowLanguageStatus(string text)
    {
        LanguageStatusText.Text = text;
        LanguageStatusText.Visibility = Visibility.Visible;
    }

    private void OnImportLanguageClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("Admin.LanguageImportTitle"),
            Filter = $"{L.T("Admin.LanguageFileType")} (*.json)|*.json",
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            using var stream = File.OpenRead(dialog.FileName);
            var language = Localizer.Instance.Import(stream);
            PopulateLanguageOptions(language.Code);
            ShowLanguageStatus(L.F("Admin.LanguageImported", language.Name));
        }
        catch (Exception ex)
        {
            ShowLanguageStatus(L.F("Admin.LanguageImportFailed", ex.Message));
        }
    }

    private void OnExportLanguageClick(object sender, RoutedEventArgs e)
    {
        // A selected custom language is exported with its texts, so it can be completed later
        var baseCode = LanguageComboBox.SelectedItem is LanguageOptionItem { Language: { IsBuiltIn: false } custom } ? custom.Code : null;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = L.T("Admin.LanguageExportTitle"),
            FileName = baseCode is null ? "lumio-translation.json" : $"lumio-{baseCode}.json",
            DefaultExt = ".json",
            Filter = $"{L.T("Admin.LanguageFileType")} (*.json)|*.json",
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            using (var stream = File.Create(dialog.FileName))
                Localizer.Instance.ExportTemplate(stream, baseCode);
            ShowLanguageStatus(L.F("Admin.LanguageExported", dialog.FileName));
        }
        catch (Exception ex)
        {
            ShowLanguageStatus(L.F("Admin.LanguageExportFailed", ex.Message));
        }
    }

    private void OnRemoveLanguageClick(object sender, RoutedEventArgs e)
    {
        if (LanguageComboBox.SelectedItem is not LanguageOptionItem { Language: { IsBuiltIn: false } language })
            return;

        Localizer.Instance.Remove(language);
        PopulateLanguageOptions(Localizer.Auto);
        ShowLanguageStatus(L.F("Admin.LanguageRemoved", language.Name));
    }

    private static string[] BeautyFilterLevels => [L.T("Beauty.Off"), L.T("Beauty.Light"), L.T("Beauty.Medium"), L.T("Beauty.Strong")];

    private void ShowEventFolderInfo()
    {
        EventFolderInfoText.Text = _settingsService.Current.EventStartDate is { } started
                                   && DateOnly.TryParse(started, System.Globalization.CultureInfo.InvariantCulture, out var date)
            ? L.F("Admin.EventRunningSince", _storage.GetEventFolderName(), date.ToString(L.T("Format.Date")))
            : L.F("Admin.EventStartsWithFirst", _storage.GetEventFolderName());
    }

    private void OnStartNewEventClick(object sender, RoutedEventArgs e)
    {
        _startNewEvent = true;
        EventFolderInfoText.Text = L.T("Admin.NewEventPendingIcon");
    }

    private void OnAboutClick(object sender, RoutedEventArgs e)
    {
        var aboutDialog = new AboutDialog { Owner = this };
        aboutDialog.ShowDialog();
    }

    private void OnExitAppClick(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(this,
            L.T("Admin.QuitConfirm"),
            L.T("Admin.QuitConfirmTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            ExitRequested = true;
            Close();
        }
    }


    // ==================== PRINT QUOTA ====================

    private void OnPrintQuotaChanged(object? sender, EventArgs e) => Dispatcher.InvokeAsync(UpdateQuotaStatus);

    private void OnQuotaLimitChanged(object sender, SelectionChangedEventArgs e) => UpdateQuotaStatus();

    private void UpdateQuotaStatus()
    {
        if (QuotaStatusText is null || _printQuota is null)
            return;
        var limit = QuotaLimitComboBox.SelectedItem is int selected ? selected : _settingsService.Current.PrintQuotaLimit;
        QuotaStatusText.Text = L.F("Admin.QuotaStatus", _printQuota.Used, _printQuota.Remaining(limit), limit);
    }

    private void OnResetQuotaClick(object sender, RoutedEventArgs e)
    {
        // Admin is authenticated; ask once more so a single tap cannot wipe the counter.
        var result = MessageBox.Show(this,
            L.T("Admin.QuotaResetConfirm"),
            L.T("Admin.QuotaResetConfirmTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes)
            return;

        _printQuota.Reset();
        UpdateQuotaStatus();
        QuotaResetStatusText.Text = L.T("Admin.QuotaResetDone");
        QuotaResetStatusText.Visibility = Visibility.Visible;
    }

    // ==================== PNG FRAMES ====================

    private static BitmapImage? LoadBitmapImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private void PopulateFramesList()
    {
        FramesListPanel.Children.Clear();
        var frames = _frameStore.GetAllFrames()
            .OrderBy(frame => frame.Category)
            .ThenBy(frame => frame.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        FramesEmptyText.Visibility = frames.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FrameCategory? lastCategory = null;

        foreach (var frame in frames)
        {
            if (lastCategory != frame.Category)
            {
                lastCategory = frame.Category;
                FramesListPanel.Children.Add(new TextBlock
                {
                    Text = L.T(frame.IsStrip ? "Admin.FrameCategoryStrip" : "Admin.FrameCategoryClassic").ToUpperInvariant(),
                    Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xD6, 0xCB, 0xB0)),
                    FontWeight = FontWeights.Bold,
                    FontSize = 12,
                    Margin = new Thickness(0, 6, 0, 0),
                });
            }

            var activeFrameId = frame.IsStrip ? _selectedStripFrameId : _selectedFrameId;
            var isActive = string.Equals(frame.Id, activeFrameId, StringComparison.OrdinalIgnoreCase);
            var row = new Border
            {
                Background = new SolidColorBrush(isActive
                    ? Color.FromArgb(0x30, 0xC2, 0xA5, 0x66)
                    : Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
                BorderBrush = new SolidColorBrush(isActive
                    ? Color.FromArgb(0xFF, 0xC2, 0xA5, 0x66)
                    : Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 8),
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(124) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var thumbnailImage = LoadBitmapImage(frame.ImagePath);
            var thumbBorder = new Border
            {
                Width = 120,
                Height = 80,
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x20, 0x20, 0x20)),
                Child = thumbnailImage is not null
                    ? new Image { Source = thumbnailImage, Stretch = Stretch.Uniform }
                    : new TextBlock { Text = "PNG", Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center },
            };
            Grid.SetColumn(thumbBorder, 0);
            grid.Children.Add(thumbBorder);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            info.Children.Add(new TextBlock
            {
                Text = frame.Name,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
            });
            var categoryText = L.T(frame.IsStrip ? "Admin.FrameCategoryStrip" : "Admin.FrameCategoryClassic");
            info.Children.Add(new TextBlock
            {
                Text = isActive
                    ? $"● {L.T("Admin.FrameActive")} · {categoryText} · {L.F("Admin.FrameZonesCount", frame.Slots.Count)}"
                    : $"{categoryText} · {L.F("Admin.FrameZonesCount", frame.Slots.Count)}",
                Foreground = isActive
                    ? new SolidColorBrush(Color.FromArgb(0xFF, 0xC2, 0xA5, 0x66))
                    : new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
                FontSize = 11,
            });
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };

            Button MakeButton(string content, Action handler)
            {
                var button = new Button
                {
                    Content = content,
                    Style = (Style)FindResource("TouchGlassButton"),
                    Padding = new Thickness(14, 8, 14, 8),
                    MinHeight = 42,
                    FontSize = 14,
                    Margin = new Thickness(6, 0, 0, 0),
                };
                button.Click += (_, _) => handler();
                return button;
            }

            buttons.Children.Add(MakeButton(L.T("Admin.FrameUse"), () =>
            {
                SelectFrame(frame.Id);
                ShowPngStatus(L.T("Admin.FrameLoaded"));
            }));
            buttons.Children.Add(MakeButton(L.T("Admin.FrameVisualize"), () => OpenFrameEditor(frame.Id)));
            buttons.Children.Add(MakeButton(L.T("Admin.FrameDelete"), () =>
            {
                _frameStore.Delete(frame.Id);
                var wasSelected = false;
                if (string.Equals(frame.Id, _selectedFrameId, StringComparison.OrdinalIgnoreCase))
                {
                    _selectedFrameId = null;
                    wasSelected = true;
                }
                if (string.Equals(frame.Id, _selectedStripFrameId, StringComparison.OrdinalIgnoreCase))
                {
                    _selectedStripFrameId = null;
                    wasSelected = true;
                }
                if (wasSelected)
                    PersistFrameSelection();
                PopulateFramesList();
                ShowPngStatus(L.T("Admin.FrameDeleted"));
            }));

            Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);

            row.Child = grid;
            FramesListPanel.Children.Add(row);
        }
    }

    private void PersistFrameSelection()
    {
        var copy = _settingsService.Current.Clone();
        copy.SelectedFrameId = _selectedFrameId;
        copy.SelectedStripFrameId = _selectedStripFrameId;
        // An explicit choice ("Use" or "Remove frame") must take effect immediately: random frame
        // selection would otherwise keep putting a frame on every photo after "Remove frame".
        copy.RandomFrameEnabled = false;
        _settingsService.Update(copy, notify: false);
        RandomFrameCheckBox.IsChecked = false;
    }

    private void SelectFrame(string? frameId)
    {
        if (frameId is null)
        {
            _selectedFrameId = null;
            _selectedStripFrameId = null;
        }
        else if (_frameStore.GetById(frameId) is { } frame)
        {
            if (frame.IsStrip)
                _selectedStripFrameId = frame.Id;
            else
                _selectedFrameId = frame.Id;
        }

        PersistFrameSelection();
        PopulateFramesList();
    }

    private void OnLoadOverlayPngClick(object sender, RoutedEventArgs e) => ImportFrame(FrameCategory.Classic);

    private void OnLoadStripFramePngClick(object sender, RoutedEventArgs e) => ImportFrame(FrameCategory.Strip);

    private void ImportFrame(FrameCategory category)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = L.T("Admin.PngDialogTitle"),
            Filter = "PNG (*.png)|*.png",
        };
        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var frame = _frameStore.ImportPng(dialog.FileName, category: category);
            SelectFrame(frame.Id);
            ShowPngStatus(L.T(frame.IsStrip ? "Admin.FrameStripLoaded" : "Admin.FrameLoaded"));
        }
        catch (Exception ex)
        {
            ShowPngStatus(L.F("Admin.FrameFailed", ex.Message));
        }
    }

    private void OnClearOverlayPngClick(object sender, RoutedEventArgs e)
    {
        SelectFrame(null);
        ShowPngStatus(L.T("Admin.FrameRemoved"));
    }

    private void ShowPngStatus(string text)
    {
        PngStatusText.Text = text;
        PngStatusText.Visibility = Visibility.Visible;
    }

    private void OpenFrameEditor(string frameId)
    {
        var frame = _frameStore.GetById(frameId);
        if (frame is null)
            return;

        _editingFrame = frame.Clone();
        if (_editingFrame.Slots.Count == 0)
        {
            _editingFrame.Slots.Add(new TemplateSlot
            {
                Index = 0,
                X = 0,
                Y = 0,
                Width = _editingFrame.Width,
                Height = _editingFrame.Height,
            });
        }

        FrameEditorNameText.Text = frame.IsStrip
            ? $"{frame.Name} · {L.T("Admin.FrameCategoryStrip")}"
            : frame.Name;
        FramePreviewHintText.Text = L.T(frame.IsStrip ? "Admin.FramePreviewHintStrip" : "Admin.FramePreviewHint");
        FrameSlotSelectorPanel.Visibility = frame.IsStrip ? Visibility.Collapsed : Visibility.Visible;
        FrameEditorStatusText.Text = string.Empty;
        RebuildFrameEditorPreview(0);
        FrameEditorOverlay.Visibility = Visibility.Visible;
    }

    private void RebuildFrameEditorPreview(int selectedSlotIndex)
    {
        if (_editingFrame is null)
            return;

        if (_editingFrame.Slots.Count == 0)
        {
            _editingFrame.Slots.Add(new TemplateSlot
            {
                Index = 0, X = 0, Y = 0,
                Width = _editingFrame.Width,
                Height = _editingFrame.Height,
            });
        }

        _editingSlotIndex = Math.Clamp(selectedSlotIndex, 0, _editingFrame.Slots.Count - 1);
        _updatingFrameEditor = true;

        FramePreviewCanvas.Children.Clear();
        _frameSlotBorders.Clear();

        var maxPreviewWidth = 680.0;
        var maxPreviewHeight = 340.0;
        _framePreviewScale = Math.Min(
            maxPreviewWidth / Math.Max(1, _editingFrame.Width),
            maxPreviewHeight / Math.Max(1, _editingFrame.Height));
        _framePreviewScale = Math.Max(0.01, _framePreviewScale);
        var previewWidth = _editingFrame.Width * _framePreviewScale;
        var previewHeight = _editingFrame.Height * _framePreviewScale;
        FramePreviewCanvas.Width = previewWidth;
        FramePreviewCanvas.Height = previewHeight;

        foreach (var _ in _editingFrame.Slots)
        {
            var border = new Border { CornerRadius = new CornerRadius(2) };
            _frameSlotBorders.Add(border);
            FramePreviewCanvas.Children.Add(border);
        }

        var frameBitmap = LoadBitmapImage(_editingFrame.ImagePath);
        if (frameBitmap is not null)
        {
            var image = new Image
            {
                Source = frameBitmap,
                Stretch = Stretch.Fill,
                Width = previewWidth,
                Height = previewHeight,
            };
            Canvas.SetLeft(image, 0);
            Canvas.SetTop(image, 0);
            FramePreviewCanvas.Children.Add(image);
        }

        FrameSlotComboBox.ItemsSource = _editingFrame.Slots.Select((_, i) => L.F("Admin.FrameSlotOption", i + 1)).ToList();
        FrameSlotComboBox.SelectedIndex = _editingSlotIndex;
        FrameDeleteZoneButton.IsEnabled = _editingFrame.Slots.Count > 1;
        LoadSlidersFromSelectedSlot();
        _updatingFrameEditor = false;
        UpdateFramePreview();
    }

    private void OnAddFrameSlotClick(object sender, RoutedEventArgs e)
    {
        if (_editingFrame is null || _editingFrame.IsStrip)
            return;

        var width = Math.Max(1f, _editingFrame.Width * 0.5f);
        var height = Math.Max(1f, _editingFrame.Height * 0.5f);
        var offset = (_editingFrame.Slots.Count % 5) * 20f;
        var x = Math.Clamp((_editingFrame.Width - width) / 2f + offset, 0, Math.Max(0, _editingFrame.Width - width));
        var y = Math.Clamp((_editingFrame.Height - height) / 2f + offset, 0, Math.Max(0, _editingFrame.Height - height));
        _editingFrame.Slots.Add(new TemplateSlot
        {
            Index = _editingFrame.Slots.Count,
            X = x,
            Y = y,
            Width = width,
            Height = height,
        });
        RebuildFrameEditorPreview(_editingFrame.Slots.Count - 1);
    }

    private void OnDeleteFrameSlotClick(object sender, RoutedEventArgs e)
    {
        if (_editingFrame is null || _editingFrame.IsStrip || _editingFrame.Slots.Count <= 1)
            return;

        var index = Math.Clamp(_editingSlotIndex, 0, _editingFrame.Slots.Count - 1);
        _editingFrame.Slots.RemoveAt(index);
        for (var i = 0; i < _editingFrame.Slots.Count; i++)
            _editingFrame.Slots[i].Index = i;
        RebuildFrameEditorPreview(Math.Min(index, _editingFrame.Slots.Count - 1));
    }

    private void OnRedetectFrameSlotsClick(object sender, RoutedEventArgs e)
    {
        if (_editingFrame is null)
            return;

        try
        {
            if (string.IsNullOrWhiteSpace(_editingFrame.ImagePath) || !File.Exists(_editingFrame.ImagePath))
                return;
            var detected = FrameStore.DetectPhotoSlotsFromFile(_editingFrame.ImagePath);
            if (_editingFrame.IsStrip)
            {
                _editingFrame.Slots = FrameStore.PrepareStripSlots(detected);
                _editingFrame.CutLineX = _editingFrame.Width / 2f;
            }
            else
            {
                _editingFrame.Slots = detected;
            }
            RebuildFrameEditorPreview(0);
            FrameEditorStatusText.Text = L.T("Admin.FrameAutoAdjusted");
        }
        catch
        {
            // Keep the current zones if the PNG cannot be read again
        }
    }

    private void OnResetFrameEditorClick(object sender, RoutedEventArgs e)
    {
        if (_editingFrame is null)
            return;

        var saved = _frameStore.GetById(_editingFrame.Id);
        if (saved is null)
            return;

        _editingFrame.CutLineX = saved.CutLineX;
        _editingFrame.Slots = saved.Slots.Select(slot => new TemplateSlot
        {
            Index = slot.Index,
            X = slot.X,
            Y = slot.Y,
            Width = slot.Width,
            Height = slot.Height,
            CornerRadius = slot.CornerRadius,
            RotationDegrees = slot.RotationDegrees,
            BorderWidth = slot.BorderWidth,
            BorderColorHex = slot.BorderColorHex,
        }).ToList();
        RebuildFrameEditorPreview(0);
        FrameEditorStatusText.Text = L.T("Admin.FrameResetDone");
    }

    private void LoadSlidersFromSelectedSlot()
    {
        if (_editingFrame is null || _editingFrame.Slots.Count == 0)
            return;
        if (!_editingFrame.IsStrip && (_editingSlotIndex < 0 || _editingSlotIndex >= _editingFrame.Slots.Count))
            return;

        float x, y, width, height;
        if (_editingFrame.IsStrip)
        {
            (x, y, width, height) = _editingFrame.GetSharedZone();
        }
        else
        {
            var slot = _editingFrame.Slots[_editingSlotIndex];
            (x, y, width, height) = (slot.X, slot.Y, slot.Width, slot.Height);
        }

        _updatingFrameEditor = true;
        ConfigureSlider(FrameXSlider, 0, _editingFrame.Width, x);
        ConfigureSlider(FrameYSlider, 0, _editingFrame.Height, y);
        ConfigureSlider(FrameWidthSlider, 1, _editingFrame.Width, width);
        ConfigureSlider(FrameHeightSlider, 1, _editingFrame.Height, height);
        FrameXValueText.Text = ((int)Math.Round(x)).ToString();
        FrameYValueText.Text = ((int)Math.Round(y)).ToString();
        FrameWidthValueText.Text = ((int)Math.Round(width)).ToString();
        FrameHeightValueText.Text = ((int)Math.Round(height)).ToString();
        _updatingFrameEditor = false;
    }

    private static void ConfigureSlider(Slider slider, double minimum, double maximum, float value)
    {
        slider.Minimum = minimum;
        slider.Maximum = Math.Max(minimum + 1, maximum);
        slider.Value = Math.Clamp(value, (float)slider.Minimum, (float)slider.Maximum);
    }

    private void UpdateFramePreview()
    {
        if (_editingFrame is null)
            return;

        for (var i = 0; i < _editingFrame.Slots.Count && i < _frameSlotBorders.Count; i++)
        {
            var slot = _editingFrame.Slots[i];
            var border = _frameSlotBorders[i];
            var selected = !_editingFrame.IsStrip && i == _editingSlotIndex;
            border.Background = new SolidColorBrush(selected
                ? Color.FromArgb(0xFF, 0xFF, 0x2A, 0x2A)
                : Color.FromArgb(0xCC, 0xD0, 0x20, 0x20));
            border.BorderBrush = selected ? Brushes.White : null;
            border.BorderThickness = selected ? new Thickness(2) : new Thickness(0);
            Canvas.SetLeft(border, slot.X * _framePreviewScale);
            Canvas.SetTop(border, slot.Y * _framePreviewScale);
            border.Width = Math.Max(1, slot.Width * _framePreviewScale);
            border.Height = Math.Max(1, slot.Height * _framePreviewScale);
        }
    }

    private void OnFrameSlotSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_editingFrame is null || FrameSlotComboBox.SelectedIndex < 0 || FrameSlotComboBox.SelectedIndex >= _editingFrame.Slots.Count)
            return;
        _editingSlotIndex = FrameSlotComboBox.SelectedIndex;
        if (_updatingFrameEditor)
            return;
        LoadSlidersFromSelectedSlot();
        UpdateFramePreview();
    }

    private void OnFrameSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingFrameEditor || _editingFrame is null || _editingFrame.Slots.Count == 0)
            return;

        var x = Math.Clamp((float)Math.Round(FrameXSlider.Value), 0, _editingFrame.Width);
        var y = Math.Clamp((float)Math.Round(FrameYSlider.Value), 0, _editingFrame.Height);
        var width = Math.Clamp((float)Math.Round(FrameWidthSlider.Value), 1, _editingFrame.Width);
        var height = Math.Clamp((float)Math.Round(FrameHeightSlider.Value), 1, _editingFrame.Height);

        if (_editingFrame.IsStrip)
        {
            _editingFrame.ApplySharedZone(x, y, width, height);
        }
        else
        {
            if (_editingSlotIndex < 0 || _editingSlotIndex >= _editingFrame.Slots.Count)
                return;
            var slot = _editingFrame.Slots[_editingSlotIndex];
            slot.X = x;
            slot.Y = y;
            slot.Width = width;
            slot.Height = height;
        }

        FrameXValueText.Text = ((int)x).ToString();
        FrameYValueText.Text = ((int)y).ToString();
        FrameWidthValueText.Text = ((int)width).ToString();
        FrameHeightValueText.Text = ((int)height).ToString();
        UpdateFramePreview();
    }

    private void OnSaveFrameEditorClick(object sender, RoutedEventArgs e)
    {
        if (_editingFrame is null)
            return;
        var original = _frameStore.GetById(_editingFrame.Id);
        if (original is not null)
        {
            original.CutLineX = _editingFrame.CutLineX;
            original.Slots = _editingFrame.Slots.Select(slot => new TemplateSlot
            {
                Index = slot.Index,
                X = slot.X,
                Y = slot.Y,
                Width = slot.Width,
                Height = slot.Height,
                CornerRadius = slot.CornerRadius,
                RotationDegrees = slot.RotationDegrees,
                BorderWidth = slot.BorderWidth,
                BorderColorHex = slot.BorderColorHex,
            }).ToList();
            _frameStore.Save(original);
        }

        CloseFrameEditor();
        PopulateFramesList();
        ShowPngStatus(L.T("Admin.FrameSaved"));
    }

    private void OnCloseFrameEditorClick(object sender, RoutedEventArgs e) => CloseFrameEditor();

    private void CloseFrameEditor()
    {
        FrameEditorOverlay.Visibility = Visibility.Collapsed;
        FramePreviewCanvas.Children.Clear();
        _frameSlotBorders.Clear();
        _editingFrame = null;
        _updatingFrameEditor = false;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private async void OnTakeTestPhotoClick(object sender, RoutedEventArgs e)
    {
        TakeTestPhotoButton.IsEnabled = false;
        TakeTestPhotoButton.Content = L.T("Admin.TestPhotoRunning");

        try
        {
            CameraOptionItem? selectedCam = CameraSelectionComboBox.SelectedItem as CameraOptionItem;
            var useSimulation = SimulationCameraCheckBox.IsChecked == true;
            if (!useSimulation && selectedCam is null)
            {
                MessageBox.Show(this, L.T("Admin.SelectCameraFirst"), L.T("Admin.TestPhotoTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dslrSettings = new DslrCameraSettings();
            if (CameraIsoComboBox.SelectedItem is DslrOption iso) dslrSettings.Iso = iso.Value;
            if (CameraShutterComboBox.SelectedItem is DslrOption shutter) dslrSettings.ShutterSpeed = shutter.Value;
            if (CameraApertureComboBox.SelectedItem is DslrOption aperture) dslrSettings.Aperture = aperture.Value;
            if (CameraWhiteBalanceComboBox.SelectedItem is DslrOption wb) dslrSettings.WhiteBalance = wb.Value;
            if (CameraExposureCompComboBox.SelectedItem is DslrOption ev) dslrSettings.ExposureCompensation = ev.Value;

            var tempSettings = _settingsService.Current.Clone();
            if (useSimulation)
            {
                tempSettings.CameraBackend = CameraBackend.Simulated;
                tempSettings.WebcamDeviceId = null;
            }
            else
            {
                tempSettings.CameraBackend = selectedCam!.Backend;
                tempSettings.WebcamDeviceId = selectedCam.DeviceId;
            }
            tempSettings.CameraControl = dslrSettings;

            ICameraService? camera = null;
            bool shouldDispose = false;

            if (_cameraManager != null)
            {
                camera = await _cameraManager.GetCameraAsync(tempSettings);
            }
            else
            {
                camera = tempSettings.CameraBackend switch
                {
                    CameraBackend.Webcam => new WebcamCamera(tempSettings.WebcamDeviceId),
                    CameraBackend.Dslr or CameraBackend.Nikon => new DslrCamera(tempSettings),
                    _ => new SimulatedCamera()
                };
                shouldDispose = true;
                await camera.ConnectAsync();
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var photo = await camera.CapturePhotoAsync(cts.Token);

            if (photo.JpegData is { Length: > 100 })
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.StreamSource = new MemoryStream(photo.JpegData);
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.EndInit();
                bi.Freeze();

                TestPhotoImage.Source = bi;
                TestPhotoStatusText.Text = L.F("Admin.TestPhotoInfo", bi.PixelWidth, bi.PixelHeight, photo.JpegData.Length / 1024, DateTime.Now);
                TestPhotoOverlay.Visibility = Visibility.Visible;
            }
            else
            {
                MessageBox.Show(this, L.T("Admin.TestPhotoNoData"), L.T("Admin.TestPhotoTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            if (shouldDispose && camera != null)
            {
                await camera.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, L.F("Admin.TestPhotoFailed", ex.Message), L.T("Admin.TestPhotoErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            TakeTestPhotoButton.IsEnabled = true;
            TakeTestPhotoButton.Content = L.T("Admin.TestPhotoButton");
            _ = UpdateCameraPreviewAsync();
        }
    }

    private void OnCloseTestPhotoClick(object sender, RoutedEventArgs e)
    {
        TestPhotoOverlay.Visibility = Visibility.Collapsed;
        TestPhotoImage.Source = null;
    }
}
