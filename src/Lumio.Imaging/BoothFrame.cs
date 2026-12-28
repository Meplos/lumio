using System.Text.Json.Serialization;

namespace Lumio.Imaging;

/// <summary>Classic frames decorate classic photos; strip frames decorate the double-strip print.</summary>
public enum FrameCategory
{
    Classic,
    Strip,
}

/// <summary>
/// A transparent PNG frame placed on top of the photos. Each frame stores its own photo zones
/// (positions and sizes in frame pixels) so the visual settings are restored when it is selected again.
/// </summary>
public sealed class BoothFrame
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Frame";

    /// <summary>Classic photo frame or double-strip ("bandelette") frame.</summary>
    public FrameCategory Category { get; set; } = FrameCategory.Classic;

    [JsonIgnore]
    public bool IsStrip => Category == FrameCategory.Strip;

    /// <summary>Path of the imported transparent PNG.</summary>
    public string ImagePath { get; set; } = string.Empty;

    /// <summary>Canvas width in pixels (matches the PNG width).</summary>
    public int Width { get; set; } = 1800;

    /// <summary>Canvas height in pixels (matches the PNG height).</summary>
    public int Height { get; set; } = 1200;

    /// <summary>Optional vertical cut guide for double-strip frames, in frame pixels.</summary>
    public float? CutLineX { get; set; }

    public List<TemplateSlot> Slots { get; set; } = [];

    /// <summary>Number of different photos the frame needs (repeated slot indices reuse the same photo).</summary>
    public int RequiredPhotosCount => IsStrip
        ? 4
        : (Slots.Count == 0 ? 1 : Math.Max(1, Slots.Max(slot => slot.Index) + 1));

    /// <summary>
    /// Shared slider values of a strip frame: left/top of the group and the common zone width/height.
    /// </summary>
    public (float X, float Y, float Width, float Height) GetSharedZone()
    {
        var slots = Slots ?? [];
        if (slots.Count == 0)
            return (0, 0, Width, Height);

        return (
            slots.Min(slot => slot.X),
            slots.Min(slot => slot.Y),
            slots.Average(slot => slot.Width),
            slots.Average(slot => slot.Height));
    }

    /// <summary>
    /// Moves all strip openings together and gives them the same width/height. Their relative spacing is
    /// kept, so the four openings stay aligned and identical.
    /// </summary>
    public void ApplySharedZone(float x, float y, float width, float height)
    {
        var slots = Slots ?? [];
        if (slots.Count == 0)
            return;

        var current = GetSharedZone();
        var dx = x - current.X;
        var dy = y - current.Y;
        foreach (var slot in slots)
        {
            slot.X += dx;
            slot.Y += dy;
            slot.Width = Math.Max(1f, width);
            slot.Height = Math.Max(1f, height);
        }
    }

    public BoothFrame Clone()
    {
        return new BoothFrame
        {
            Id = Id,
            Name = Name,
            Category = Category,
            ImagePath = ImagePath,
            Width = Width,
            Height = Height,
            CutLineX = CutLineX,
            Slots = (Slots ?? []).Select(slot => new TemplateSlot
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
            }).ToList(),
        };
    }
}
