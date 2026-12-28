using Lumio.Imaging;
using SkiaSharp;
using Xunit;

namespace Lumio.Tests;

public class CollageTests
{
    private static byte[] CreateSamplePhoto(int width, int height, SKColor color)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        surface.Canvas.Clear(color);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    [Fact]
    public void Render_SinglePhotoPostcard_ProducesExpectedDimensions()
    {
        var template = BuiltInTemplates.CreateSinglePhotoPostcard();
        var renderer = new CollageRenderer();

        var photo = CreateSamplePhoto(3000, 2000, SKColors.Crimson);
        var rendered = renderer.Render(template, [photo], new Dictionary<string, string>
        {
            ["EventName"] = "Marcel & Julia",
            ["Date"] = "16.10.2026"
        });

        Assert.NotNull(rendered);
        Assert.True(rendered.Length > 1000);

        using var bitmap = SKBitmap.Decode(rendered);
        Assert.Equal(template.Width, bitmap.Width);
        Assert.Equal(template.Height, bitmap.Height);
    }

    [Fact]
    public void Render_DoubleStripForSelphy_RendersCorrectly()
    {
        var template = BuiltInTemplates.CreateDoubleStripForSelphy();
        var renderer = new CollageRenderer();

        Assert.Equal(4, template.RequiredPhotosCount);
        Assert.Equal(1200, template.Width);
        Assert.Equal(1800, template.Height);
        Assert.Equal(600, template.CutLineX);
        Assert.Equal(8, template.Slots.Count);
        Assert.Equal(4, template.Slots.Select(s => s.Index).Distinct().Count());

        var leftSlots = template.Slots.Where(s => s.X < template.Width / 2f).OrderBy(s => s.Y).ToList();
        var rightSlots = template.Slots.Where(s => s.X >= template.Width / 2f).OrderBy(s => s.Y).ToList();
        Assert.Equal(4, leftSlots.Count);
        Assert.Equal(4, rightSlots.Count);
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(leftSlots[i].Index, rightSlots[i].Index);
            Assert.Equal(leftSlots[i].Y, rightSlots[i].Y);
            Assert.Equal(leftSlots[i].Width, rightSlots[i].Width);
            Assert.Equal(leftSlots[i].Height, rightSlots[i].Height);
            Assert.Equal(leftSlots[i].X + 600, rightSlots[i].X);
        }

        var photos = new[]
        {
            CreateSamplePhoto(1000, 1000, SKColors.Teal),
            CreateSamplePhoto(1000, 1000, SKColors.Gold),
            CreateSamplePhoto(1000, 1000, SKColors.Coral),
            CreateSamplePhoto(1000, 1000, SKColors.SteelBlue)
        };

        var rendered = renderer.Render(template, photos, new Dictionary<string, string>
        {
            ["EventName"] = "Hochzeit 2026",
            ["Date"] = "Oktober 2026"
        });

        Assert.NotNull(rendered);
        using var bitmap = SKBitmap.Decode(rendered);
        Assert.Equal(1200, bitmap.Width);
        Assert.Equal(1800, bitmap.Height);

        // Both strips contain the same photos (left/right halves match away from the cut line).
        var leftPixel = bitmap.GetPixel(300, 240);
        var rightPixel = bitmap.GetPixel(900, 240);
        Assert.Equal(leftPixel, rightPixel);
    }

    [Fact]
    public void Render_WithStripFrame_MapsFourPhotosAndKeepsCutGuide()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"lumio_strip_render_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var framePath = Path.Combine(tempDir, "strip.png");
            using (var frameBitmap = new SKBitmap(new SKImageInfo(400, 800, SKColorType.Bgra8888, SKAlphaType.Premul)))
            {
                using (var canvas = new SKCanvas(frameBitmap))
                {
                    canvas.Clear(SKColors.DodgerBlue);
                    using var clearPaint = new SKPaint { Color = SKColors.Transparent, BlendMode = SKBlendMode.Src };
                    for (var i = 0; i < 4; i++)
                        canvas.DrawRect(new SKRect(50, 40 + i * 180, 350, 180 + i * 180), clearPaint);
                }
                using var frameImage = SKImage.FromBitmap(frameBitmap);
                using var frameData = frameImage.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(framePath, frameData.ToArray());
            }

            var store = new FrameStore(Path.Combine(tempDir, "frames"));
            var frame = store.ImportPng(framePath, category: FrameCategory.Strip);
            var template = new BoothTemplate
            {
                Width = 400,
                Height = 800,
                BackgroundColorHex = "#000000",
                Slots = [new TemplateSlot { Index = 0, X = 0, Y = 0, Width = 400, Height = 800 }],
            };
            var photos = new[]
            {
                CreateSamplePhoto(200, 200, SKColors.Red),
                CreateSamplePhoto(200, 200, SKColors.Lime),
                CreateSamplePhoto(200, 200, SKColors.Blue),
                CreateSamplePhoto(200, 200, SKColors.Yellow),
            };

            var rendered = new CollageRenderer().Render(
                template,
                photos,
                embedLogo: false,
                embedEventText: false,
                frame: frame);

            using var bitmap = SKBitmap.Decode(rendered);
            Assert.Equal(400, bitmap.Width);
            Assert.Equal(800, bitmap.Height);

            var center0 = bitmap.GetPixel(200, 110);
            var center1 = bitmap.GetPixel(200, 290);
            var center2 = bitmap.GetPixel(200, 470);
            var center3 = bitmap.GetPixel(200, 650);
            Assert.True(center0.Red > 170 && center0.Green < 100, $"photo 1 expected red, was {center0}");
            Assert.True(center1.Green > 170 && center1.Red < 110, $"photo 2 expected green, was {center1}");
            Assert.True(center2.Blue > 170 && center2.Red < 100, $"photo 3 expected blue, was {center2}");
            Assert.True(center3.Red > 170 && center3.Green > 170 && center3.Blue < 110, $"photo 4 expected yellow, was {center3}");

            // The central dashed cut guide is still present on the opaque frame.
            var framePixel = bitmap.GetPixel(180, 20);
            var cutPixel = bitmap.GetPixel(200, 10);
            var maxDiff = Math.Max(Math.Abs(framePixel.Red - cutPixel.Red),
                Math.Max(Math.Abs(framePixel.Green - cutPixel.Green), Math.Abs(framePixel.Blue - cutPixel.Blue)));
            Assert.True(maxDiff > 15, $"expected a visible cut guide at the centre, frame={framePixel}, cut={cutPixel}");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Render_WithFrame_RemovesEventNameButKeepsOtherText()
    {
        var template = new BoothTemplate
        {
            Width = 400,
            Height = 200,
            BackgroundColorHex = "#000000",
            Slots = [new TemplateSlot { Index = 0, X = 0, Y = 0, Width = 400, Height = 200 }],
            Texts =
            [
                new TemplateText { Text = "{EventName}", X = 200, Y = 80, FontSize = 48, ColorHex = "#FFFFFF", Alignment = "Center" },
                new TemplateText { Text = "{Date}", X = 200, Y = 160, FontSize = 48, ColorHex = "#FFFFFF", Alignment = "Center" },
            ],
        };
        var metadata = new Dictionary<string, string>
        {
            ["EventName"] = "Mariage",
            ["Date"] = "28.12.2026",
        };
        var frame = new BoothFrame
        {
            Width = 400,
            Height = 200,
            Slots = [new TemplateSlot { Index = 0, X = 0, Y = 0, Width = 400, Height = 200 }],
        };
        var photo = CreateSamplePhoto(400, 200, SKColors.Black);
        var renderer = new CollageRenderer();

        static int CountBrightPixels(SKBitmap bitmap, int yFrom, int yTo)
        {
            var count = 0;
            for (var y = yFrom; y < yTo; y++)
                for (var x = 0; x < bitmap.Width; x++)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel.Red > 180 && pixel.Green > 180 && pixel.Blue > 180)
                        count++;
                }
            return count;
        }

        var withFrame = renderer.Render(template, [photo], metadata, embedLogo: false, embedEventText: true, frame: frame);
        using (var bitmap = SKBitmap.Decode(withFrame))
        {
            Assert.Equal(0, CountBrightPixels(bitmap, 35, 90));
            Assert.True(CountBrightPixels(bitmap, 115, 170) > 50, "the date text should still be drawn");
        }

        var withoutFrame = renderer.Render(template, [photo], metadata, embedLogo: false, embedEventText: true);
        using (var bitmap = SKBitmap.Decode(withoutFrame))
        {
            Assert.True(CountBrightPixels(bitmap, 35, 90) > 50, "the event name should still be drawn without a frame");
        }
    }

    [Fact]
    public void Render_DoesNotEmbedLumioLogoByDefault()
    {
        var template = new BoothTemplate
        {
            Width = 400,
            Height = 300,
            BackgroundColorHex = "#000000",
            Slots = [new TemplateSlot { Index = 0, X = 0, Y = 0, Width = 400, Height = 300 }],
        };
        var renderer = new CollageRenderer();

        var rendered = renderer.Render(
            template,
            [CreateSamplePhoto(400, 300, SKColors.Red)],
            embedLogo: true,
            logoPosition: "BottomRight",
            embedEventText: false);

        using var bitmap = SKBitmap.Decode(rendered);
        var bottomRight = bitmap.GetPixel(340, 230);
        Assert.True(bottomRight.Red > 180 && bottomRight.Green < 90 && bottomRight.Blue < 90,
            $"the former Lumio logo area should stay plain photo, was {bottomRight}");
    }

    [Fact]
    public void Render_WithCustomLogo_DrawsTheAdminsLogoInTheSelectedCorner()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"lumio_logo_render_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var logoPath = Path.Combine(tempDir, "logo.png");
            using (var logoBitmap = new SKBitmap(new SKImageInfo(40, 20, SKColorType.Bgra8888, SKAlphaType.Premul)))
            {
                using (var canvas = new SKCanvas(logoBitmap))
                    canvas.Clear(SKColors.DodgerBlue);
                using var logoImage = SKImage.FromBitmap(logoBitmap);
                using var logoData = logoImage.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(logoPath, logoData.ToArray());
            }

            var template = new BoothTemplate
            {
                Width = 400,
                Height = 300,
                BackgroundColorHex = "#000000",
                Slots = [new TemplateSlot { Index = 0, X = 0, Y = 0, Width = 400, Height = 300 }],
            };
            var renderer = new CollageRenderer();

            var rendered = renderer.Render(
                template,
                [CreateSamplePhoto(400, 300, SKColors.Red)],
                embedLogo: true,
                logoPosition: "BottomRight",
                embedEventText: false,
                logoImagePath: logoPath);

            using var bitmap = SKBitmap.Decode(rendered);
            var logoCenter = bitmap.GetPixel(304, 234);
            Assert.True(logoCenter.Blue > 170 && logoCenter.Red < 90,
                $"the custom logo should be visible in the bottom-right corner, was {logoCenter}");
            var topLeft = bitmap.GetPixel(10, 10);
            Assert.True(topLeft.Red > 180 && topLeft.Blue < 90, $"the photo should stay visible elsewhere, was {topLeft}");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
