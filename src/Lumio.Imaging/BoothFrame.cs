namespace Lumio.Imaging;

/// <summary>
/// A transparent PNG frame placed on top of the photos. Each frame stores its own photo zones
/// (positions and sizes in frame pixels) so the visual settings are restored when it is selected again.
/// </summary>
public sealed class BoothFrame
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Frame";

    /// <summary>Path of the imported transparent PNG.</summary>
    public string ImagePath { get; set; } = string.Empty;

    /// <summary>Canvas width in pixels (matches the PNG width).</summary>
    public int Width { get; set; } = 1800;

    /// <summary>Canvas height in pixels (matches the PNG height).</summary>
    public int Height { get; set; } = 1200;

    public List<TemplateSlot> Slots { get; set; } = [];

    /// <summary>Number of different photos the frame needs (repeated slot indices reuse the same photo).</summary>
    public int RequiredPhotosCount => Slots.Count == 0 ? 1 : Math.Max(1, Slots.Max(slot => slot.Index) + 1);

    public BoothFrame Clone()
    {
        return new BoothFrame
        {
            Id = Id,
            Name = Name,
            ImagePath = ImagePath,
            Width = Width,
            Height = Height,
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
