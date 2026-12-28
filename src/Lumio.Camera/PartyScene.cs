using SkiaSharp;

namespace Lumio.Camera;

/// <summary>
/// Elegant black-and-gold backdrop: deep black with soft golden halos and sparse warm bokeh.
/// Used animated by the test camera and as background on the start screen while the battery saver
/// keeps the real camera's live view switched off (layered so the halos can breathe cheaply).
/// </summary>
public static class PartyScene
{
    private static readonly SKColor[] HaloColors =
    [
        new(201, 167, 90),  // classy gold
        new(231, 205, 138), // champagne highlight
        new(243, 227, 174), // bright sheen
        new(140, 106, 46),  // deep antique gold
        new(212, 181, 108), // warm gold
    ];

    /// <summary>Renders the still backdrop (no animation) as PNG for the start screen.</summary>
    public static byte[] RenderStillPng(int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        DrawBackdrop(surface.Canvas, width, height, 0f, animated: false);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>
    /// Renders the start screen backdrop as three PNG layers: the black/gold scene and two transparent
    /// layers of soft golden halos. Fading the halo layers against each other makes them breathe.
    /// </summary>
    public static (byte[] Background, byte[] HalosA, byte[] HalosB) RenderLayeredPng(int width, int height)
    {
        var size = MathF.Max(width, height);
        return (
            Render(width, height, canvas =>
            {
                DrawSky(canvas, width, height, size, 0f);
                DrawBokeh(canvas, width, height, size, 0f, layer: 0);
                DrawVignette(canvas, width, height, size);
            }),
            Render(width, height, canvas => DrawBokeh(canvas, width, height, size, 0f, layer: 1)),
            Render(width, height, canvas => DrawBokeh(canvas, width, height, size, 0f, layer: 2)));
    }

    private static byte[] Render(int width, int height, Action<SKCanvas> draw)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        draw(surface.Canvas);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <param name="time">Seconds; makes the halos drift and breathe when <paramref name="animated"/>.</param>
    public static void DrawBackdrop(SKCanvas canvas, int width, int height, float time, bool animated)
    {
        var t = animated ? time : 0f;
        var size = MathF.Max(width, height);

        DrawSky(canvas, width, height, size, t);
        DrawBokeh(canvas, width, height, size, t, layer: 0);
        DrawVignette(canvas, width, height, size);
    }

    private static void DrawSky(SKCanvas canvas, int width, int height, float size, float t)
    {
        using var paint = new SKPaint { IsAntialias = true, IsDither = true };

        // Deep black base
        paint.Shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0), new SKPoint(0, height),
            [new SKColor(4, 4, 5), new SKColor(14, 12, 8), new SKColor(4, 4, 5)],
            [0f, 0.45f, 1f],
            SKShaderTileMode.Clamp);
        canvas.DrawRect(0, 0, width, height, paint);

        // Large discreet golden glows, slowly breathing when animated
        var breathe = 1f + 0.07f * MathF.Sin(t * 0.55f);
        DrawGlow(canvas, paint, width * 0.5f, height * 0.36f, size * 0.52f * breathe, new SKColor(201, 167, 90, 58));
        DrawGlow(canvas, paint, width * 0.1f, height * 0.86f, size * 0.42f, new SKColor(140, 106, 46, 44));
        DrawGlow(canvas, paint, width * 0.92f, height * 0.72f, size * 0.38f, new SKColor(231, 205, 138, 40));
    }

    private static void DrawGlow(SKCanvas canvas, SKPaint paint, float x, float y, float radius, SKColor color)
    {
        paint.Shader = SKShader.CreateRadialGradient(
            new SKPoint(x, y), radius,
            [color, color.WithAlpha(0)],
            [0f, 1f],
            SKShaderTileMode.Clamp);
        canvas.DrawCircle(x, y, radius, paint);
    }

    /// <param name="layer">0 = always-on scene bokeh, 1/2 = alternating halo layers for subtle movement.</param>
    private static void DrawBokeh(SKCanvas canvas, int width, int height, float size, float t, int layer)
    {
        var random = new Random(1337);
        using var fill = new SKPaint { IsAntialias = true, IsDither = true };
        using var ring = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke };

        for (var i = 0; i < 30; i++)
        {
            var depth = (float)random.NextDouble();
            var radius = size * (0.007f + 0.038f * depth * depth + 0.009f * (float)random.NextDouble());
            var baseX = (float)random.NextDouble();
            var baseY = 0.12f + 0.8f * (float)random.NextDouble();
            var phase = (float)random.NextDouble() * MathF.Tau;
            var color = HaloColors[random.Next(HaloColors.Length)];
            var ownerLayer = depth < 0.4f ? 1 : 2;

            if (layer != 0 && ownerLayer != layer)
                continue;

            var x = width * baseX + size * 0.02f * (0.3f + depth) * MathF.Sin(t * 0.25f + phase);
            var y = height * baseY + size * 0.012f * (0.3f + depth) * MathF.Cos(t * 0.2f + phase);
            var alpha = (byte)(22 + 52 * (1f - depth * 0.6f) * (0.75f + 0.25f * MathF.Sin(t * 0.9f + phase)));

            var blur = radius * (0.12f + 0.45f * depth);
            using var mask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, blur);
            fill.MaskFilter = mask;
            fill.Color = color.WithAlpha(alpha);
            canvas.DrawCircle(x, y, radius, fill);

            if (depth < 0.5f)
            {
                ring.MaskFilter = mask;
                ring.StrokeWidth = MathF.Max(1f, radius * 0.07f);
                ring.Color = color.WithAlpha((byte)(alpha * 0.85f));
                canvas.DrawCircle(x, y, radius * 0.96f, ring);
            }
        }
    }

    private static void DrawVignette(SKCanvas canvas, int width, int height, float size)
    {
        using var paint = new SKPaint { IsAntialias = true, IsDither = true };
        paint.Shader = SKShader.CreateRadialGradient(
            new SKPoint(width * 0.5f, height * 0.5f), size * 0.75f,
            [SKColors.Transparent, new SKColor(0, 0, 0, 170)],
            [0.5f, 1f],
            SKShaderTileMode.Clamp);
        canvas.DrawRect(0, 0, width, height, paint);
    }
}
