using Lumio.Core.Session;
using Lumio.Core.Settings;
using Lumio.Core.Storage;
using Lumio.Imaging;
using SkiaSharp;
using Xunit;

namespace Lumio.Tests;

public class ModeAndGalleryDefaultsTests
{
    [Fact]
    public void DefaultSettings_MatchRequestedModeAndGalleryDefaults()
    {
        var settings = new BoothSettings();

        Assert.True(settings.EnableSinglePhoto);
        Assert.True(settings.EnableDoubleStrip);
        Assert.False(settings.EnableGif);
        Assert.False(settings.EnableBoomerang);
        Assert.False(settings.EnableVideoMessages);

        Assert.True(settings.IsModeEnabled(BoothMode.SinglePhoto));
        Assert.True(settings.IsModeEnabled(BoothMode.CollageStrip));
        Assert.False(settings.IsModeEnabled(BoothMode.Gif));
        Assert.False(settings.IsModeEnabled(BoothMode.Boomerang));
        Assert.False(settings.IsModeEnabled(BoothMode.VideoMessage));

        Assert.False(settings.EnableGallery);
        Assert.Equal(2, settings.MaxPrintCopiesPerSession);
        Assert.False(settings.AutoPrint);
    }

    [Fact]
    public void Modes_CanBeToggledIndependently()
    {
        var settings = new BoothSettings();
        settings.SetModeEnabled(BoothMode.Gif, true);
        settings.SetModeEnabled(BoothMode.Boomerang, true);

        Assert.True(settings.IsModeEnabled(BoothMode.Gif));
        Assert.True(settings.IsModeEnabled(BoothMode.Boomerang));
        Assert.False(settings.IsModeEnabled(BoothMode.VideoMessage));
        Assert.True(settings.EnableSinglePhoto);
        Assert.True(settings.EnableDoubleStrip);
    }

    [Fact]
    public void BuiltInLayouts_FollowTheCaptureMode_NotLegacyTemplateSelection()
    {
        var classic = BuiltInTemplates.CreateForMode(BoothMode.SinglePhoto);
        Assert.Equal("single-10x15", classic.Id);
        Assert.Equal(1, classic.RequiredPhotosCount);

        var strip = BuiltInTemplates.CreateForMode(BoothMode.CollageStrip);
        Assert.Equal("double-strip-10x15", strip.Id);
        Assert.Equal(4, strip.RequiredPhotosCount);
        Assert.Equal(600, strip.CutLineX);
    }

    [Fact]
    public void LegacyTemplateAndQuadSettings_AreIgnoredAndNotPersisted()
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<BoothSettings>(
            """{"SelectedTemplateId":"double-strip-10x15","EnableQuad":true}""")!;
        settings.Normalize();

        var json = System.Text.Json.JsonSerializer.Serialize(settings);
        Assert.DoesNotContain("SelectedTemplateId", json);
        Assert.DoesNotContain("EnableQuad", json);
    }

    [Fact]
    public void Normalize_SnapsQuotaLimitToAllowedValues()
    {
        var settings = new BoothSettings { PrintQuotaLimit = 250, MaxPrintCopiesPerSession = 99 };
        settings.Normalize();

        Assert.Contains(settings.PrintQuotaLimit, BoothSettings.PrintQuotaOptions);
        Assert.Equal(BoothSettings.MaxPrintCopies, settings.MaxPrintCopiesPerSession);
    }

    [Fact]
    public void Normalize_AlwaysKeepsTheConfiguredPrintLimitActive()
    {
        var settings = System.Text.Json.JsonSerializer.Deserialize<BoothSettings>(
            """{"PrintQuotaEnabled":false,"PrintQuotaLimit":100}""")!;
        settings.Normalize();

        Assert.True(settings.PrintQuotaEnabled);
        Assert.Equal(100, settings.PrintQuotaLimit);
        Assert.False(settings.IsPrintQuotaReached(99));
        Assert.True(settings.IsPrintQuotaReached(100));
    }
}

public class PrintQuotaServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"lumio_quota_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void RecordedSheets_PersistAcrossRestarts()
    {
        var path = Path.Combine(_dir, "print-quota.json");
        var quota = new PrintQuotaService(path);
        Assert.Equal(0, quota.Used);

        quota.RecordPrintedSheets();
        quota.RecordPrintedSheets(2);
        Assert.Equal(3, quota.Used);
        Assert.Equal(97, quota.Remaining(100));

        var reloaded = new PrintQuotaService(path);
        Assert.Equal(3, reloaded.Used);
    }

    [Fact]
    public void CorruptedPrimaryFile_FallsBackToBackupAndNeverResets()
    {
        var path = Path.Combine(_dir, "print-quota.json");
        var quota = new PrintQuotaService(path);
        quota.RecordPrintedSheets(7);

        File.WriteAllText(path, "{ broken");
        var reloaded = new PrintQuotaService(path);

        Assert.Equal(7, reloaded.Used);
    }

    [Fact]
    public void ClampToQuota_RespectsRemainingSheets()
    {
        var quota = new PrintQuotaService(Path.Combine(_dir, "print-quota.json"));
        quota.RecordPrintedSheets(98);

        Assert.Equal(2, quota.ClampToQuota(5, 100, quotaEnabled: true));
        Assert.Equal(5, quota.ClampToQuota(5, 100, quotaEnabled: false));
        Assert.False(quota.CanPrint(3, 100, quotaEnabled: true));
        Assert.True(quota.CanPrint(2, 100, quotaEnabled: true));

        quota.RecordPrintedSheets(2);
        Assert.Equal(0, quota.Remaining(100));
        Assert.False(quota.CanPrint(1, 100, quotaEnabled: true));
    }

    [Fact]
    public void Reset_ClearsBothCopiesOnlyWhenCalled()
    {
        var path = Path.Combine(_dir, "print-quota.json");
        var quota = new PrintQuotaService(path);
        quota.RecordPrintedSheets(4);
        quota.Reset();

        Assert.Equal(0, quota.Used);
        Assert.Equal(0, new PrintQuotaService(path).Used);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(200)]
    [InlineData(400)]
    public void ConfiguredLimit_BlocksAtExactLimit_AndSurvivesRestart_UntilReset(int limit)
    {
        var path = Path.Combine(_dir, $"print-quota-{limit}.json");
        var quota = new PrintQuotaService(path);

        quota.RecordPrintedSheets(limit - 1);
        Assert.True(quota.CanPrint(1, limit, quotaEnabled: true));
        Assert.Equal(1, quota.ClampToQuota(5, limit, quotaEnabled: true));

        quota.RecordPrintedSheets(1);
        Assert.Equal(limit, quota.Used);
        Assert.Equal(0, quota.Remaining(limit));
        Assert.False(quota.CanPrint(1, limit, quotaEnabled: true));
        Assert.Equal(0, quota.ClampToQuota(5, limit, quotaEnabled: true));

        var reloaded = new PrintQuotaService(path);
        Assert.Equal(limit, reloaded.Used);
        Assert.False(reloaded.CanPrint(1, limit, quotaEnabled: true));

        reloaded.Reset();
        Assert.True(reloaded.CanPrint(1, limit, quotaEnabled: true));
        Assert.True(new PrintQuotaService(path).CanPrint(1, limit, quotaEnabled: true));
    }
}

public class ScreensaverAndAdminAccessTests
{
    [Fact]
    public void Screensaver_AppearsAfter90SecondsAndNeverDuringOperations()
    {
        Assert.Equal(90, ScreensaverPolicy.IdleTimeoutSeconds);
        Assert.False(ScreensaverPolicy.ShouldShow(TimeSpan.FromSeconds(89), operationInProgress: false));
        Assert.True(ScreensaverPolicy.ShouldShow(TimeSpan.FromSeconds(90), operationInProgress: false));
        Assert.False(ScreensaverPolicy.ShouldShow(TimeSpan.FromMinutes(10), operationInProgress: true));
    }

    [Fact]
    public void AdminTapPolicy_RequiresFourQuickTaps()
    {
        var start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        var policy = new AdminTapPolicy(start);

        Assert.False(policy.RegisterTap(start));
        Assert.False(policy.RegisterTap(start.AddMilliseconds(200)));
        Assert.False(policy.RegisterTap(start.AddMilliseconds(400)));
        Assert.True(policy.RegisterTap(start.AddMilliseconds(600)));
        Assert.False(policy.RegisterTap(start.AddMilliseconds(800)));

        // Too slow: the sequence starts again
        Assert.False(policy.RegisterTap(start.AddSeconds(10)));
        Assert.False(policy.RegisterTap(start.AddSeconds(11)));
        Assert.False(policy.RegisterTap(start.AddSeconds(12)));
        Assert.False(policy.RegisterTap(start.AddSeconds(13.6)));
    }
}

public class PngTemplateImportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"lumio_png_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private string CreateValidPng(string name, int width = 64, int height = 48)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, name);
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.DodgerBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    [Fact]
    public void ImportPng_CopiesIntoAssetsAndSavesFrameWithSettings()
    {
        var source = CreateValidPng("my frame.png");
        var store = new FrameStore(Path.Combine(_dir, "frames"));

        var frame = store.ImportPng(source);

        Assert.True(File.Exists(frame.ImagePath));
        Assert.StartsWith(store.AssetsDirectory, frame.ImagePath);
        Assert.Equal(".png", Path.GetExtension(frame.ImagePath), ignoreCase: true);
        Assert.Equal(64, frame.Width);
        Assert.Equal(48, frame.Height);

        var reloaded = store.GetById(frame.Id);
        Assert.NotNull(reloaded);
        Assert.Equal(frame.ImagePath, reloaded.ImagePath);
        Assert.NotEmpty(reloaded.Slots);
    }

    [Fact]
    public void ImportPng_RejectsNonPngFiles()
    {
        Directory.CreateDirectory(_dir);
        var source = Path.Combine(_dir, "frame.jpg");
        File.WriteAllBytes(source, [1, 2, 3]);
        var store = new FrameStore(Path.Combine(_dir, "frames"));

        Assert.Throws<InvalidDataException>(() => store.ImportPng(source));
    }
}
