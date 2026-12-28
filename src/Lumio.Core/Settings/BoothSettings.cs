using System.Text.Json.Serialization;
using Lumio.Core.Camera;

namespace Lumio.Core.Settings;

/// <summary>Which camera implementation the booth uses.</summary>
public enum CameraBackend
{
    /// <summary>Any USB/built-in webcam via Windows Media Foundation.</summary>
    Webcam,

    /// <summary>
    /// Legacy value (Lumio ≤ 1.1.8). Is migrated to <see cref="Dslr"/> when settings are loaded.
    /// </summary>
    Nikon,

    /// <summary>Generated test image – useful without any hardware.</summary>
    Simulated,

    /// <summary>
    /// DSLR / mirrorless camera of any vendor (Nikon, Canon, Sony, Fujifilm, Panasonic, Olympus, ...).
    /// Windows: via digiCamControl. Linux / Raspberry Pi: via gphoto2.
    /// </summary>
    Dslr,
}

/// <summary>All user-configurable booth settings. Persisted as JSON.</summary>
public sealed class BoothSettings
{
    public const int MinCountdown = 1;
    public const int MaxCountdown = 10;
    public const int MinReview = 3;
    public const int MaxReview = 60;
    public const int MinMultiShotPause = 1;
    public const int MaxMultiShotPause = 10;
    public const int MinVideoDuration = 5;
    public const int MaxVideoDuration = 120;
    public const int MinPrintCopies = 1;
    public const int MaxPrintCopies = 10;
    public const int DefaultPrintQuota = 100;
    public static readonly IReadOnlyList<int> PrintQuotaOptions = [100, 200, 300, 400];

    public string EventName { get; set; } = Lumio.Core.Localization.L.T("Settings.DefaultEventName");

    /// <summary>
    /// Day the current event began (yyyy-MM-dd), fixed with its first saved file. All files of the event go into
    /// one folder with this date, even when the party goes on past midnight or over several days.
    /// Cleared when a new event is started in the admin menu or the event name changes.
    /// </summary>
    public string? EventStartDate { get; set; }

    public string OutputRoot { get; set; } = DefaultOutputRoot;

    /// <summary>
    /// Shared pictures folder of the platform, set by apps whose <see cref="Environment.SpecialFolder.MyPictures"/>
    /// is private (Android: the app's own storage, invisible to the gallery and file manager).
    /// </summary>
    public static string? PlatformPicturesFolder { get; set; }

    /// <summary>Where photos go unless the admin picks another folder.</summary>
    public static string DefaultOutputRoot => Path.Combine(
        PlatformPicturesFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Lumio");

    /// <summary>The private default of older Android versions of Lumio (moved to <see cref="DefaultOutputRoot"/>).</summary>
    public static string PrivateOutputRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Lumio");

    /// <summary>UI language code ("de", "en", a custom translation) or "auto" for the system language.</summary>
    public string Language { get; set; } = Lumio.Core.Localization.Localizer.Auto;

    public int CountdownSeconds { get; set; } = 3;

    /// <summary>Pause between series shots in seconds.</summary>
    public int MultiShotPauseSeconds { get; set; } = 3;

    /// <summary>How long the result stays on screen before returning to the start screen.</summary>
    public int ReviewSeconds { get; set; } = 12;

    public CameraBackend CameraBackend { get; set; } = CameraBackend.Webcam;

    /// <summary>Windows device id of the selected webcam; <c>null</c> = first available.</summary>
    public string? WebcamDeviceId { get; set; }

    /// <summary>Mirror the live view like a mirror (the saved photo is never mirrored).</summary>
    public bool MirrorLiveView { get; set; } = false;

    /// <summary>
    /// Battery saver: the live view only runs from the countdown until the result has been shown.
    /// Saves a lot of camera battery (DSLR mirror stays down, sensor off while the booth is idle).
    /// </summary>
    public bool LiveViewOnlyDuringCapture { get; set; } = true;

    /// <summary>Base URL of the digiCamControl web server (Windows DSLR bridge).</summary>
    public string DigiCamControlUrl { get; set; } = DefaultDigiCamControlUrl;

    public const string DefaultDigiCamControlUrl = "http://localhost:5513";

    /// <summary>Shows Lumio's own touch keyboard for text fields in the admin menu.</summary>
    public bool OnScreenKeyboardEnabled { get; set; } = false;

    public string AdminPin { get; set; } = "1234";

    /// <summary>
    /// Optional own PIN for deleting photos in the gallery, e.g. to hand on to the hosts without giving away the
    /// admin menu. Empty = the admin PIN.
    /// </summary>
    public string? DeletePin { get; set; }

    public string EffectiveDeletePin => string.IsNullOrEmpty(DeletePin) ? AdminPin : DeletePin;

    /// <summary>Id of the classic transparent PNG frame to place on classic photos; null = no frame.</summary>
    public string? SelectedFrameId { get; set; }

    /// <summary>Id of the strip ("bandelette") transparent PNG frame; null = no frame.</summary>
    public string? SelectedStripFrameId { get; set; }

    /// <summary>Returns the selected frame id for the mode's category (classic vs. strip).</summary>
    public string? GetSelectedFrameId(bool strip) => strip ? SelectedStripFrameId : SelectedFrameId;

    public void SetSelectedFrameId(bool strip, string? frameId)
    {
        if (strip)
            SelectedStripFrameId = frameId;
        else
            SelectedFrameId = frameId;
    }

    /// <summary>Pick a random saved PNG frame for every photo instead of always using <see cref="SelectedFrameId"/>.</summary>
    public bool RandomFrameEnabled { get; set; } = true;

    public bool AutoPrint { get; set; } = false;

    /// <summary>Guests can pick a color look (Sonnig, Glam S/W, ...) for their photo in the review screen.</summary>
    public bool GuestLooksEnabled { get; set; } = true;

    /// <summary>Skin smoothing for photos and collages: 0 = off, 1 = light, 2 = medium, 3 = strong.</summary>
    public int BeautyFilterStrength { get; set; } = 0;

    /// <summary>Print edge to edge on the 100x148 mm card (minimal crop) instead of fitting the picture with a white border.</summary>
    public bool BorderlessPrint { get; set; } = true;
    public string? SelectedPrinter { get; set; }
    /// <summary>Maximum number of copies a guest may order after one capture.</summary>
    public int MaxPrintCopiesPerSession { get; set; } = 2;

    /// <summary>Maximum recording time for a video message in seconds.</summary>
    public int VideoMessageDurationSeconds { get; set; } = 20;

    /// <summary>Whether guests can choose the Video Message mode on the start screen.</summary>
    public bool EnableVideoMessages { get; set; } = false;

    /// <summary>Guest modes shown on the start screen; all can be toggled in the admin menu.</summary>
    public bool EnableSinglePhoto { get; set; } = true;
    public bool EnableDoubleStrip { get; set; } = true;

    /// <summary>Legacy "4 photos" mode, no longer offered or persisted.</summary>
    [JsonIgnore]
    public bool EnableQuad { get; set; } = false;
    public bool EnableGif { get; set; } = false;
    public bool EnableBoomerang { get; set; } = false;

    /// <summary>Whether guests can open the event gallery (photos are always saved locally).</summary>
    public bool EnableGallery { get; set; } = false;

    /// <summary>Global print quota; the counter itself lives in <see cref="Lumio.Core.Storage.PrintQuotaService"/>.</summary>
    public bool PrintQuotaEnabled { get; set; } = false;

    /// <summary>Total sheets allowed when the quota is enabled: one of 100, 200, 300 or 400.</summary>
    public int PrintQuotaLimit { get; set; } = DefaultPrintQuota;

    /// <summary>Whether to embed the admin's own logo in a corner of captured photos.</summary>
    public bool EmbedLogoOnPhotos { get; set; } = false;

    /// <summary>Path of the logo imported by the admin; null = no logo is added to the photos.</summary>
    public string? CustomLogoPath { get; set; }

    /// <summary>Position of the embedded logo: "BottomRight", "BottomLeft", "TopRight", "TopLeft", "None".</summary>
    public string LogoPosition { get; set; } = "BottomRight";

    /// <summary>Whether to print/embed the event text on photos.</summary>
    public bool EmbedEventTextOnPhotos { get; set; } = true;

    /// <summary>Style format for the event text: "EventAndYear" (z.B. Event – 2026), "EventAndDate" (z.B. Event • 17.10.2026), "EventOnly", "None".</summary>
    public string EventTextFormat { get; set; } = "EventAndYear";

    public DslrCameraSettings CameraControl { get; set; } = new();

    public BoothSettings Clone()
    {
        var clone = (BoothSettings)MemberwiseClone();
        clone.CameraControl = CameraControl.Clone();
        return clone;
    }

    /// <summary>Clamps values into valid ranges and repairs empty fields.</summary>
    public void Normalize()
    {
        CameraControl ??= new();
        CountdownSeconds = Math.Clamp(CountdownSeconds, MinCountdown, MaxCountdown);
        MultiShotPauseSeconds = Math.Clamp(MultiShotPauseSeconds, MinMultiShotPause, MaxMultiShotPause);
        ReviewSeconds = Math.Clamp(ReviewSeconds, MinReview, MaxReview);
        VideoMessageDurationSeconds = Math.Clamp(VideoMessageDurationSeconds, MinVideoDuration, MaxVideoDuration);

        BeautyFilterStrength = Math.Clamp(BeautyFilterStrength, 0, 3);
        CustomLogoPath = string.IsNullOrWhiteSpace(CustomLogoPath) ? null : CustomLogoPath.Trim();
        if (CustomLogoPath is null)
            EmbedLogoOnPhotos = false;
        EnableQuad = false;
        if (string.IsNullOrWhiteSpace(EventName))
            EventName = Lumio.Core.Localization.L.T("Settings.DefaultEventName");

        if (string.IsNullOrWhiteSpace(OutputRoot))
            OutputRoot = DefaultOutputRoot;
        // Older Android versions saved into the app's private storage, where nobody could see or delete the photos
        if (PlatformPicturesFolder is not null && string.Equals(OutputRoot, PrivateOutputRoot, StringComparison.Ordinal))
            OutputRoot = DefaultOutputRoot;

        AdminPin = new string((AdminPin ?? string.Empty).Where(char.IsAsciiDigit).Take(8).ToArray());
        if (AdminPin.Length < 4)
            AdminPin = "1234";
        DeletePin = new string((DeletePin ?? string.Empty).Where(char.IsAsciiDigit).Take(8).ToArray());
        if (DeletePin.Length < 4)
            DeletePin = null;

        if (!Enum.IsDefined(CameraBackend))
            CameraBackend = CameraBackend.Webcam;

        // Lumio <= 1.1.8 only knew "Nikon" – it is now the generic DSLR backend.
        if (CameraBackend == CameraBackend.Nikon)
            CameraBackend = CameraBackend.Dslr;

        if (string.IsNullOrWhiteSpace(DigiCamControlUrl)
            || !Uri.TryCreate(DigiCamControlUrl.Trim(), UriKind.Absolute, out _))
            DigiCamControlUrl = DefaultDigiCamControlUrl;
        else
            DigiCamControlUrl = DigiCamControlUrl.Trim().TrimEnd('/');

        MaxPrintCopiesPerSession = Math.Clamp(MaxPrintCopiesPerSession, MinPrintCopies, MaxPrintCopies);
        if (!PrintQuotaOptions.Contains(PrintQuotaLimit))
            PrintQuotaLimit = PrintQuotaOptions.OrderBy(option => Math.Abs(option - PrintQuotaLimit)).First();
        CameraControl.Normalize();
    }

    /// <summary>Whether the guest mode is switched on in the admin settings.</summary>
    public bool IsModeEnabled(Lumio.Core.Session.BoothMode mode) => mode switch
    {
        Lumio.Core.Session.BoothMode.SinglePhoto => EnableSinglePhoto,
        Lumio.Core.Session.BoothMode.CollageStrip => EnableDoubleStrip,
        Lumio.Core.Session.BoothMode.CollageQuad => EnableQuad,
        Lumio.Core.Session.BoothMode.Gif => EnableGif,
        Lumio.Core.Session.BoothMode.Boomerang => EnableBoomerang,
        Lumio.Core.Session.BoothMode.VideoMessage => EnableVideoMessages,
        _ => false,
    };

    public void SetModeEnabled(Lumio.Core.Session.BoothMode mode, bool enabled)
    {
        switch (mode)
        {
            case Lumio.Core.Session.BoothMode.SinglePhoto: EnableSinglePhoto = enabled; break;
            case Lumio.Core.Session.BoothMode.CollageStrip: EnableDoubleStrip = enabled; break;
            case Lumio.Core.Session.BoothMode.CollageQuad: EnableQuad = enabled; break;
            case Lumio.Core.Session.BoothMode.Gif: EnableGif = enabled; break;
            case Lumio.Core.Session.BoothMode.Boomerang: EnableBoomerang = enabled; break;
            case Lumio.Core.Session.BoothMode.VideoMessage: EnableVideoMessages = enabled; break;
        }
    }

    /// <summary>True when the global print quota is active and no sheet is left.</summary>
    public bool IsPrintQuotaReached(int printedSheets) =>
        PrintQuotaEnabled && printedSheets >= PrintQuotaLimit;
}

/// <summary>
/// Exposure settings for DSLR / mirrorless cameras. Values are stored vendor-neutral
/// (e.g. ISO "200", shutter "1/125", aperture "5.6", white balance "Daylight", EV "+1");
/// the camera drivers translate them into the vocabulary of the respective camera.
/// </summary>
public sealed class DslrCameraSettings
{
    public string Iso { get; set; } = "Auto";
    public string ShutterSpeed { get; set; } = "1/125";
    public string Aperture { get; set; } = "5.6";
    public string WhiteBalance { get; set; } = "Auto";
    public string ExposureCompensation { get; set; } = "0";

    public DslrCameraSettings Clone() => (DslrCameraSettings)MemberwiseClone();

    /// <summary>Strips UI labels from older settings files (e.g. "f/5.6 (Empfohlen)" → "5.6").</summary>
    public void Normalize()
    {
        Iso = DslrOptions.NormalizeIso(Iso);
        ShutterSpeed = DslrOptions.NormalizeShutterSpeed(ShutterSpeed);
        Aperture = DslrOptions.NormalizeAperture(Aperture);
        WhiteBalance = DslrOptions.NormalizeWhiteBalance(WhiteBalance);
        ExposureCompensation = DslrOptions.NormalizeExposureCompensation(ExposureCompensation);
    }
}
