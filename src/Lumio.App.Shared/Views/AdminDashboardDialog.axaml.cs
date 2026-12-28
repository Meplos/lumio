using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Lumio.App.Avalonia.Theming;
using Lumio.Camera;
using Lumio.Core.Camera;
using Lumio.Core.Localization;
using Lumio.Core.Settings;
using Lumio.Core.Storage;
using Lumio.Core.Theming;
using Lumio.Core.Updates;
using Lumio.Imaging;
using Lumio.Printing;

namespace Lumio.App.Avalonia.Views;

public sealed record CameraOptionItem(string DisplayName, CameraBackend Backend, string? DeviceId)
{
    public override string ToString() => DisplayName;
}

public sealed record PrinterOptionItem(string DisplayName, string Name)
{
    public override string ToString() => DisplayName;
}

public sealed record SimFaultOption(string DisplayName, SimulatedPrinterFault Fault)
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

public sealed record ThemeOptionItem(string DisplayName, BoothTheme Theme)
{
    public override string ToString() => DisplayName;
}

public partial class AdminDashboardDialog : UserControl
{
    private readonly SettingsService _settingsService;
    private readonly EventStorage _storage;
    private readonly SelphyPrintService _printService;
    private readonly FrameStore _frameStore;
    private readonly LogoStore _logoStore;
    private readonly PrintQuotaService _printQuota;
    private readonly SimulatedSelphyPrinter _simulatedPrinter;
    private IReadOnlyList<SimFaultOption> _simFaultOptions = [];
    private bool _updatingSimFault;
    private bool _suppressSimWindowAutoOpen;
    private TextBox? _currentFocusedTextBox;
    private UiTimer? _hardwareScanTimer;
    private int _isScanningHardware;
    private string? _selectedFrameId;
    private string? _selectedStripFrameId;
    private BoothFrame? _editingFrame;
    private int _editingSlotIndex;
    private double _framePreviewScale = 1.0;
    private bool _updatingFrameEditor;
    private bool _themeSelectionInitializing;
    private string? _customLogoPath;
    private Bitmap? _logoPreviewBitmap;
    private Bitmap? _framePreviewBitmap;
    private readonly List<Bitmap> _frameThumbnails = [];
    private readonly List<Border> _frameSlotBorders = [];

    public bool ExitRequested { get; private set; }
    public event EventHandler? Closed;
    public event Action? AboutRequested;

    public AdminDashboardDialog() : this(
        new SettingsService(new SettingsStore()),
        new EventStorage(new SettingsService(new SettingsStore()), TimeProvider.System),
        new SelphyPrintService())
    {
    }

    public AdminDashboardDialog(
        SettingsService settingsService,
        EventStorage storage,
        SelphyPrintService? printService = null,
        PrintQuotaService? printQuota = null,
        FrameStore? frameStore = null,
        LogoStore? logoStore = null,
        SimulatedSelphyPrinter? simulatedPrinter = null)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _storage = storage;
        _printService = printService ?? new SelphyPrintService();
        _frameStore = frameStore ?? new FrameStore();
        _logoStore = logoStore ?? new LogoStore();
        _printQuota = printQuota ?? new PrintQuotaService();
        _simulatedPrinter = simulatedPrinter ?? SimulatedSelphyPrinter.Instance;
        _selectedFrameId = _frameStore.GetById(_settingsService.Current.SelectedFrameId, FrameCategory.Classic)?.Id;
        _selectedStripFrameId = _frameStore.GetById(_settingsService.Current.SelectedStripFrameId, FrameCategory.Strip)?.Id;
        var configuredLogo = _settingsService.Current.CustomLogoPath;
        _customLogoPath = !string.IsNullOrWhiteSpace(configuredLogo) && File.Exists(configuredLogo)
            ? configuredLogo
            : _logoStore.GetLogoPath();
        _printQuota.Changed += OnPrintQuotaChanged;
        _simulatedPrinter.Changed += OnSimulatedPrinterChanged;
        PopulateSimFaultOptions();

        LoadSettings();
        _ = ShowVersionInfoAsync();
        _ = PopulateCameraOptionsAsync();
        PopulateDslrOptions();
        PopulatePrinterOptions();
        UpdateSimulatedPrinterUi();
        PopulateFramesList();
        PopulateBrandingOptions();
        PopulateUsbDrives();

        Closed += (_, _) =>
        {
            _hardwareScanTimer?.Stop();
            _hardwareScanTimer = null;
            _printQuota.Changed -= OnPrintQuotaChanged;
            _simulatedPrinter.Changed -= OnSimulatedPrinterChanged;
            AvaloniaThemeApplier.Apply(_settingsService.Current.ThemeId);
            DisposeFrameBitmaps();
            DisposeLogoBitmap();
        };

        _hardwareScanTimer = new UiTimer
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _hardwareScanTimer.Tick += async (_, _) => await ScanHardwareAsync();
        _hardwareScanTimer.Start();
    }

    private async Task ScanHardwareAsync()
    {
        if (Interlocked.CompareExchange(ref _isScanningHardware, 1, 0) != 0)
            return;

        try
        {
            PopulateUsbDrives();
            await PopulateCameraOptionsAsync();
            PopulatePrinterOptions();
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

    private void LoadSettings()
    {
        var current = _settingsService.Current;
        EventNameTextBox.Text = current.EventName;
        ShowEventFolderInfo();
        OutputFolderTextBox.Text = current.OutputRoot;
        CountdownUpDown.Value = current.CountdownSeconds;
        ReviewUpDown.Value = current.ReviewSeconds;
        ModeSingleCheckBox.IsChecked = current.EnableSinglePhoto;
        ModeDoubleStripCheckBox.IsChecked = current.EnableDoubleStrip;
        ModeGifCheckBox.IsChecked = current.EnableGif;
        ModeBoomerangCheckBox.IsChecked = current.EnableBoomerang;
        ModeVideoCheckBox.IsChecked = current.EnableVideoMessages;
        EnableGalleryCheckBox.IsChecked = current.EnableGallery;
        VideoDurationUpDown.Value = current.VideoMessageDurationSeconds;
        MaxCopiesUpDown.Value = current.MaxPrintCopiesPerSession;
        AutoPrintCheckBox.IsChecked = current.AutoPrint;
        QuotaEnabledCheckBox.IsChecked = current.PrintQuotaEnabled;
        QuotaLimitComboBox.ItemsSource = BoothSettings.PrintQuotaOptions.Cast<object>().ToList();
        QuotaLimitComboBox.SelectedItem = current.PrintQuotaLimit;
        QuotaEnabledCheckBox.IsCheckedChanged += (_, _) => UpdateQuotaStatus();
        QuotaLimitComboBox.SelectionChanged += (_, _) => UpdateQuotaStatus();
        UpdateQuotaStatus();
        BorderlessPrintCheckBox.IsChecked = current.BorderlessPrint;
        MirrorLiveViewCheckBox.IsChecked = current.MirrorLiveView;
        LiveViewPowerSavingCheckBox.IsChecked = current.LiveViewOnlyDuringCapture;
        GuestLooksCheckBox.IsChecked = current.GuestLooksEnabled;
        RandomFrameCheckBox.IsChecked = current.RandomFrameEnabled;
        BeautyFilterComboBox.ItemsSource = BeautyFilterLevels;
        BeautyFilterComboBox.SelectedIndex = Math.Clamp(current.BeautyFilterStrength, 0, BeautyFilterLevels.Length - 1);
        PopulateThemeOptions(current.ThemeId);
        PopulateLanguageOptions(current.Language);
        AdminPinTextBox.Text = current.AdminPin;
        DeletePinTextBox.Text = current.DeletePin ?? string.Empty;
        OnScreenKeyboardCheckBox.IsChecked = current.OnScreenKeyboardEnabled;
    }

    private async Task PopulateCameraOptionsAsync()
    {
        try
        {
            var options = new List<CameraOptionItem>();

            if (CameraManager.CustomCameraDiscovery != null)
            {
                var customCameras = await CameraManager.CustomCameraDiscovery();
                foreach (var cam in customCameras)
                {
                    var backend = cam.Id.StartsWith("ptp:", StringComparison.OrdinalIgnoreCase)
                        ? CameraBackend.Dslr
                        : CameraBackend.Webcam;
                    options.Add(new(cam.Name, backend, cam.Id));
                }
                options.Add(new(L.T("Camera.TestCamera"), CameraBackend.Simulated, null));
            }
            else
            {
                options.Add(new(L.T("Camera.TestCamera"), CameraBackend.Simulated, null));
                options.Add(new(L.T("Camera.DslrOption"), CameraBackend.Dslr, null));

                var webcams = await WebcamCamera.FindDevicesAsync();
                foreach (var cam in webcams)
                {
                    options.Add(new(cam.Name, CameraBackend.Webcam, cam.Id));
                }
            }

            // The list is refreshed every few seconds (plugged in cameras): leave it alone when nothing changed,
            // otherwise keep what the admin picked but has not saved yet
            var previous = CameraSelectionComboBox.SelectedItem as CameraOptionItem;
            if (previous is not null && CameraSelectionComboBox.ItemsSource is IEnumerable<CameraOptionItem> shown && shown.SequenceEqual(options))
            {
                CameraDetectionStatusText.Text = L.F("Admin.CameraOptionsCount", options.Count);
                return;
            }

            CameraSelectionComboBox.ItemsSource = options;

            var current = _settingsService.Current;
            CameraOptionItem? matching = previous is null ? null : options.FirstOrDefault(o => o == previous);
            if (matching is null && !string.IsNullOrEmpty(current.WebcamDeviceId))
            {
                matching = options.FirstOrDefault(o => o.DeviceId == current.WebcamDeviceId);
            }
            matching ??= options.FirstOrDefault(o => o.Backend == current.CameraBackend);
            if (matching is null && current.CameraBackend == CameraBackend.Nikon)
            {
                matching = options.FirstOrDefault(o => o.Backend == CameraBackend.Dslr);
            }
            matching ??= options.FirstOrDefault();

            CameraSelectionComboBox.SelectedItem = matching;
            CameraDetectionStatusText.Text = L.F("Admin.CameraOptionsCount", options.Count);
        }
        catch (Exception ex)
        {
            CameraDetectionStatusText.Text = L.F("Admin.CameraDetectionError", ex.Message);
        }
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

    private void PopulatePrinterOptions()
    {
        try
        {
            var installed = SelphyPrintService.GetInstalledPrinters();
            var options = new List<PrinterOptionItem>();

            foreach (var p in installed)
            {
                var label = SimulatedSelphyPrinter.IsSimulatedPrinter(p.Name)
                    ? $"{p.Name}{L.T("Printer.SimulationSuffix")}"
                    : p.IsSelphy ? $"{p.Name}{L.T("Printer.SelphySuffix")}" : p.Name;
                if (p.IsDefault) label += L.T("Printer.DefaultSuffix");
                options.Add(new PrinterOptionItem(label, p.Name));
            }

            if (options.Count == 0)
            {
                options.Add(new PrinterOptionItem(L.T("Printer.NoneFoundCups"), string.Empty));
            }

            // Refreshed every few seconds: keep an unsaved choice instead of jumping back to the saved printer
            var previous = PrinterComboBox.SelectedItem as PrinterOptionItem;
            if (previous is not null && PrinterComboBox.ItemsSource is IEnumerable<PrinterOptionItem> shown && shown.SequenceEqual(options))
                return;

            PrinterComboBox.ItemsSource = options;

            var current = _settingsService.Current;
            var selected = (previous is null ? null : options.FirstOrDefault(o => o == previous))
                           ?? options.FirstOrDefault(o => o.Name == current.SelectedPrinter)
                           ?? options.FirstOrDefault(o => o.DisplayName.Contains("Selphy", StringComparison.OrdinalIgnoreCase))
                           ?? options.FirstOrDefault();

            _suppressSimWindowAutoOpen = true;
            try
            {
                PrinterComboBox.SelectedItem = selected;
            }
            finally
            {
                _suppressSimWindowAutoOpen = false;
            }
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

    private void DisposeLogoBitmap()
    {
        try { _logoPreviewBitmap?.Dispose(); } catch { }
        _logoPreviewBitmap = null;
    }

    private void UpdateLogoPreview(string? statusMessage = null)
    {
        DisposeLogoBitmap();
        var hasLogo = !string.IsNullOrWhiteSpace(_customLogoPath) && File.Exists(_customLogoPath);
        if (hasLogo)
        {
            try
            {
                _logoPreviewBitmap = new Bitmap(_customLogoPath!);
                LogoPreviewImage.Source = _logoPreviewBitmap;
            }
            catch
            {
                hasLogo = false;
                LogoPreviewImage.Source = null;
            }
        }
        else
        {
            LogoPreviewImage.Source = null;
        }

        LogoStatusText.Text = statusMessage ?? (hasLogo
            ? L.F("Admin.LogoCurrent", Path.GetFileName(_customLogoPath!))
            : L.T("Admin.LogoNoneImported"));
        RemoveLogoButton.IsEnabled = hasLogo;
        ShowLogoCheckBox.IsEnabled = hasLogo;
    }

    private async void OnImportLogoClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T("Admin.LogoDialogTitle"),
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType(L.T("Admin.LogoFileType"))
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"],
                        AppleUniformTypeIdentifiers = ["public.image"],
                        MimeTypes = ["image/png", "image/jpeg", "image/webp", "image/bmp"],
                    }
                ],
            });
            if (files.Count == 0)
                return;

            await using var stream = await files[0].OpenReadAsync();
            _customLogoPath = _logoStore.Import(stream, files[0].Name);
            ShowLogoCheckBox.IsChecked = true;
            UpdateLogoPreview(L.T("Admin.LogoImported"));
        }
        catch (Exception ex)
        {
            UpdateLogoPreview(L.F("Admin.LogoImportFailed", ex.Message));
        }
    }

    private void OnRemoveLogoClick(object? sender, RoutedEventArgs e)
    {
        _customLogoPath = null;
        _logoStore.Delete();
        ShowLogoCheckBox.IsChecked = false;
        UpdateLogoPreview(L.T("Admin.LogoRemoved"));
    }

    #region On-Screen Keyboard Handling

    private void OnInputGotFocus(object? sender, global::Avalonia.Input.FocusChangedEventArgs e)
    {
        if (sender is TextBox tb)
        {
            _currentFocusedTextBox = tb;
            if (OnScreenKeyboardCheckBox.IsChecked == true)
            {
                OnScreenKeyboardBorder.IsVisible = true;
            }
        }
    }

    private void OnKeyboardToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (OnScreenKeyboardCheckBox.IsChecked == true)
        {
            OnScreenKeyboardBorder.IsVisible = true;
            _currentFocusedTextBox ??= EventNameTextBox;
        }
        else
        {
            OnScreenKeyboardBorder.IsVisible = false;
        }
    }

    private void OnCloseKeyboardClick(object? sender, RoutedEventArgs e)
    {
        OnScreenKeyboardBorder.IsVisible = false;
    }

    private void OnKeyClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string key && _currentFocusedTextBox is not null)
        {
            var tb = _currentFocusedTextBox;
            var text = tb.Text ?? string.Empty;
            var caret = tb.CaretIndex;
            if (caret < 0 || caret > text.Length) caret = text.Length;

            tb.Text = text.Insert(caret, key);
            tb.CaretIndex = caret + key.Length;
            tb.Focus();
        }
    }

    private void OnBackspaceClick(object? sender, RoutedEventArgs e)
    {
        if (_currentFocusedTextBox is not null)
        {
            var tb = _currentFocusedTextBox;
            var text = tb.Text ?? string.Empty;
            var caret = tb.CaretIndex;

            if (tb.SelectionStart != tb.SelectionEnd)
            {
                var start = Math.Min(tb.SelectionStart, tb.SelectionEnd);
                var length = Math.Abs(tb.SelectionEnd - tb.SelectionStart);
                tb.Text = text.Remove(start, length);
                tb.CaretIndex = start;
            }
            else if (caret > 0 && caret <= text.Length)
            {
                tb.Text = text.Remove(caret - 1, 1);
                tb.CaretIndex = caret - 1;
            }
            tb.Focus();
        }
    }

    #endregion

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        var copy = _settingsService.Current.Clone();
        if (!string.IsNullOrWhiteSpace(EventNameTextBox.Text))
            copy.EventName = EventNameTextBox.Text.Trim();
        // A new event (or a renamed one) gets its own folder, dated with its first photo
        if (_startNewEvent || copy.EventName != _settingsService.Current.EventName)
            copy.EventStartDate = null;
        if (!string.IsNullOrWhiteSpace(OutputFolderTextBox.Text))
            copy.OutputRoot = OutputFolderTextBox.Text.Trim();

        copy.CountdownSeconds = (int)(CountdownUpDown.Value ?? 3);
        copy.ReviewSeconds = (int)(ReviewUpDown.Value ?? 12);
        copy.EnableSinglePhoto = ModeSingleCheckBox.IsChecked ?? true;
        copy.EnableDoubleStrip = ModeDoubleStripCheckBox.IsChecked ?? true;
        copy.EnableGif = ModeGifCheckBox.IsChecked ?? false;
        copy.EnableBoomerang = ModeBoomerangCheckBox.IsChecked ?? false;
        copy.EnableVideoMessages = ModeVideoCheckBox.IsChecked ?? false;
        copy.EnableGallery = EnableGalleryCheckBox.IsChecked ?? false;
        copy.VideoMessageDurationSeconds = (int)(VideoDurationUpDown.Value ?? 20);
        copy.MaxPrintCopiesPerSession = (int)(MaxCopiesUpDown.Value ?? 2);
        copy.AutoPrint = AutoPrintCheckBox.IsChecked ?? false;
        copy.PrintQuotaEnabled = QuotaEnabledCheckBox.IsChecked ?? false;
        if (QuotaLimitComboBox.SelectedItem is int limit)
            copy.PrintQuotaLimit = limit;
        copy.BorderlessPrint = BorderlessPrintCheckBox.IsChecked ?? true;
        copy.MirrorLiveView = MirrorLiveViewCheckBox.IsChecked ?? false;
        copy.ThemeId = (ThemeComboBox.SelectedItem as ThemeOptionItem)?.Theme.Id ?? ThemeCatalog.DefaultId;
        copy.Language = (LanguageComboBox.SelectedItem as LanguageOptionItem)?.Code ?? Localizer.Auto;
        copy.LiveViewOnlyDuringCapture = LiveViewPowerSavingCheckBox.IsChecked ?? true;
        copy.GuestLooksEnabled = GuestLooksCheckBox.IsChecked ?? true;
        copy.RandomFrameEnabled = RandomFrameCheckBox.IsChecked ?? true;
        copy.BeautyFilterStrength = Math.Max(0, BeautyFilterComboBox.SelectedIndex);
        copy.OnScreenKeyboardEnabled = OnScreenKeyboardCheckBox.IsChecked ?? false;

        if (!string.IsNullOrWhiteSpace(AdminPinTextBox.Text))
            copy.AdminPin = AdminPinTextBox.Text.Trim();
        copy.DeletePin = string.IsNullOrWhiteSpace(DeletePinTextBox.Text) ? null : DeletePinTextBox.Text.Trim();

        if (CameraSelectionComboBox.SelectedItem is CameraOptionItem selectedCam)
        {
            copy.CameraBackend = selectedCam.Backend;
            copy.WebcamDeviceId = selectedCam.DeviceId;
        }

        if (PrinterComboBox.SelectedItem is PrinterOptionItem selectedPrinter && !string.IsNullOrEmpty(selectedPrinter.Name))
        {
            copy.SelectedPrinter = selectedPrinter.Name;
        }

        copy.SelectedFrameId = _selectedFrameId;
        copy.SelectedStripFrameId = _selectedStripFrameId;

        copy.CustomLogoPath = _customLogoPath;
        copy.EmbedLogoOnPhotos = _customLogoPath is not null && (ShowLogoCheckBox.IsChecked ?? false);
        if (LogoPositionComboBox.SelectedItem is LogoPositionOption selectedLogoPos)
        {
            copy.LogoPosition = selectedLogoPos.Id;
        }

        copy.EmbedEventTextOnPhotos = ShowEventTextCheckBox.IsChecked ?? true;
        if (EventTextFormatComboBox.SelectedItem is EventTextFormatOption selectedTextFmt)
        {
            copy.EventTextFormat = selectedTextFmt.Id;
        }

        if (CameraIsoComboBox.SelectedItem is DslrOption iso) copy.CameraControl.Iso = iso.Value;
        if (CameraShutterComboBox.SelectedItem is DslrOption shutter) copy.CameraControl.ShutterSpeed = shutter.Value;
        if (CameraApertureComboBox.SelectedItem is DslrOption aperture) copy.CameraControl.Aperture = aperture.Value;
        if (CameraWhiteBalanceComboBox.SelectedItem is DslrOption wb) copy.CameraControl.WhiteBalance = wb.Value;
        if (CameraExposureCompComboBox.SelectedItem is DslrOption ev) copy.CameraControl.ExposureCompensation = ev.Value;

        _settingsService.Update(copy);
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var folder = _storage.GetEventFolder();
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo
            {
                FileName = folder,
                UseShellExecute = true,
            });
        }
        catch { }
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
        UpdateAvailablePanel.IsVisible = release is not null;
        if (release is not null)
            UpdateAvailableText.Text = L.F("Admin.NewVersion", release.DisplayVersion);
    }

    private async void OnOpenReleaseClick(object? sender, RoutedEventArgs e)
    {
        var url = UpdateChecker.AvailableUpdate?.Url ?? UpdateChecker.ReleasesPage;
        try
        {
            if (TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
                await launcher.LaunchUriAsync(new Uri(url));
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
        LanguageComboBox.SelectionChanged -= OnLanguageSelectionChanged;
        LanguageComboBox.SelectionChanged += OnLanguageSelectionChanged;
        UpdateRemoveLanguageButton();
        LanguageFolderText.Text = L.F("Admin.LanguageFolderHint", Localizer.Instance.CustomFolder);
        // On iPad and Android the folder is not reachable by hand: import is the way there
        LanguageFolderText.IsVisible = !OperatingSystem.IsIOS() && !OperatingSystem.IsAndroid();
    }

    private void PopulateThemeOptions(string? selectedId)
    {
        _themeSelectionInitializing = true;
        var options = ThemeCatalog.All.Select(theme => new ThemeOptionItem(L.T(theme.NameKey), theme)).ToList();
        ThemeComboBox.ItemsSource = options;
        var normalized = ThemeCatalog.NormalizeId(selectedId);
        ThemeComboBox.SelectedItem = options.FirstOrDefault(o => o.Theme.Id == normalized) ?? options[0];
        UpdateThemePreview((ThemeComboBox.SelectedItem as ThemeOptionItem)?.Theme);
        _themeSelectionInitializing = false;
    }

    private void OnThemeSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var theme = (ThemeComboBox.SelectedItem as ThemeOptionItem)?.Theme;
        UpdateThemePreview(theme);
        if (!_themeSelectionInitializing && theme is not null)
            AvaloniaThemeApplier.Apply(theme);
    }

    private void UpdateThemePreview(BoothTheme? theme)
    {
        if (theme is null)
            return;
        ThemeDescriptionText.Text = L.T(theme.DescriptionKey);
        ThemeSwatchBackground.Background = new SolidColorBrush(Color.Parse(theme.Background));
        ThemeSwatchSurface.Background = new SolidColorBrush(Color.Parse(theme.SurfaceElevated));
        ThemeSwatchAccent.Background = new SolidColorBrush(Color.Parse(theme.Accent));
        ThemeSwatchHighlight.Background = new SolidColorBrush(Color.Parse(theme.AccentOrange));
        ThemeSwatchLight.Background = new SolidColorBrush(Color.Parse(theme.AccentLight));
    }

    private void OnLanguageSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateRemoveLanguageButton();

    private void UpdateRemoveLanguageButton() =>
        RemoveLanguageButton.IsEnabled = LanguageComboBox.SelectedItem is LanguageOptionItem { Language.IsBuiltIn: false };

    private void ShowLanguageStatus(string text)
    {
        LanguageStatusText.Text = text;
        LanguageStatusText.IsVisible = true;
    }

    private async void OnImportLanguageClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T("Admin.LanguageImportTitle"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(L.T("Admin.LanguageFileType")) { Patterns = ["*.json"], AppleUniformTypeIdentifiers = ["public.json"], MimeTypes = ["application/json"] }],
            });
            if (files.Count == 0)
                return;

            await using var stream = await files[0].OpenReadAsync();
            var language = Localizer.Instance.Import(stream);
            PopulateLanguageOptions(language.Code);
            ShowLanguageStatus(L.F("Admin.LanguageImported", language.Name));
        }
        catch (Exception ex)
        {
            ShowLanguageStatus(L.F("Admin.LanguageImportFailed", ex.Message));
        }
    }

    private async void OnExportLanguageClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        // A selected custom language is exported with its texts, so it can be completed later
        var baseCode = LanguageComboBox.SelectedItem is LanguageOptionItem { Language: { IsBuiltIn: false } custom } ? custom.Code : null;
        try
        {
            var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = L.T("Admin.LanguageExportTitle"),
                SuggestedFileName = baseCode is null ? "lumio-translation.json" : $"lumio-{baseCode}.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType(L.T("Admin.LanguageFileType")) { Patterns = ["*.json"], AppleUniformTypeIdentifiers = ["public.json"], MimeTypes = ["application/json"] }],
            });
            if (file is null)
                return;

            await using (var stream = await file.OpenWriteAsync())
            {
                stream.SetLength(0);
                Localizer.Instance.ExportTemplate(stream, baseCode);
            }
            ShowLanguageStatus(L.F("Admin.LanguageExported", file.Name));
        }
        catch (Exception ex)
        {
            ShowLanguageStatus(L.F("Admin.LanguageExportFailed", ex.Message));
        }
    }

    private void OnRemoveLanguageClick(object? sender, RoutedEventArgs e)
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

    private void OnStartNewEventClick(object? sender, RoutedEventArgs e)
    {
        _startNewEvent = true;
        EventFolderInfoText.Text = L.T("Admin.NewEventPending");
    }

    private void OnAboutClick(object? sender, RoutedEventArgs e)
    {
        AboutRequested?.Invoke();
    }

    private void OnExitAppClick(object? sender, RoutedEventArgs e)
    {
        ExitRequested = true;
        Closed?.Invoke(this, EventArgs.Empty);
    }

    private void PopulateUsbDrives()
    {
        var drives = UsbDriveDetector.DetectDrives();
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

    private void OnSelectUsbDriveClick(object? sender, RoutedEventArgs e)
    {
        if (UsbDrivesComboBox.SelectedItem is UsbDriveInfo drive)
        {
            OutputFolderTextBox.Text = drive.RootPath;
            UsbStatusText.Text = L.F("Admin.UsbSelected", drive.Name);
        }
    }

    private async void OnBrowseOutputFolderClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = L.T("Admin.PickFolderTitle"),
            AllowMultiple = false,
        });

        if (folders.Count > 0)
        {
            OutputFolderTextBox.Text = folders[0].Path.LocalPath;
        }
    }


    // ==================== PRINT QUOTA ====================

    private void OnPrintQuotaChanged(object? sender, EventArgs e) => global::Avalonia.Threading.Dispatcher.UIThread.Post(UpdateQuotaStatus);

    private void UpdateQuotaStatus()
    {
        if (QuotaStatusText is null)
            return;
        var enabled = QuotaEnabledCheckBox.IsChecked == true;
        var limit = QuotaLimitComboBox.SelectedItem is int selected ? selected : _settingsService.Current.PrintQuotaLimit;
        QuotaStatusText.Text = enabled
            ? L.F("Admin.QuotaStatus", _printQuota.Used, _printQuota.Remaining(limit), limit)
            : L.F("Admin.QuotaStatusOff", _printQuota.Used);
    }

    private void OnResetQuotaClick(object? sender, RoutedEventArgs e)
    {
        // Admin is already authenticated; ask again so the counter cannot be reset by accident.
        QuotaResetConfirmOverlay.IsVisible = true;
    }

    private void OnQuotaResetCancelClick(object? sender, RoutedEventArgs e)
    {
        QuotaResetConfirmOverlay.IsVisible = false;
    }

    private void OnQuotaResetConfirmClick(object? sender, RoutedEventArgs e)
    {
        QuotaResetConfirmOverlay.IsVisible = false;
        _printQuota.Reset();
        UpdateQuotaStatus();
        QuotaResetStatusText.Text = L.T("Admin.QuotaResetDone");
        QuotaResetStatusText.IsVisible = true;
    }

    // ==================== SIMULATED PRINTER ====================

    private void PopulateSimFaultOptions()
    {
        _simFaultOptions =
        [
            new(L.T("Admin.SimFaultNone"), SimulatedPrinterFault.None),
            new(L.T("Admin.SimFaultOffline"), SimulatedPrinterFault.Offline),
            new(L.T("Admin.SimFaultPaperJam"), SimulatedPrinterFault.PaperJam),
            new(L.T("Admin.SimFaultCoverOpen"), SimulatedPrinterFault.CoverOpen),
        ];
        _updatingSimFault = true;
        SimFaultComboBox.ItemsSource = _simFaultOptions;
        SimFaultComboBox.SelectedIndex = 0;
        _updatingSimFault = false;
    }

    private void OnSimulatedPrinterChanged(object? sender, EventArgs e) =>
        global::Avalonia.Threading.Dispatcher.UIThread.Post(UpdateSimulatedPrinterUi);

    private void OnPrinterSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateSimulatedPrinterUi();
        if (!_suppressSimWindowAutoOpen
            && PrinterComboBox.SelectedItem is PrinterOptionItem selected
            && SimulatedSelphyPrinter.IsSimulatedPrinter(selected.Name))
        {
            OpenSimulatedPrinterWindow();
        }
    }

    private void OpenSimulatedPrinterWindow()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime)
            return;
        SimulatedPrinterWindow.ShowSingleton(_simulatedPrinter, TopLevel.GetTopLevel(this) as Window);
    }

    private void OnSimOpenWindowClick(object? sender, RoutedEventArgs e) => OpenSimulatedPrinterWindow();

    private void UpdateSimulatedPrinterUi()
    {
        if (SimStatusText is null || SimPrinterPanel is null)
            return;

        var selected = PrinterComboBox.SelectedItem as PrinterOptionItem;
        SimPrinterPanel.IsVisible = SimulatedSelphyPrinter.IsSimulatedPrinter(selected?.Name);
        if (SimOpenWindowButton is not null)
        {
            SimOpenWindowButton.IsVisible =
                Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime;
        }

        var status = _simulatedPrinter.GetStatus();
        SimPaperBar.Maximum = SimulatedSelphyPrinter.PaperCapacity;
        SimPaperBar.Value = status.PaperRemaining;
        SimInkBar.Maximum = SimulatedSelphyPrinter.InkCapacity;
        SimInkBar.Value = status.InkRemaining;
        SimPaperText.Text = L.F("Admin.SimPaper", status.PaperRemaining, SimulatedSelphyPrinter.PaperCapacity);
        SimInkText.Text = L.F("Admin.SimInk", status.InkRemaining, SimulatedSelphyPrinter.InkCapacity);
        SimTotalText.Text = L.F("Admin.SimTotal", status.TotalPrinted);
        SimStatusText.Text = L.F("Admin.SimStatus", SimulatedPrinterStatusLabel(status));

        var expectedFault = _simFaultOptions.FirstOrDefault(option => option.Fault == status.Fault);
        if (expectedFault is not null && !Equals(SimFaultComboBox.SelectedItem, expectedFault))
        {
            _updatingSimFault = true;
            SimFaultComboBox.SelectedItem = expectedFault;
            _updatingSimFault = false;
        }
    }

    private string SimulatedPrinterStatusLabel(SimulatedPrinterStatus status)
    {
        if (status.IsPrinting)
            return L.T("Print.Printing");
        if (status.Fault == SimulatedPrinterFault.Offline)
            return L.T("Admin.SimStatusOffline");
        if (status.Fault == SimulatedPrinterFault.PaperJam)
            return L.T("Admin.SimStatusPaperJam");
        if (status.Fault == SimulatedPrinterFault.CoverOpen)
            return L.T("Admin.SimStatusCoverOpen");
        if (status.PaperRemaining <= 0)
            return L.T("Admin.SimStatusNoPaper");
        if (status.InkRemaining <= 0)
            return L.T("Admin.SimStatusNoInk");
        return L.T("Admin.SimStatusReady");
    }

    private void ShowSimMessage(string message)
    {
        if (SimMessageText is null)
            return;
        SimMessageText.Text = message;
        SimMessageText.IsVisible = !string.IsNullOrEmpty(message);
    }

    private void OnSimFaultSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingSimFault)
            return;
        if (SimFaultComboBox.SelectedItem is SimFaultOption option)
        {
            _simulatedPrinter.SetFault(option.Fault);
            ShowSimMessage(string.Empty);
        }
    }

    private void OnSimRefillPaperClick(object? sender, RoutedEventArgs e)
    {
        _simulatedPrinter.RefillPaper();
        ShowSimMessage(L.T("Admin.SimPaperRefilled"));
    }

    private void OnSimRefillInkClick(object? sender, RoutedEventArgs e)
    {
        _simulatedPrinter.RefillInk();
        ShowSimMessage(L.T("Admin.SimInkRefilled"));
    }

    private void OnSimResetClick(object? sender, RoutedEventArgs e)
    {
        _simulatedPrinter.Reset();
        ShowSimMessage(L.T("Admin.SimResetDone"));
    }

    private void OnSimOpenPrintsClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_simulatedPrinter.PrintsDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _simulatedPrinter.PrintsDirectory,
                UseShellExecute = true,
            });
        }
        catch { }
    }

    // ==================== PNG FRAMES ====================

    private void DisposeFrameBitmaps()
    {
        foreach (var thumbnail in _frameThumbnails)
        {
            try { thumbnail.Dispose(); } catch { }
        }
        _frameThumbnails.Clear();

        try { _framePreviewBitmap?.Dispose(); } catch { }
        _framePreviewBitmap = null;
    }

    private static IBrush ThemeBrush(string key)
    {
        if (Application.Current is { } app && app.TryGetResource(key, null, out var value) && value is IBrush brush)
            return brush;
        return Brushes.Transparent;
    }

    private static IBrush AccentWithAlpha(byte alpha)
    {
        var accent = (ThemeBrush("AccentBrush") as ISolidColorBrush)?.Color ?? Color.Parse("#C6A66A");
        return new SolidColorBrush(Color.FromArgb(alpha, accent.R, accent.G, accent.B));
    }

    private void PopulateFramesList()
    {
        foreach (var thumbnail in _frameThumbnails)
        {
            try { thumbnail.Dispose(); } catch { }
        }
        _frameThumbnails.Clear();

        FramesListPanel.Children.Clear();
        var frames = _frameStore.GetAllFrames()
            .OrderBy(frame => frame.Category)
            .ThenBy(frame => frame.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        FramesEmptyText.IsVisible = frames.Count == 0;
        FrameCategory? lastCategory = null;

        foreach (var frame in frames)
        {
            if (lastCategory != frame.Category)
            {
                lastCategory = frame.Category;
                FramesListPanel.Children.Add(new TextBlock
                {
                    Text = L.T(frame.IsStrip ? "Admin.FrameCategoryStrip" : "Admin.FrameCategoryClassic").ToUpperInvariant(),
                    FontSize = 12,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeBrush("TextSecondaryBrush"),
                    Margin = new Thickness(0, 8, 0, 0),
                });
            }

            var activeFrameId = frame.IsStrip ? _selectedStripFrameId : _selectedFrameId;
            var isActive = string.Equals(frame.Id, activeFrameId, StringComparison.OrdinalIgnoreCase);
            var row = new Border
            {
                Background = isActive ? ThemeBrush("GoldTintBrush") : ThemeBrush("SurfaceElevatedBrush"),
                BorderBrush = isActive ? ThemeBrush("AccentBrush") : ThemeBrush("BorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10),
            };

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("124,*,Auto"),
                ColumnSpacing = 12,
            };

            Control thumbnailControl;
            if (!string.IsNullOrWhiteSpace(frame.ImagePath) && File.Exists(frame.ImagePath))
            {
                try
                {
                    var bitmap = new Bitmap(frame.ImagePath);
                    _frameThumbnails.Add(bitmap);
                    thumbnailControl = new Image
                    {
                        Source = bitmap,
                        Stretch = Stretch.Uniform,
                        Width = 120,
                        Height = 78,
                    };
                }
                catch
                {
                    thumbnailControl = new TextBlock { Text = "PNG", Foreground = Brushes.Gray, VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center, HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center };
                }
            }
            else
            {
                thumbnailControl = new TextBlock { Text = "PNG", Foreground = Brushes.Gray, VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center, HorizontalAlignment = global::Avalonia.Layout.HorizontalAlignment.Center };
            }

            var thumbBorder = new Border
            {
                Width = 120,
                Height = 80,
                CornerRadius = new CornerRadius(2),
                ClipToBounds = true,
                Background = ThemeBrush("BackgroundBrush"),
                Child = thumbnailControl,
            };
            Grid.SetColumn(thumbBorder, 0);
            grid.Children.Add(thumbBorder);

            var info = new StackPanel { Spacing = 4, VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = frame.Name,
                Foreground = ThemeBrush("TextPrimaryBrush"),
                FontWeight = FontWeight.SemiBold,
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
            });
            var categoryText = L.T(frame.IsStrip ? "Admin.FrameCategoryStrip" : "Admin.FrameCategoryClassic");
            info.Children.Add(new TextBlock
            {
                Text = isActive
                    ? $"● {L.T("Admin.FrameActive")} · {categoryText} · {L.F("Admin.FrameZonesCount", frame.Slots.Count)}"
                    : $"{categoryText} · {L.F("Admin.FrameZonesCount", frame.Slots.Count)}",
                Foreground = isActive ? ThemeBrush("AccentBrush") : ThemeBrush("TextSecondaryBrush"),
                FontSize = 11,
            });
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            var buttons = new StackPanel
            {
                Orientation = global::Avalonia.Layout.Orientation.Horizontal,
                VerticalAlignment = global::Avalonia.Layout.VerticalAlignment.Center,
                Spacing = 6,
            };

            Button MakeButton(string content, Action handler)
            {
                var button = new Button
                {
                    Content = content,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(14, 8),
                    MinHeight = 40,
                    FontSize = 13,
                    Tag = frame.Id,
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

    private void OnLoadOverlayPngClick(object? sender, RoutedEventArgs e) => _ = ImportFrameAsync(FrameCategory.Classic);

    private void OnLoadStripFramePngClick(object? sender, RoutedEventArgs e) => _ = ImportFrameAsync(FrameCategory.Strip);

    private async Task ImportFrameAsync(FrameCategory category)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return;
        try
        {
            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = L.T("Admin.PngDialogTitle"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("PNG") { Patterns = ["*.png"], AppleUniformTypeIdentifiers = ["public.png"], MimeTypes = ["image/png"] }],
            });
            if (files.Count == 0)
                return;

            await using var stream = await files[0].OpenReadAsync();
            var frame = _frameStore.ImportPng(stream, files[0].Name, category: category);
            SelectFrame(frame.Id);
            ShowPngStatus(L.T(frame.IsStrip ? "Admin.FrameStripLoaded" : "Admin.FrameLoaded"));
        }
        catch (Exception ex)
        {
            ShowPngStatus(L.F("Admin.FrameFailed", ex.Message));
        }
    }

    private void OnClearOverlayPngClick(object? sender, RoutedEventArgs e)
    {
        SelectFrame(null);
        ShowPngStatus(L.T("Admin.FrameRemoved"));
    }

    private void ShowPngStatus(string text)
    {
        PngStatusText.Text = text;
        PngStatusText.IsVisible = true;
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

        try { _framePreviewBitmap?.Dispose(); } catch { }
        _framePreviewBitmap = null;
        if (!string.IsNullOrWhiteSpace(frame.ImagePath) && File.Exists(frame.ImagePath))
        {
            try { _framePreviewBitmap = new Bitmap(frame.ImagePath); } catch { }
        }

        FrameEditorNameText.Text = frame.IsStrip
            ? $"{frame.Name} · {L.T("Admin.FrameCategoryStrip")}"
            : frame.Name;
        FramePreviewHintText.Text = L.T(frame.IsStrip ? "Admin.FramePreviewHintStrip" : "Admin.FramePreviewHint");
        FrameSlotSelectorPanel.IsVisible = !frame.IsStrip;
        FrameEditorStatusText.Text = string.Empty;
        RebuildFrameEditorPreview(0);
        FrameEditorOverlay.IsVisible = true;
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

        if (_framePreviewBitmap is not null)
        {
            var image = new Image
            {
                Source = _framePreviewBitmap,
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

    private void OnAddFrameSlotClick(object? sender, RoutedEventArgs e)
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

    private void OnDeleteFrameSlotClick(object? sender, RoutedEventArgs e)
    {
        if (_editingFrame is null || _editingFrame.IsStrip || _editingFrame.Slots.Count <= 1)
            return;

        var index = Math.Clamp(_editingSlotIndex, 0, _editingFrame.Slots.Count - 1);
        _editingFrame.Slots.RemoveAt(index);
        for (var i = 0; i < _editingFrame.Slots.Count; i++)
            _editingFrame.Slots[i].Index = i;
        RebuildFrameEditorPreview(Math.Min(index, _editingFrame.Slots.Count - 1));
    }

    private void OnRedetectFrameSlotsClick(object? sender, RoutedEventArgs e)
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

    private void OnResetFrameEditorClick(object? sender, RoutedEventArgs e)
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
            border.Background = selected ? AccentWithAlpha(0x99) : AccentWithAlpha(0x55);
            border.BorderBrush = selected ? ThemeBrush("TextPrimaryBrush") : null;
            border.BorderThickness = selected ? new Thickness(2) : new Thickness(0);
            Canvas.SetLeft(border, slot.X * _framePreviewScale);
            Canvas.SetTop(border, slot.Y * _framePreviewScale);
            border.Width = Math.Max(1, slot.Width * _framePreviewScale);
            border.Height = Math.Max(1, slot.Height * _framePreviewScale);
        }
    }

    private void OnFrameSlotSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_editingFrame is null || FrameSlotComboBox.SelectedIndex < 0 || FrameSlotComboBox.SelectedIndex >= _editingFrame.Slots.Count)
            return;
        if (_editingSlotIndex == FrameSlotComboBox.SelectedIndex && _updatingFrameEditor)
            return;
        _editingSlotIndex = FrameSlotComboBox.SelectedIndex;
        if (_updatingFrameEditor)
            return;
        LoadSlidersFromSelectedSlot();
        UpdateFramePreview();
    }

    private void OnFrameSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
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

    private void OnSaveFrameEditorClick(object? sender, RoutedEventArgs e)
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

    private void OnCloseFrameEditorClick(object? sender, RoutedEventArgs e) => CloseFrameEditor();

    private void CloseFrameEditor()
    {
        FrameEditorOverlay.IsVisible = false;
        FramePreviewCanvas.Children.Clear();
        _frameSlotBorders.Clear();
        try { _framePreviewBitmap?.Dispose(); } catch { }
        _framePreviewBitmap = null;
        _editingFrame = null;
        _updatingFrameEditor = false;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Closed?.Invoke(this, EventArgs.Empty);
    }
}
