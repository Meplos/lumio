namespace Lumio.Imaging;

public static class BuiltInTemplates
{
    /// <summary>Name of a built-in layout in the current language, or null for user templates.</summary>
    public static string? LocalizedName(string? id) => id switch
    {
        "single-10x15" => Lumio.Core.Localization.L.T("Template.Postcard"),
        "single-10x15-portrait" => Lumio.Core.Localization.L.T("Template.Portrait"),
        "quad-10x15" => Lumio.Core.Localization.L.T("Template.Collage"),
        "double-strip-10x15" => Lumio.Core.Localization.L.T("Template.Strip"),
        _ => null,
    };

    /// <summary>10x15 cm (1800x1200 px @ 300 DPI) Postkarte mit 1 großen Foto und elegantem Branding unten.</summary>
    public static BoothTemplate CreateSinglePhotoPostcard()
    {
        return new BoothTemplate
        {
            Id = "single-10x15",
            Name = Lumio.Core.Localization.L.T("Template.Postcard"),
            Width = 1800,
            Height = 1200,
            BackgroundColorHex = "#0A0A0A",
            Slots =
            [
                new TemplateSlot
                {
                    Index = 0,
                    X = 60,
                    Y = 60,
                    Width = 1680,
                    Height = 980,
                    CornerRadius = 18,
                    BorderWidth = 2,
                    BorderColorHex = "#33FFFFFF"
                }
            ],
            Texts =
            [
                new TemplateText
                {
                    Text = "{EventName}",
                    X = 900,
                    Y = 1110,
                    FontSize = 40,
                    ColorHex = "#FFFFFF",
                    Bold = true,
                    Alignment = "Center"
                },
                new TemplateText
                {
                    Text = "{Date}",
                    X = 900,
                    Y = 1155,
                    FontSize = 24,
                    ColorHex = "#B8A878",
                    Bold = false,
                    Alignment = "Center"
                }
            ]
        };
    }

    /// <summary>Upright 10x15 cm card (1200x1800 px) for portrait photos, e.g. from a phone or tablet held upright.</summary>
    public static BoothTemplate CreateSinglePhotoPortrait()
    {
        return new BoothTemplate
        {
            Id = "single-10x15-portrait",
            Name = Lumio.Core.Localization.L.T("Template.Portrait"),
            Width = 1200,
            Height = 1800,
            BackgroundColorHex = "#0A0A0A",
            Slots =
            [
                new TemplateSlot
                {
                    Index = 0,
                    X = 60,
                    Y = 60,
                    Width = 1080,
                    Height = 1560,
                    CornerRadius = 18,
                    BorderWidth = 2,
                    BorderColorHex = "#33FFFFFF"
                }
            ],
            Texts =
            [
                new TemplateText
                {
                    Text = "{EventName}",
                    X = 600,
                    Y = 1700,
                    FontSize = 40,
                    ColorHex = "#FFFFFF",
                    Bold = true,
                    Alignment = "Center"
                },
                new TemplateText
                {
                    Text = "{Date}",
                    X = 600,
                    Y = 1745,
                    FontSize = 24,
                    ColorHex = "#B8A878",
                    Bold = false,
                    Alignment = "Center"
                }
            ]
        };
    }

    /// <summary>
    /// The single photo postcard in the photo's orientation: a portrait photo gets the upright card instead of
    /// being cut down to a landscape strip. Other templates are returned unchanged.
    /// </summary>
    public static BoothTemplate MatchPhotoOrientation(BoothTemplate template, byte[] firstPhoto)
    {
        if (template.Id != "single-10x15")
            return template;

        try
        {
            using var codec = SkiaSharp.SKCodec.Create(new SkiaSharp.SKMemoryStream(firstPhoto));
            var info = codec?.Info;
            if (info is { } size && size.Height > size.Width)
                return CreateSinglePhotoPortrait();
        }
        catch
        {
            // Unreadable header: keep the chosen template
        }
        return template;
    }

    /// <summary>10x15 cm Postkarte mit 4 Fotos im 2x2 Raster.</summary>
    public static BoothTemplate CreateQuadCollage()
    {
        return new BoothTemplate
        {
            Id = "quad-10x15",
            Name = Lumio.Core.Localization.L.T("Template.Collage"),
            Width = 1800,
            Height = 1200,
            BackgroundColorHex = "#0F0F1A",
            Slots =
            [
                new TemplateSlot { Index = 0, X = 60, Y = 60, Width = 810, Height = 480, CornerRadius = 16 },
                new TemplateSlot { Index = 1, X = 930, Y = 60, Width = 810, Height = 480, CornerRadius = 16 },
                new TemplateSlot { Index = 2, X = 60, Y = 580, Width = 810, Height = 480, CornerRadius = 16 },
                new TemplateSlot { Index = 3, X = 930, Y = 580, Width = 810, Height = 480, CornerRadius = 16 }
            ],
            Texts =
            [
                new TemplateText
                {
                    Text = "✦ {EventName} ✦",
                    X = 900,
                    Y = 1140,
                    FontSize = 32,
                    ColorHex = "#FFB23D",
                    Bold = true,
                    Alignment = "Center"
                }
            ]
        };
    }

    /// <summary>
    /// Canon Selphy 10x15 cm sheet (upright 1200x1800 px): two identical 5x15 cm strips side by side with the
    /// four session photos repeated on both halves and a central cutting gap / guide.
    /// </summary>
    public static BoothTemplate CreateDoubleStripForSelphy()
    {
        var slots = new List<TemplateSlot>();
        var texts = new List<TemplateText>();
        float[] photoTops = [60, 450, 840, 1230];
        foreach (var stripLeft in new[] { 40f, 640f })
        {
            var centerX = stripLeft + 260f;
            for (var i = 0; i < photoTops.Length; i++)
            {
                slots.Add(new TemplateSlot
                {
                    Index = i,
                    X = stripLeft,
                    Y = photoTops[i],
                    Width = 520,
                    Height = 360,
                    CornerRadius = 12
                });
            }
            texts.Add(new TemplateText { Text = "{EventName}", X = centerX, Y = 1695, FontSize = 38, ColorHex = "#222222", Bold = true, Alignment = "Center" });
            texts.Add(new TemplateText { Text = "{Date}", X = centerX, Y = 1745, FontSize = 24, ColorHex = "#666666", Bold = false, Alignment = "Center" });
        }

        return new BoothTemplate
        {
            Id = "double-strip-10x15",
            Name = Lumio.Core.Localization.L.T("Template.Strip"),
            Width = 1200,
            Height = 1800,
            BackgroundColorHex = "#FFFFFF",
            CutLineX = 600,
            Slots = slots,
            Texts = texts
        };
    }

    /// <summary>
    /// Built-in layout for a capture mode. The capture mode is authoritative: classic photo always uses a
    /// classic postcard layout and double strip always uses the four-photo strip sheet.
    /// </summary>
    public static BoothTemplate CreateForMode(Lumio.Core.Session.BoothMode mode) => mode switch
    {
        Lumio.Core.Session.BoothMode.CollageStrip => CreateDoubleStripForSelphy(),
        _ => CreateSinglePhotoPostcard(),
    };

    public static IReadOnlyList<BoothTemplate> GetAll() =>
    [
        CreateSinglePhotoPostcard(),
        CreateQuadCollage(),
        CreateDoubleStripForSelphy()
    ];
}
