using SkiaSharp;

namespace Lumio.Imaging;

public sealed class CollageRenderer
{
    public byte[] Render(
        BoothTemplate template,
        IReadOnlyList<byte[]> photoJpegs,
        Dictionary<string, string>? textVariables = null,
        int jpegQuality = 98,
        bool embedLogo = true,
        string logoPosition = "BottomRight",
        bool embedEventText = true,
        float renderScale = 1.0f,
        BoothFrame? frame = null,
        string? logoImagePath = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(photoJpegs);

        var scale = renderScale > 0.01f ? renderScale : 1.0f;
        var targetWidth = (int)MathF.Round(template.Width * scale);
        var targetHeight = (int)MathF.Round(template.Height * scale);

        var info = new SKImageInfo(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;

        if (Math.Abs(scale - 1.0f) > 0.001f)
        {
            canvas.Scale(scale, scale);
        }

        // 1. Draw Background Color
        var bgColor = SKColor.TryParse(template.BackgroundColorHex, out var parsedBg) ? parsedBg : SKColors.White;
        canvas.Clear(bgColor);

        // A transparent PNG frame defines its own photo zones. Map them uniformly onto the template canvas
        // so neither the frame nor the photos are stretched or distorted.
        var frameScale = 1f;
        var frameOffsetX = 0f;
        var frameOffsetY = 0f;
        IReadOnlyList<TemplateSlot> photoSlots = template.Slots;
        if (frame is not null && frame.Width > 0 && frame.Height > 0)
        {
            frameScale = Math.Min(template.Width / (float)frame.Width, template.Height / (float)frame.Height);
            var drawnWidth = frame.Width * frameScale;
            var drawnHeight = frame.Height * frameScale;
            frameOffsetX = (template.Width - drawnWidth) / 2f;
            frameOffsetY = (template.Height - drawnHeight) / 2f;

            if (frame.Slots.Count > 0)
                photoSlots = frame.Slots.Select(slot => TransformSlot(slot, frameScale, frameOffsetX, frameOffsetY)).ToList();
        }

        // 2. Draw Photos in Slots (behind the frame PNG, visible through its transparent cut-outs)
        var slotCount = photoSlots.Count;
        for (var i = 0; i < slotCount; i++)
        {
            var slot = photoSlots[i];
            var photoIndex = slot.Index >= 0 ? slot.Index : i;
            if (frame is { IsStrip: true })
                photoIndex %= frame.RequiredPhotosCount;
            var photoData = photoIndex < photoJpegs.Count ? photoJpegs[photoIndex] : (photoJpegs.Count > 0 ? photoJpegs[0] : null);
            if (photoData is null) continue;

            // SKBitmap.Decode(byte[]) throws a cryptic ArgumentNullException for unreadable data (e.g. RAW files)
            using var codec = SKCodec.Create(new MemoryStream(photoData))
                ?? throw new InvalidOperationException(Lumio.Core.Localization.L.T("Error.NotJpeg"));
            using var photoBitmap = SKBitmap.Decode(codec);
            if (photoBitmap is null) continue;

            DrawPhotoInSlot(canvas, photoBitmap, slot);
        }

        // 3. Draw the transparent PNG frame on top of the photos
        if (frame is not null && !string.IsNullOrWhiteSpace(frame.ImagePath) && File.Exists(frame.ImagePath))
        {
            using var frameBitmap = SKBitmap.Decode(frame.ImagePath);
            if (frameBitmap != null)
            {
                var destRect = new SKRect(
                    frameOffsetX,
                    frameOffsetY,
                    frameOffsetX + frame.Width * frameScale,
                    frameOffsetY + frame.Height * frameScale);
                canvas.DrawBitmap(frameBitmap, destRect, new SKSamplingOptions(SKFilterMode.Linear), null);
            }
        }

        // 3b. Subtle cutting guide between identical strips (e.g. double strip)
        float? cutLineX = template.CutLineX;
        if (frame is { IsStrip: true } && frame.Width > 0)
            cutLineX = frameOffsetX + (frame.CutLineX ?? frame.Width / 2f) * frameScale;
        if (cutLineX is { } cutX && cutX > 0 && cutX < template.Width)
        {
            using var dash = SKPathEffect.CreateDash([12f, 12f], 0f);
            using var cutPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 2f,
                Color = new SKColor(130, 130, 130, 150),
                PathEffect = dash
            };
            canvas.DrawLine(cutX, 0, cutX, template.Height, cutPaint);
        }

        // 4. Draw Dynamic Text Elements
        if (embedEventText)
        {
            foreach (var textItem in template.Texts)
            {
                // When a PNG frame is defined, the frame itself provides the decoration:
                // do not add the event name on top of it.
                if (frame is not null
                    && textItem.Text.Contains("{EventName}", StringComparison.OrdinalIgnoreCase))
                    continue;

                var rawText = textItem.Text;
                if (textVariables != null)
                {
                    foreach (var (k, v) in textVariables)
                    {
                        rawText = rawText.Replace($"{{{k}}}", v, StringComparison.OrdinalIgnoreCase);
                    }
                }

                if (string.IsNullOrWhiteSpace(rawText))
                    continue;

                var textColor = SKColor.TryParse(textItem.ColorHex, out var parsedColor) ? parsedColor : SKColors.White;
                using var textPaint = new SKPaint
                {
                    IsAntialias = true,
                    Color = textColor
                };

                var textAlign = textItem.Alignment.ToLowerInvariant() switch
                {
                    "left" => SKTextAlign.Left,
                    "right" => SKTextAlign.Right,
                    _ => SKTextAlign.Center
                };

                using var typeface = SKTypeface.FromFamilyName(textItem.FontName, textItem.Bold ? SKFontStyle.Bold : SKFontStyle.Normal);
                using var font = new SKFont(typeface, textItem.FontSize);

                canvas.DrawText(rawText, textItem.X, textItem.Y, textAlign, font, textPaint);
            }
        }

        // 5. Draw the admin's own logo in the selected corner (no Lumio branding is added)
        if (embedLogo
            && !string.Equals(logoPosition, "None", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(logoImagePath)
            && File.Exists(logoImagePath))
        {
            try
            {
                using var logo = SKBitmap.Decode(logoImagePath);
                if (logo is { Width: > 0, Height: > 0 })
                {
                    var maxLogoHeight = Math.Max(70f, template.Height * 0.08f);
                    var maxLogoWidth = Math.Max(120f, template.Width * 0.25f);
                    var logoScale = Math.Min(maxLogoHeight / logo.Height, maxLogoWidth / logo.Width);
                    var logoWidth = logo.Width * logoScale;
                    var logoHeight = logo.Height * logoScale;
                    var margin = 36f;
                    var position = logoPosition.ToLowerInvariant();
                    var destX = position switch
                    {
                        "bottomleft" or "topleft" => margin,
                        _ => template.Width - logoWidth - margin,
                    };
                    var destY = position switch
                    {
                        "topleft" or "topright" => margin,
                        _ => template.Height - logoHeight - margin,
                    };

                    var logoRect = new SKRect(destX, destY, destX + logoWidth, destY + logoHeight);
                    canvas.DrawBitmap(logo, logoRect, new SKSamplingOptions(SKFilterMode.Linear), null);
                }
            }
            catch
            {
                // An unreadable custom logo must not prevent the photo from being saved.
            }
        }

        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, jpegQuality);
        return encoded.ToArray();
    }

    private static TemplateSlot TransformSlot(TemplateSlot slot, float scale, float offsetX, float offsetY)
    {
        return new TemplateSlot
        {
            Index = slot.Index,
            X = offsetX + slot.X * scale,
            Y = offsetY + slot.Y * scale,
            Width = slot.Width * scale,
            Height = slot.Height * scale,
            CornerRadius = slot.CornerRadius * scale,
            RotationDegrees = slot.RotationDegrees,
            BorderWidth = slot.BorderWidth * scale,
            BorderColorHex = slot.BorderColorHex,
        };
    }

    private static void DrawPhotoInSlot(SKCanvas canvas, SKBitmap photo, TemplateSlot slot)
    {
        canvas.Save();

        var slotRect = new SKRect(slot.X, slot.Y, slot.X + slot.Width, slot.Y + slot.Height);

        if (slot.RotationDegrees != 0)
        {
            canvas.RotateDegrees(slot.RotationDegrees, slotRect.MidX, slotRect.MidY);
        }

        // Rounded corners clip
        if (slot.CornerRadius > 0)
        {
            using var clipPath = new SKPath();
            clipPath.AddRoundRect(new SKRoundRect(slotRect, slot.CornerRadius, slot.CornerRadius));
            canvas.ClipPath(clipPath, antialias: true);
        }
        else
        {
            canvas.ClipRect(slotRect, antialias: true);
        }

        // Aspect Fill calculation: crop source to match slot aspect ratio
        var slotAspect = slot.Width / slot.Height;
        var photoAspect = (float)photo.Width / photo.Height;

        SKRect sourceRect;
        if (photoAspect > slotAspect)
        {
            // Photo is wider than slot: crop left & right
            var targetWidth = photo.Height * slotAspect;
            var left = (photo.Width - targetWidth) / 2f;
            sourceRect = new SKRect(left, 0, left + targetWidth, photo.Height);
        }
        else
        {
            // Photo is taller than slot: crop top & bottom
            var targetHeight = photo.Width / slotAspect;
            var top = (photo.Height - targetHeight) / 2f;
            sourceRect = new SKRect(0, top, photo.Width, top + targetHeight);
        }

        using var photoImage = SKImage.FromBitmap(photo);
        using var photoPaint = new SKPaint
        {
            IsAntialias = true,
            IsDither = true,
        };
        canvas.DrawImage(photoImage, sourceRect, slotRect, new SKSamplingOptions(SKCubicResampler.Mitchell), photoPaint);

        // Optional Border
        if (slot.BorderWidth > 0)
        {
            var borderColor = SKColor.TryParse(slot.BorderColorHex, out var parsedBorder) ? parsedBorder : SKColors.White;
            using var borderPaint = new SKPaint
            {
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = slot.BorderWidth,
                Color = borderColor
            };

            if (slot.CornerRadius > 0)
                canvas.DrawRoundRect(new SKRoundRect(slotRect, slot.CornerRadius, slot.CornerRadius), borderPaint);
            else
                canvas.DrawRect(slotRect, borderPaint);
        }

        canvas.Restore();
    }
}
