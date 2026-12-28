using Lumio.Imaging;
using SkiaSharp;
using Xunit;

namespace Lumio.Tests;

public sealed class FrameStoreTests : IDisposable
{
    private readonly string _tempDir;

    public FrameStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lumio_frames_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static string CreateFramePng(string folder, int width, int height, SKRect? transparentWindow)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"frame-{Guid.NewGuid():N}.png");
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.DodgerBlue);
        if (transparentWindow is { } window)
        {
            using var clearPaint = new SKPaint
            {
                Color = SKColors.Transparent,
                BlendMode = SKBlendMode.Src,
            };
            canvas.DrawRect(window, clearPaint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    [Fact]
    public void ImportPng_DetectsTransparentPhotoWindow_AndPersistsSettings()
    {
        var source = CreateFramePng(_tempDir, 200, 100, new SKRect(40, 20, 160, 80));
        var store = new FrameStore(Path.Combine(_tempDir, "frames"));

        var frame = store.ImportPng(source);

        Assert.Equal(200, frame.Width);
        Assert.Equal(100, frame.Height);
        Assert.True(File.Exists(frame.ImagePath));
        var slot = Assert.Single(frame.Slots);
        Assert.Equal(40, slot.X, 1);
        Assert.Equal(20, slot.Y, 1);
        Assert.Equal(120, slot.Width, 1);
        Assert.Equal(60, slot.Height, 1);

        slot.X = 12;
        slot.Y = 14;
        slot.Width = 150;
        slot.Height = 70;
        store.Save(frame);

        var reloaded = new FrameStore(Path.Combine(_tempDir, "frames")).GetById(frame.Id);
        Assert.NotNull(reloaded);
        var persistedSlot = Assert.Single(reloaded.Slots);
        Assert.Equal(12, persistedSlot.X);
        Assert.Equal(14, persistedSlot.Y);
        Assert.Equal(150, persistedSlot.Width);
        Assert.Equal(70, persistedSlot.Height);
        Assert.Equal(frame.ImagePath, reloaded.ImagePath);
    }

    [Fact]
    public void ImportPng_FromStream_DetectsWindowAndKeepsFileName()
    {
        var source = CreateFramePng(_tempDir, 200, 100, new SKRect(40, 20, 160, 80));
        var store = new FrameStore(Path.Combine(_tempDir, "frames"));

        using var stream = File.OpenRead(source);
        var frame = store.ImportPng(stream, "my-frame.png");

        Assert.Equal("my-frame", frame.Name);
        Assert.True(File.Exists(frame.ImagePath));
        var slot = Assert.Single(frame.Slots);
        Assert.Equal(40, slot.X, 1);
        Assert.Equal(20, slot.Y, 1);
        Assert.Equal(120, slot.Width, 1);
        Assert.Equal(60, slot.Height, 1);
    }

    [Fact]
    public void ImportPng_WithoutTransparentWindow_FallsBackToWholeCanvas()
    {
        var source = CreateFramePng(_tempDir, 100, 80, null);
        var store = new FrameStore(Path.Combine(_tempDir, "frames"));

        var frame = store.ImportPng(source);

        var slot = Assert.Single(frame.Slots);
        Assert.Equal(0, slot.X);
        Assert.Equal(0, slot.Y);
        Assert.Equal(100, slot.Width);
        Assert.Equal(80, slot.Height);
    }

    private static SKBitmap CreateBitmapWithOpaqueFrameAndWindows(int width, int height, SKRect? opaqueFrame, params SKRect[] transparentWindows)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        if (opaqueFrame is { } frameRect)
        {
            using var framePaint = new SKPaint { Color = SKColors.Black };
            canvas.DrawRect(frameRect, framePaint);
        }
        using var clearPaint = new SKPaint
        {
            Color = SKColors.Transparent,
            BlendMode = SKBlendMode.Src,
        };
        foreach (var window in transparentWindows)
            canvas.DrawRect(window, clearPaint);
        return bitmap;
    }

    [Fact]
    public void DetectPhotoSlots_IgnoresOuterTransparentMargin()
    {
        using var bitmap = CreateBitmapWithOpaqueFrameAndWindows(
            200, 150, new SKRect(20, 20, 180, 130), new SKRect(50, 50, 150, 100));

        var slots = FrameStore.DetectPhotoSlots(bitmap);

        var slot = Assert.Single(slots);
        Assert.Equal(50, slot.X);
        Assert.Equal(50, slot.Y);
        Assert.Equal(100, slot.Width);
        Assert.Equal(50, slot.Height);
    }

    [Fact]
    public void DetectPhotoSlots_DetectsFullBleedWindowTouchingEdges()
    {
        using var bitmap = CreateBitmapWithOpaqueFrameAndWindows(
            200, 100, new SKRect(0, 0, 200, 100), new SKRect(0, 20, 200, 80));

        var slots = FrameStore.DetectPhotoSlots(bitmap);

        var slot = Assert.Single(slots);
        Assert.Equal(0, slot.X);
        Assert.Equal(20, slot.Y);
        Assert.Equal(200, slot.Width);
        Assert.Equal(60, slot.Height);
    }

    [Fact]
    public void DetectPhotoSlots_KeepsMultipleWindowsSeparatedByThinOpaqueLine()
    {
        using var bitmap = CreateBitmapWithOpaqueFrameAndWindows(
            300, 120, new SKRect(0, 0, 300, 120),
            new SKRect(20, 20, 148, 100),
            new SKRect(150, 20, 280, 100));

        var slots = FrameStore.DetectPhotoSlots(bitmap);

        Assert.Equal(2, slots.Count);
        Assert.Equal(20, slots[0].X);
        Assert.Equal(128, slots[0].Width);
        Assert.Equal(150, slots[1].X);
        Assert.Equal(130, slots[1].Width);
        Assert.Equal(0, slots[0].Index);
        Assert.Equal(1, slots[1].Index);
    }

    [Fact]
    public void DetectPhotoSlots_IgnoresTinyDecorativeHole()
    {
        using var bitmap = CreateBitmapWithOpaqueFrameAndWindows(
            300, 120, new SKRect(0, 0, 300, 120),
            new SKRect(20, 20, 200, 100),
            new SKRect(260, 40, 270, 60));

        var slots = FrameStore.DetectPhotoSlots(bitmap);

        var slot = Assert.Single(slots);
        Assert.Equal(20, slot.X);
        Assert.Equal(20, slot.Y);
        Assert.Equal(180, slot.Width);
        Assert.Equal(80, slot.Height);
    }

    [Fact]
    public void DetectPhotoSlots_HandlesSemiTransparentInteriorWindow()
    {
        var info = new SKImageInfo(300, 200, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Black);
        using var semiTransparent = new SKPaint
        {
            Color = new SKColor(0, 0, 0, 120),
            BlendMode = SKBlendMode.Src,
        };
        canvas.DrawRect(new SKRect(50, 40, 250, 160), semiTransparent);

        var slot = Assert.Single(FrameStore.DetectPhotoSlots(bitmap));
        Assert.Equal(50, slot.X, 1);
        Assert.Equal(40, slot.Y, 1);
        Assert.Equal(200, slot.Width, 1);
        Assert.Equal(120, slot.Height, 1);
    }

    [Fact]
    public void DetectPhotoSlots_FindsBothWindowsInsideOuterTransparentMargin()
    {
        using var bitmap = CreateBitmapWithOpaqueFrameAndWindows(
            360, 200, new SKRect(20, 20, 340, 180),
            new SKRect(40, 40, 170, 160),
            new SKRect(190, 40, 320, 160));

        var slots = FrameStore.DetectPhotoSlots(bitmap);

        Assert.Equal(2, slots.Count);
        Assert.Equal(40, slots[0].X, 1);
        Assert.Equal(40, slots[0].Y, 1);
        Assert.Equal(130, slots[0].Width, 1);
        Assert.Equal(120, slots[0].Height, 1);
        Assert.Equal(190, slots[1].X, 1);
        Assert.Equal(130, slots[1].Width, 1);
    }

    [Fact]
    public void SavedFrames_KeepTheirOwnPhotoZoneSettings()
    {
        var store = new FrameStore(Path.Combine(_tempDir, "frames"));
        var frameA = new BoothFrame
        {
            Id = "frame-a",
            Name = "A",
            Slots = [new TemplateSlot { Index = 0, X = 10, Y = 20, Width = 100, Height = 80 }],
        };
        var frameB = new BoothFrame
        {
            Id = "frame-b",
            Name = "B",
            Slots = [new TemplateSlot { Index = 0, X = 30, Y = 40, Width = 200, Height = 150 }],
        };
        store.Save(frameA);
        store.Save(frameB);

        frameA.Slots[0].X = 55;
        frameA.Slots[0].Width = 120;
        store.Save(frameA);

        var reloadedA = store.GetById("frame-a");
        var reloadedB = store.GetById("frame-b");
        Assert.NotNull(reloadedA);
        Assert.NotNull(reloadedB);
        Assert.Equal(55, Assert.Single(reloadedA.Slots).X, 1);
        Assert.Equal(120, Assert.Single(reloadedA.Slots).Width, 1);
        Assert.Equal(30, Assert.Single(reloadedB.Slots).X, 1);
        Assert.Equal(200, Assert.Single(reloadedB.Slots).Width, 1);
    }

    private static string CreateStripFramePng(string folder, int width, int height)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"strip-{Guid.NewGuid():N}.png");
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.DodgerBlue);
        using var clearPaint = new SKPaint
        {
            Color = SKColors.Transparent,
            BlendMode = SKBlendMode.Src,
        };
        // Four identical, vertically aligned openings (a classic "bandelette" layout).
        for (var i = 0; i < 4; i++)
            canvas.DrawRect(new SKRect(50, 40 + i * 180, 350, 180 + i * 180), clearPaint);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    [Fact]
    public void ImportPng_Strip_DetectsFourOpenings_AndPersistsSharedSettings()
    {
        var source = CreateStripFramePng(_tempDir, 400, 800);
        var store = new FrameStore(Path.Combine(_tempDir, "strip-frames"));

        var frame = store.ImportPng(source, category: FrameCategory.Strip);

        Assert.Equal(FrameCategory.Strip, frame.Category);
        Assert.True(frame.IsStrip);
        Assert.Equal(4, frame.Slots.Count);
        Assert.Equal([0, 1, 2, 3], frame.Slots.OrderBy(slot => slot.Y).Select(slot => slot.Index).ToArray());
        Assert.Equal(200, frame.CutLineX);
        Assert.Equal(4, frame.RequiredPhotosCount);

        frame.ApplySharedZone(70, 50, 280, 120);
        store.Save(frame);
        var reloaded = store.GetById(frame.Id);
        Assert.NotNull(reloaded);
        Assert.True(reloaded.IsStrip);
        Assert.Equal(200, reloaded.CutLineX);
        var shared = reloaded.GetSharedZone();
        Assert.Equal(70, shared.X, 1);
        Assert.Equal(50, shared.Y, 1);
        Assert.Equal(280, shared.Width, 1);
        Assert.Equal(120, shared.Height, 1);
        Assert.Equal([50, 230, 410, 590], reloaded.Slots.OrderBy(slot => slot.Y).Select(slot => (int)Math.Round(slot.Y)).ToArray());
    }

    [Fact]
    public void ImportPng_AutoDetectsStripCategory_WhenFourOpeningsAreAlignedInColumn()
    {
        var source = CreateStripFramePng(_tempDir, 400, 800);
        var store = new FrameStore(Path.Combine(_tempDir, "strip-auto"));

        var frame = store.ImportPng(source);

        Assert.True(frame.IsStrip);
        Assert.Equal(4, frame.Slots.Count);
    }

    [Fact]
    public void SharedStripAdjustment_MovesAllFourOpeningsTogether()
    {
        var frame = new BoothFrame
        {
            Category = FrameCategory.Strip,
            Width = 400,
            Height = 800,
            Slots =
            [
                new TemplateSlot { Index = 0, X = 50, Y = 40, Width = 300, Height = 140 },
                new TemplateSlot { Index = 1, X = 50, Y = 220, Width = 300, Height = 140 },
                new TemplateSlot { Index = 2, X = 50, Y = 400, Width = 300, Height = 140 },
                new TemplateSlot { Index = 3, X = 50, Y = 580, Width = 300, Height = 140 },
            ],
        };

        frame.ApplySharedZone(70, 60, 280, 120);

        Assert.All(frame.Slots, slot =>
        {
            Assert.Equal(70, slot.X, 1);
            Assert.Equal(280, slot.Width, 1);
            Assert.Equal(120, slot.Height, 1);
        });
        Assert.Equal([60, 240, 420, 600], frame.Slots.Select(slot => (int)Math.Round(slot.Y)).ToArray());
    }

    [Fact]
    public void Delete_RemovesFrameJsonAndImportedPng()
    {
        var source = CreateFramePng(_tempDir, 100, 80, new SKRect(10, 10, 90, 70));
        var store = new FrameStore(Path.Combine(_tempDir, "frames"));
        var frame = store.ImportPng(source);

        store.Delete(frame.Id);

        Assert.Null(store.GetById(frame.Id));
        Assert.False(File.Exists(frame.ImagePath));
    }

    [Fact]
    public void GetRandomFrame_ReturnsNull_WhenNoFramesExist()
    {
        var store = new FrameStore(Path.Combine(_tempDir, "frames"));
        Assert.Null(store.GetRandomFrame());
    }

    [Fact]
    public void GetRandomFrame_AvoidsThePreviousFrameWhenPossible()
    {
        var store = new FrameStore(Path.Combine(_tempDir, "frames"));
        var frameA = new BoothFrame { Id = "a", Name = "A" };
        var frameB = new BoothFrame { Id = "b", Name = "B" };
        store.Save(frameA);
        store.Save(frameB);

        var random = new Random(42);
        for (var i = 0; i < 20; i++)
        {
            var picked = store.GetRandomFrame(avoidId: frameA.Id, random: random);
            Assert.NotNull(picked);
            Assert.Equal(frameB.Id, picked.Id);
        }
    }

    [Fact]
    public void GetRandomFrame_WithSingleFrame_ReturnsThatFrame()
    {
        var store = new FrameStore(Path.Combine(_tempDir, "one-frame"));
        store.Save(new BoothFrame { Id = "only", Name = "Only" });

        var picked = store.GetRandomFrame(avoidId: "only");

        Assert.NotNull(picked);
        Assert.Equal("only", picked.Id);
    }

    [Fact]
    public void GetRandomFrame_WithCategory_OnlyReturnsFramesOfThatCategory()
    {
        var store = new FrameStore(Path.Combine(_tempDir, "categorized"));
        store.Save(new BoothFrame { Id = "classic", Name = "Classic", Category = FrameCategory.Classic });
        store.Save(new BoothFrame { Id = "strip", Name = "Strip", Category = FrameCategory.Strip });

        var picked = store.GetRandomFrame(category: FrameCategory.Strip);

        Assert.NotNull(picked);
        Assert.Equal("strip", picked.Id);
        Assert.Equal("classic", store.GetById("classic", FrameCategory.Classic)?.Id);
        Assert.Null(store.GetById("classic", FrameCategory.Strip));
    }
}

public class FrameRendererTests
{
    private static byte[] CreateSolidPhoto(int width, int height, SKColor color)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(color);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 95);
        return data.ToArray();
    }

    private static string CreateBlueFrameWithHole(string folder, int width, int height, SKRect hole)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "frame.png");
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.DodgerBlue);
        using var clearPaint = new SKPaint
        {
            Color = SKColors.Transparent,
            BlendMode = SKBlendMode.Src,
        };
        canvas.DrawRect(hole, clearPaint);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    [Fact]
    public void Render_WithFrame_PlacesPhotoBehindTransparentPng()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"lumio_frame_render_{Guid.NewGuid():N}");
        try
        {
            var hole = new SKRect(40, 20, 160, 80);
            var frame = new BoothFrame
            {
                ImagePath = CreateBlueFrameWithHole(tempDir, 200, 100, hole),
                Width = 200,
                Height = 100,
                Slots =
                [
                    new TemplateSlot { Index = 0, X = 40, Y = 20, Width = 120, Height = 60 }
                ],
            };
            var template = new BoothTemplate
            {
                Width = 200,
                Height = 100,
                BackgroundColorHex = "#000000",
                Slots =
                [
                    new TemplateSlot { Index = 0, X = 0, Y = 0, Width = 200, Height = 100 }
                ],
            };
            using var photo = SKBitmap.Decode(CreateSolidPhoto(300, 200, SKColors.Red));
            var jpeg = EncodeJpeg(photo);
            var renderer = new CollageRenderer();

            var rendered = renderer.Render(
                template,
                [jpeg],
                embedLogo: false,
                embedEventText: false,
                frame: frame);

            using var bitmap = SKBitmap.Decode(rendered);
            Assert.Equal(200, bitmap.Width);
            Assert.Equal(100, bitmap.Height);

            // Through the transparent hole the photo (red) is visible...
            var center = bitmap.GetPixel(100, 50);
            Assert.True(center.Red > 180 && center.Green < 80 && center.Blue < 80, $"center was {center}");

            // ...while the opaque PNG frame (blue) stays in front.
            var corner = bitmap.GetPixel(10, 10);
            Assert.True(corner.Blue > 180 && corner.Red < 80, $"corner was {corner}");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    private static byte[] EncodeJpeg(SKBitmap bitmap)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 95);
        return data.ToArray();
    }
}
