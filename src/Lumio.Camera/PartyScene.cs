using Lumio.Core.Theming;
using SkiaSharp;

namespace Lumio.Camera;

/// <summary>
/// Evening party backdrop in the active theme's colors: a deep gradient with two draped garlands of fairy lights.
/// Used animated by the test camera and as background on the start screen while the battery saver keeps the
/// real camera's live view switched off. The start screen renders the light bulbs as two separate layers so the
/// UI can let the garlands breathe gently without redrawing the scene.
/// </summary>
public static class PartyScene
{
    /// <summary>Default theme accents (chic gold) – used when no theme accents are supplied.</summary>
    public static readonly IReadOnlyList<SKColor> DefaultAccents =
    [
        new(198, 166, 106), // champagne gold
        new(229, 210, 165), // soft gold
        new(128, 104, 63), // dark gold
    ];

    /// <summary>Renders the still backdrop (no animation) as PNG for the start screen, using the default theme.</summary>
    public static byte[] RenderStillPng(int width, int height) =>
        RenderStillPng(width, height, (BoothTheme?)null);

    /// <summary>Renders the still backdrop using the colors of the given theme.</summary>
    public static byte[] RenderStillPng(int width, int height, BoothTheme? theme)
    {
        var activeTheme = theme ?? ThemeCatalog.Get(ThemeCatalog.DefaultId);
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        DrawBackdrop(surface.Canvas, width, height, 0f, animated: false, activeTheme);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Renders the still backdrop with the given accent colors (theme dependent).</summary>
    public static byte[] RenderStillPng(int width, int height, IReadOnlyList<SKColor>? accents)
    {
        var palette = ResolveAccents(accents);
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        DrawBackdropAccents(surface.Canvas, width, height, 0f, animated: false, palette);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>
    /// Renders the start screen backdrop as three PNG layers: the scene with the bare light strings, and two
    /// transparent layers holding every other bulb. Fading the bulb layers gently against each other lets the
    /// fairy lights breathe without redrawing the scene.
    /// </summary>
    public static (byte[] Background, byte[] BulbsA, byte[] BulbsB) RenderLayeredPng(int width, int height) =>
        RenderLayeredPng(width, height, (BoothTheme?)null);

    /// <summary>Layered start screen backdrop using the colors of the given theme.</summary>
    public static (byte[] Background, byte[] BulbsA, byte[] BulbsB) RenderLayeredPng(
        int width, int height, BoothTheme? theme)
    {
        var activeTheme = theme ?? ThemeCatalog.Get(ThemeCatalog.DefaultId);
        var size = MathF.Max(width, height);
        return (
            Render(width, height, canvas =>
            {
                DrawSky(canvas, width, height, size, activeTheme);
                DrawGarlands(canvas, width, height, size, 0f, animated: false, activeTheme, part: 0);
                DrawVignette(canvas, width, height, size);
            }),
            Render(width, height, canvas =>
                DrawGarlands(canvas, width, height, size, 0f, animated: false, activeTheme, part: 1)),
            Render(width, height, canvas =>
                DrawGarlands(canvas, width, height, size, 0f, animated: false, activeTheme, part: 2)));
    }

    /// <summary>Layered start screen backdrop using the given accent colors (theme dependent).</summary>
    public static (byte[] Background, byte[] BulbsA, byte[] BulbsB) RenderLayeredPng(
        int width, int height, IReadOnlyList<SKColor>? accents)
    {
        var palette = ResolveAccents(accents);
        return (
            Render(width, height, canvas =>
            {
                DrawSkyAccents(canvas, width, height, palette);
                DrawFairyLightsAccents(canvas, width, height, 0f, animated: false, palette, bulbs: BulbsNone);
                DrawVignetteAccents(canvas, width, height);
            }),
            Render(width, height, canvas =>
                DrawFairyLightsAccents(canvas, width, height, 0f, animated: false, palette, bulbs: BulbsEven, wire: false)),
            Render(width, height, canvas =>
                DrawFairyLightsAccents(canvas, width, height, 0f, animated: false, palette, bulbs: BulbsOdd, wire: false)));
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

    /// <summary>Draws the complete backdrop (used by the animated test camera), using the default theme.</summary>
    /// <param name="time">Seconds; drives the gentle twinkling bulbs when <paramref name="animated"/>.</param>
    public static void DrawBackdrop(SKCanvas canvas, int width, int height, float time, bool animated) =>
        DrawBackdrop(canvas, width, height, time, animated, ThemeCatalog.Get(ThemeCatalog.DefaultId));

    /// <summary>Draws the complete backdrop with the colors of the given theme.</summary>
    public static void DrawBackdrop(SKCanvas canvas, int width, int height, float time, bool animated,
        BoothTheme? theme)
    {
        var activeTheme = theme ?? ThemeCatalog.Get(ThemeCatalog.DefaultId);
        var t = animated ? time : 0f;
        var size = MathF.Max(width, height);

        DrawSky(canvas, width, height, size, activeTheme);
        DrawGarlands(canvas, width, height, size, t, animated, activeTheme, part: 0);
        DrawGarlands(canvas, width, height, size, t, animated, activeTheme, part: 1);
        DrawGarlands(canvas, width, height, size, t, animated, activeTheme, part: 2);
        DrawVignette(canvas, width, height, size);
    }

    /// <summary>Draws the complete backdrop with the given accent colors.</summary>
    public static void DrawBackdrop(SKCanvas canvas, int width, int height, float time, bool animated,
        IReadOnlyList<SKColor>? accents)
    {
        var palette = ResolveAccents(accents);
        var t = animated ? time : 0f;
        DrawBackdropAccents(canvas, width, height, t, animated, palette);
    }

    private static void DrawBackdropAccents(SKCanvas canvas, int width, int height, float t, bool animated,
        SKColor[] palette)
    {
        DrawSkyAccents(canvas, width, height, palette);
        DrawFairyLightsAccents(canvas, width, height, t, animated, palette);
        DrawVignetteAccents(canvas, width, height);
    }

    // ==================== THEME-BASED SCENE ====================

    private static void DrawSky(SKCanvas canvas, int width, int height, float size, BoothTheme theme)
    {
        using var paint = new SKPaint { IsAntialias = true, IsDither = true };
        paint.Shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0), new SKPoint(0, height),
            [
                ParseColor(theme.BackdropBaseTop),
                ParseColor(theme.BackdropBaseMid),
                ParseColor(theme.BackdropBaseBottom),
            ],
            [0f, 0.5f, 1f],
            SKShaderTileMode.Clamp);
        canvas.DrawRect(0, 0, width, height, paint);

        var accent = ParseColor(theme.Accent);
        DrawGlow(canvas, paint, width * 0.5f, height * 0.1f, size * 0.62f, WithAlpha(accent, 16));
        DrawGlow(canvas, paint, width * 0.12f, height * 0.92f, size * 0.42f,
            WithAlpha(ParseColor(theme.BackdropGlowRight), 7));
        DrawGlow(canvas, paint, width * 0.88f, height * 0.92f, size * 0.42f,
            WithAlpha(ParseColor(theme.BackdropGlowLeft), 7));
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

    private readonly record struct GarlandSpec(
        float TopY, float Sag, int Bulbs, float Scale, float Phase, float Intensity, int Offset);

    private static GarlandSpec[] GetGarlands(int width, int height)
    {
        var portrait = height > width;
        if (portrait)
        {
            return
            [
                new GarlandSpec(0.032f, 0.095f, 15, 0.95f, 0f, 1f, 0),
                new GarlandSpec(0.008f, 0.05f, 11, 0.7f, 1.4f, 0.65f, 1),
            ];
        }

        return
        [
            new GarlandSpec(0.042f, 0.22f, 21, 1f, 0f, 1f, 0),
            new GarlandSpec(0.004f, 0.11f, 15, 0.72f, 1.6f, 0.65f, 1),
        ];
    }

    private static float SwagY(float u, GarlandSpec spec, int height)
    {
        var swag = 4f * u * (1f - u);
        return (spec.TopY + spec.Sag * MathF.Pow(MathF.Max(0f, swag), 0.9f)) * height;
    }

    private static void DrawGarlands(SKCanvas canvas, int width, int height, float size, float time,
        bool animated, BoothTheme theme, int part)
    {
        var minSide = MathF.Min(width, height);
        var accent = ParseColor(theme.Accent);
        var accentLight = ParseColor(theme.AccentLight);
        var specs = GetGarlands(width, height);

        foreach (var spec in specs)
        {
            if (part == 0)
            {
                using var builder = new SKPathBuilder();
                for (var s = 0; s <= 72; s++)
                {
                    var u = s / 72f;
                    var x = width * u;
                    var y = SwagY(u, spec, height);
                    if (s == 0) builder.MoveTo(x, y); else builder.LineTo(x, y);
                }
                using var path = builder.Detach();
                using var wirePaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = MathF.Max(1f, minSide * 0.0011f * spec.Scale),
                    StrokeCap = SKStrokeCap.Round,
                    Color = WithAlpha(accent, (byte)(70 * spec.Intensity)),
                };
                canvas.DrawPath(path, wirePaint);
            }

            var bulbRadius = MathF.Max(2f, minSide * 0.0062f * spec.Scale);
            for (var b = 0; b < spec.Bulbs; b++)
            {
                var u = (b + 0.5f) / spec.Bulbs;
                var x = width * u;
                var y = SwagY(u, spec, height);
                var bucket = ((b + spec.Offset) % 2) != 0 ? 2 : 1;
                var phase = spec.Phase + b * 1.37f;

                if (part == 0)
                {
                    using var baseGlow = new SKPaint
                    {
                        IsAntialias = true,
                        Color = WithAlpha(accent, (byte)Math.Clamp(80 * spec.Intensity, 0, 255)),
                    };
                    canvas.DrawCircle(x, y, bulbRadius * 0.9f, baseGlow);
                    using var innerGlow = new SKPaint
                    {
                        IsAntialias = true,
                        Color = WithAlpha(accentLight, (byte)Math.Clamp(105 * spec.Intensity, 0, 255)),
                    };
                    canvas.DrawCircle(x, y, bulbRadius * 0.65f, innerGlow);
                }

                if (part != bucket)
                    continue;

                var twinkle = (animated ? 0.78f + 0.22f * MathF.Sin(time * 1.55f + phase) : 0.9f) * spec.Intensity;
                var glowRadius = bulbRadius * 6.4f;
                using var glow = new SKPaint { IsAntialias = true, IsDither = true };
                glow.Shader = SKShader.CreateRadialGradient(
                    new SKPoint(x, y), glowRadius,
                    [
                        WithAlpha(accent, (byte)Math.Clamp(105 * twinkle, 0, 255)),
                        WithAlpha(accent, (byte)Math.Clamp(38 * twinkle, 0, 255)),
                        WithAlpha(accent, 0),
                    ],
                    [0f, 0.32f, 1f],
                    SKShaderTileMode.Clamp);
                canvas.DrawCircle(x, y, glowRadius, glow);

                using var bulb = new SKPaint { IsAntialias = true, IsDither = true };
                bulb.Shader = SKShader.CreateRadialGradient(
                    new SKPoint(x, y), bulbRadius,
                    [accentLight, WithAlpha(accent, (byte)Math.Clamp(230 * twinkle, 0, 255))],
                    [0f, 1f],
                    SKShaderTileMode.Clamp);
                canvas.DrawCircle(x, y, bulbRadius, bulb);

                using var highlight = new SKPaint
                {
                    IsAntialias = true,
                    Color = SKColors.White.WithAlpha((byte)Math.Clamp(190 * twinkle, 0, 255)),
                };
                canvas.DrawCircle(x, y, bulbRadius * 0.42f, highlight);
            }
        }
    }

    private static void DrawVignette(SKCanvas canvas, int width, int height, float size)
    {
        using var paint = new SKPaint { IsAntialias = true, IsDither = true };
        paint.Shader = SKShader.CreateRadialGradient(
            new SKPoint(width * 0.5f, height * 0.48f), size * 0.78f,
            [SKColors.Transparent, new SKColor(0, 0, 0, 195)],
            [0.48f, 1f],
            SKShaderTileMode.Clamp);
        canvas.DrawRect(0, 0, width, height, paint);
    }

    private static SKColor WithAlpha(SKColor color, byte alpha) =>
        new(color.Red, color.Green, color.Blue, alpha);

    private static SKColor ParseColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return SKColors.Gold;
        var value = hex.Trim().TrimStart('#');
        if (value.Length == 8)
            value = value[2..];
        if (value.Length != 6 || !uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
            return SKColors.Gold;
        return new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    // ==================== ACCENT-PALETTE SCENE ====================

    private static SKColor[] ResolveAccents(IReadOnlyList<SKColor>? accents)
    {
        if (accents is { Count: > 0 })
        {
            var filtered = accents.Where(color => color.Alpha > 0).ToArray();
            if (filtered.Length > 0)
                return filtered;
        }
        return DefaultAccents.ToArray();
    }

    private static void DrawSkyAccents(SKCanvas canvas, int width, int height, SKColor[] accents)
    {
        using var paint = new SKPaint { IsAntialias = true, IsDither = true };
        var top = Mix(new SKColor(18, 19, 24), accents[0], 0.06f);
        var middle = Mix(new SKColor(13, 14, 18), accents[accents.Length / 2], 0.05f);
        var bottom = Mix(new SKColor(7, 8, 10), accents[^1], 0.03f);
        paint.Shader = SKShader.CreateLinearGradient(
            new SKPoint(0, 0), new SKPoint(0, height),
            [top, middle, bottom],
            [0f, 0.45f, 1f],
            SKShaderTileMode.Clamp);
        canvas.DrawRect(0, 0, width, height, paint);
    }

    private static SKColor Mix(SKColor from, SKColor to, float amount)
    {
        byte Blend(byte a, byte b) => (byte)Math.Clamp(MathF.Round(a + (b - a) * amount), 0f, 255f);
        return new SKColor(Blend(from.Red, to.Red), Blend(from.Green, to.Green), Blend(from.Blue, to.Blue), 255);
    }

    private static SKColor Lighten(SKColor color, float amount) =>
        Mix(color, new SKColor(255, 255, 255), amount);

    private const int BulbsAll = 0, BulbsNone = 1, BulbsEven = 2, BulbsOdd = 3;

    private readonly record struct Garland(
        float StartX, float StartY, float EndX, float EndY, float SagX, float SagY);

    private static Garland[] BuildGarlands(int width, int height)
    {
        if (width >= height)
        {
            return
            [
                new(-0.03f * width, 0.09f * height, 1.03f * width, 0.28f * height, 0f, 0.085f * height),
                new(-0.03f * width, 0.30f * height, 1.03f * width, 0.06f * height, 0f, 0.075f * height),
            ];
        }

        return
        [
            new(0.02f * width, -0.03f * height, 0.10f * width, 0.82f * height, 0.10f * width, 0f),
            new(0.98f * width, -0.03f * height, 0.90f * width, 0.82f * height, -0.10f * width, 0f),
        ];
    }

    private static SKPoint GarlandPoint(Garland garland, float u) => new(
        garland.StartX + (garland.EndX - garland.StartX) * u + garland.SagX * 4f * u * (1f - u),
        garland.StartY + (garland.EndY - garland.StartY) * u + garland.SagY * 4f * u * (1f - u));

    private static void DrawFairyLightsAccents(SKCanvas canvas, int width, int height, float t, bool animated,
        SKColor[] accents, int bulbs = BulbsAll, bool wire = true)
    {
        var unit = MathF.Min(width, height);
        var garlands = BuildGarlands(width, height);

        using var wirePaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = MathF.Max(1f, unit * 0.0018f),
            Color = new SKColor(60, 52, 36, 150),
        };
        using var glow = new SKPaint { IsAntialias = true };
        using var bulb = new SKPaint { IsAntialias = true };
        using var glowBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, MathF.Max(1f, unit * 0.014f));
        glow.MaskFilter = glowBlur;

        var bulbRadius = MathF.Max(1.5f, unit * 0.0065f);
        var spacing = MathF.Max(1f, unit * 0.083f);

        var stringIndex = 0;
        foreach (var garland in garlands)
        {
            if (wire)
            {
                using var builder = new SKPathBuilder();
                const int Segments = 72;
                for (var s = 0; s <= Segments; s++)
                {
                    var point = GarlandPoint(garland, s / (float)Segments);
                    if (s == 0) builder.MoveTo(point); else builder.LineTo(point);
                }
                using var path = builder.Detach();
                canvas.DrawPath(path, wirePaint);
            }

            var dx = garland.EndX - garland.StartX;
            var dy = garland.EndY - garland.StartY;
            var sag = MathF.Max(MathF.Abs(garland.SagX), MathF.Abs(garland.SagY));
            var length = MathF.Sqrt(dx * dx + dy * dy) + sag * 2.2f;
            var bulbCount = Math.Clamp((int)MathF.Round(length / spacing), 6, 30);

            for (var b = 1; b < bulbCount; b++)
            {
                if (bulbs == BulbsNone || (bulbs == BulbsEven && b % 2 != 0) || (bulbs == BulbsOdd && b % 2 == 0))
                    continue;

                var u = b / (float)bulbCount;
                var p = GarlandPoint(garland, u);
                var twinkle = animated
                    ? 0.86f + 0.14f * MathF.Sin(t * 1.15f + b * 0.83f + stringIndex * 1.7f)
                    : 1f;

                var color = accents[(b + stringIndex) % accents.Length];
                var r = bulbRadius * (0.92f + 0.08f * (b % 3));

                glow.Color = color.WithAlpha((byte)(135 * twinkle));
                canvas.DrawCircle(p.X, p.Y + r * 0.6f, r * 3.1f, glow);
                bulb.Color = Lighten(color, 0.32f).WithAlpha((byte)(235 * twinkle));
                canvas.DrawCircle(p.X, p.Y + r * 0.6f, r, bulb);
            }
            stringIndex++;
        }
    }

    private static void DrawVignetteAccents(SKCanvas canvas, int width, int height)
    {
        var size = MathF.Max(width, height);
        using var paint = new SKPaint { IsAntialias = true, IsDither = true };
        paint.Shader = SKShader.CreateRadialGradient(
            new SKPoint(width * 0.5f, height * 0.5f), size * 0.75f,
            [SKColors.Transparent, new SKColor(0, 0, 0, 150)],
            [0.55f, 1f],
            SKShaderTileMode.Clamp);
        canvas.DrawRect(0, 0, width, height, paint);
    }
}
