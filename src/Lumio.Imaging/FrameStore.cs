using System.Text.Json;
using System.Text.Json.Serialization;
using SkiaSharp;

namespace Lumio.Imaging;

/// <summary>
/// Saves transparent PNG frames together with their photo zone settings as one JSON model per frame.
/// </summary>
public sealed class FrameStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _framesDirectory;

    public FrameStore(string? customDirectory = null)
    {
        _framesDirectory = customDirectory
            ?? Lumio.Core.Storage.LumioDataFolder.Resolve(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Lumio",
                "Frames");
    }

    public string FramesDirectory => _framesDirectory;

    public string AssetsDirectory => Path.Combine(_framesDirectory, "Assets");

    /// <summary>
    /// Copies a PNG chosen by the admin into the frames folder, detects the transparent photo windows and
    /// saves the new frame model including its initial photo zones.
    /// </summary>
    public BoothFrame ImportPng(string sourcePath, string? name = null, FrameCategory? category = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new FileNotFoundException("PNG file not found.", sourcePath);
        if (!string.Equals(Path.GetExtension(sourcePath), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only PNG files are supported.");

        using var stream = File.OpenRead(sourcePath);
        return ImportPng(stream, Path.GetFileName(sourcePath), name ?? Path.GetFileNameWithoutExtension(sourcePath), category);
    }

    /// <summary>
    /// Imports a PNG frame from any stream (needed on Android/iOS where the file picker returns a
    /// content stream rather than a filesystem path).
    /// </summary>
    public BoothFrame ImportPng(Stream pngStream, string sourceFileName, string? name = null, FrameCategory? category = null)
    {
        ArgumentNullException.ThrowIfNull(pngStream);

        var fileName = Path.GetFileName(sourceFileName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(fileName)
            || !string.Equals(Path.GetExtension(fileName), ".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only PNG files are supported.");

        using var memory = new MemoryStream();
        pngStream.CopyTo(memory);
        var pngBytes = memory.ToArray();

        using var decodeStream = new MemoryStream(pngBytes, writable: false);
        using var bitmap = SKBitmap.Decode(decodeStream)
            ?? throw new InvalidDataException("The image is not a readable PNG.");

        Directory.CreateDirectory(AssetsDirectory);
        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var safeName = new string(baseName
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        if (safeName.Length == 0)
            safeName = "frame";

        var target = Path.Combine(AssetsDirectory, $"{safeName}-{Guid.NewGuid():N}.png");
        using (var output = File.Create(target))
        {
            output.Write(pngBytes);
        }

        var slots = DetectPhotoSlots(bitmap);
        var resolvedCategory = category ?? DetectFrameCategory(slots);
        if (resolvedCategory == FrameCategory.Strip)
            slots = PrepareStripSlots(slots);

        var frame = new BoothFrame
        {
            Name = string.IsNullOrWhiteSpace(name) ? baseName : name.Trim(),
            Category = resolvedCategory,
            ImagePath = target,
            Width = bitmap.Width,
            Height = bitmap.Height,
            CutLineX = resolvedCategory == FrameCategory.Strip ? bitmap.Width / 2f : null,
            Slots = slots,
        };

        Save(frame);
        return frame;
    }

    /// <summary>
    /// Detects whether four (or two identical sets of four) openings form a strip layout:
    /// identical openings aligned in a single column or row.
    /// </summary>
    public static FrameCategory DetectFrameCategory(IReadOnlyList<TemplateSlot> slots)
    {
        if (slots.Count == 4)
        {
            var first = slots[0];
            var sameSize = slots.All(slot => Math.Abs(slot.Width - first.Width) <= 4
                                             && Math.Abs(slot.Height - first.Height) <= 4);
            static int CountGroups(IEnumerable<float> values)
            {
                var sorted = values.OrderBy(value => value).ToList();
                var groups = 0;
                float? last = null;
                foreach (var value in sorted)
                {
                    if (last is null || value - last.Value > 4f)
                    {
                        groups++;
                        last = value;
                    }
                }
                return groups;
            }

            var columns = CountGroups(slots.Select(slot => slot.X));
            var rows = CountGroups(slots.Select(slot => slot.Y));
            // Vertical strip (4 rows x 1 column), horizontal strip (1 row x 4 columns) or a 2x2 double strip.
            if (sameSize && ((columns == 1 && rows == 4) || (rows == 1 && columns == 4) || (columns == 2 && rows == 2)))
                return FrameCategory.Strip;
        }
        else if (slots.Count == 8)
        {
            // Double strip: two columns of four identical openings.
            var ordered = slots.OrderBy(slot => slot.X).ThenBy(slot => slot.Y).ToList();
            var left = ordered.Take(4).ToList();
            var right = ordered.Skip(4).Take(4).ToList();
            static bool IsAlignedColumn(List<TemplateSlot> column)
            {
                if (column.Count != 4)
                    return false;
                var first = column[0];
                return column.All(slot => Math.Abs(slot.X - first.X) <= 2
                                          && Math.Abs(slot.Width - first.Width) <= 2
                                          && Math.Abs(slot.Height - first.Height) <= 2)
                       && column.Select(slot => Math.Round(slot.Y / 2f)).Distinct().Count() == 4;
            }

            if (IsAlignedColumn(left) && IsAlignedColumn(right)
                && left.Zip(right).All(pair => Math.Abs(pair.First.Y - pair.Second.Y) <= 2
                                               && Math.Abs(pair.First.Width - pair.Second.Width) <= 2
                                               && Math.Abs(pair.First.Height - pair.Second.Height) <= 2))
                return FrameCategory.Strip;
        }

        return FrameCategory.Classic;
    }

    /// <summary>
    /// Orders strip openings (top to bottom per strip) and assigns the four photo indices to every strip,
    /// so the second identical strip reuses the same four photos.
    /// </summary>
    public static List<TemplateSlot> PrepareStripSlots(IReadOnlyList<TemplateSlot> slots)
    {
        var ordered = slots
            .OrderBy(slot => slot.X)
            .ThenBy(slot => slot.Y)
            .ToList();
        for (var i = 0; i < ordered.Count; i++)
            ordered[i].Index = i % 4;
        return ordered;
    }

    private static List<TemplateSlot> DetectPhotoSlots(SKBitmap bitmap, int alphaThreshold, bool relaxedPass)
    {
        const int maxWorkingPixels = 4_000_000;

        var width = bitmap.Width;
        var height = bitmap.Height;
        if (width <= 0 || height <= 0)
            return [];

        // Work at full resolution whenever possible so thin opaque separators between windows are preserved.
        var step = 1;
        while (((long)((width + step - 1) / step) * ((height + step - 1) / step)) > maxWorkingPixels)
            step++;

        var gridWidth = Math.Max(1, (width + step - 1) / step);
        var gridHeight = Math.Max(1, (height + step - 1) / step);
        var pixels = bitmap.Pixels;
        var transparent = new bool[gridWidth * gridHeight];

        if (step == 1)
        {
            for (var i = 0; i < pixels.Length && i < transparent.Length; i++)
                transparent[i] = pixels[i].Alpha < alphaThreshold;
        }
        else
        {
            for (var gy = 0; gy < gridHeight; gy++)
            {
                var y0 = gy * step;
                var y1 = Math.Min(height, y0 + step);
                for (var gx = 0; gx < gridWidth; gx++)
                {
                    var x0 = gx * step;
                    var x1 = Math.Min(width, x0 + step);
                    var total = (x1 - x0) * (y1 - y0);
                    var clear = 0;
                    for (var y = y0; y < y1; y++)
                    {
                        var row = y * width;
                        for (var x = x0; x < x1; x++)
                        {
                            if (pixels[row + x].Alpha < alphaThreshold)
                                clear++;
                        }
                    }
                    // A cell counts as transparent only when it is mostly transparent; this keeps thin
                    // opaque dividers between two photo windows intact.
                    transparent[gy * gridWidth + gx] = clear * 4 >= total * 3;
                }
            }
        }

        var visited = new bool[transparent.Length];
        var stack = new int[transparent.Length];
        var regions = new List<DetectedRegion>();
        var totalGridArea = (double)gridWidth * gridHeight;

        for (var start = 0; start < transparent.Length; start++)
        {
            if (!transparent[start] || visited[start])
                continue;

            var top = 0;
            stack[top++] = start;
            visited[start] = true;

            var minX = gridWidth;
            var minY = gridHeight;
            var maxX = -1;
            var maxY = -1;
            var area = 0;
            var touchesLeft = false;
            var touchesRight = false;
            var touchesTop = false;
            var touchesBottom = false;

            while (top > 0)
            {
                var index = stack[--top];
                var x = index % gridWidth;
                var y = index / gridWidth;
                area++;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
                if (x == 0) touchesLeft = true;
                if (x == gridWidth - 1) touchesRight = true;
                if (y == 0) touchesTop = true;
                if (y == gridHeight - 1) touchesBottom = true;

                void Push(int nx, int ny)
                {
                    if (nx < 0 || ny < 0 || nx >= gridWidth || ny >= gridHeight)
                        return;
                    var next = ny * gridWidth + nx;
                    if (!transparent[next] || visited[next])
                        return;
                    visited[next] = true;
                    stack[top++] = next;
                }

                Push(x - 1, y);
                Push(x + 1, y);
                Push(x, y - 1);
                Push(x, y + 1);
            }

            var boxWidth = maxX - minX + 1;
            var boxHeight = maxY - minY + 1;
            var touchesBorder = touchesLeft || touchesRight || touchesTop || touchesBottom;
            var borderTouches = (touchesLeft ? 1 : 0) + (touchesRight ? 1 : 0) + (touchesTop ? 1 : 0) + (touchesBottom ? 1 : 0);

            regions.Add(new DetectedRegion(
                MinX: minX,
                MinY: minY,
                MaxX: maxX,
                MaxY: maxY,
                Area: area,
                TouchesBorder: touchesBorder,
                BorderTouches: borderTouches,
                FillRatio: (double)area / (boxWidth * boxHeight),
                RealX: Math.Clamp(minX * step, 0, width),
                RealY: Math.Clamp(minY * step, 0, height),
                RealWidth: Math.Clamp((maxX + 1) * step, 0, width) - Math.Clamp(minX * step, 0, width),
                RealHeight: Math.Clamp((maxY + 1) * step, 0, height) - Math.Clamp(minY * step, 0, height)));
        }

        var minSide = Math.Max(16f, Math.Min(width, height) * 0.04f);
        var minArea = Math.Max(256.0, totalGridArea * 0.002);

        bool IsSignificant(DetectedRegion region) =>
            region.Area >= minArea && region.RealWidth >= minSide && region.RealHeight >= minSide;

        // On the relaxed pass only accept tightly filled enclosed rectangles: this picks up photo
        // windows whose transparency is slightly reduced (e.g. 50 % alpha) without mistaking soft
        // drop shadows or outer transparent margins for photo zones.
        var interior = regions
            .Where(region => !region.TouchesBorder
                             && IsSignificant(region)
                             && (!relaxedPass || region.FillRatio >= 0.9))
            .ToList();

        // A transparent opening that touches the image edge can be a legitimate full-bleed photo window
        // (e.g. a frame with top and bottom banners). Outer transparent margins, on the other hand, are
        // rings with a low fill ratio, so rectangular components are kept. When there are already interior
        // windows, do not pick up a full-width outer strip touching three or four edges.
        var borderCandidates = relaxedPass
            ? new List<DetectedRegion>()
            : regions
                .Where(region => region.TouchesBorder
                                 && IsSignificant(region)
                                 && region.FillRatio >= 0.9
                                 && (interior.Count == 0 || region.BorderTouches <= 2))
                .ToList();

        var chosen = regions.Count == 0
            ? []
            : interior.Concat(borderCandidates)
                .OrderBy(region => region.RealY)
                .ThenBy(region => region.RealX)
                .ToList();

        var slots = new List<TemplateSlot>();
        foreach (var region in chosen)
        {
            if (region.RealWidth < 1 || region.RealHeight < 1)
                continue;
            slots.Add(new TemplateSlot
            {
                Index = slots.Count,
                X = region.RealX,
                Y = region.RealY,
                Width = region.RealWidth,
                Height = region.RealHeight,
            });
        }

        return slots;
    }

    /// <summary>
    /// Finds the transparent cut-outs inside the PNG and turns each of them into a photo zone.
    /// Handles both enclosed windows in an opaque frame and full-bleed openings that touch the image edge,
    /// ignores outer transparent margins and tiny decorative holes, and falls back to the whole canvas.
    /// </summary>
    public static List<TemplateSlot> DetectPhotoSlots(SKBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.Width <= 0 || bitmap.Height <= 0)
            return [];

        // Normal case: fully transparent cut-outs (most PNG frames).
        var slots = DetectPhotoSlots(bitmap, alphaThreshold: 24, relaxedPass: false);
        if (slots.Count > 0)
            return slots;

        // Robustness for frames built with semi-transparent photo windows.
        slots = DetectPhotoSlots(bitmap, alphaThreshold: 192, relaxedPass: true);
        if (slots.Count > 0)
            return slots;

        // Fully opaque image: use the whole canvas so photos are still visible.
        return
        [
            new TemplateSlot
            {
                Index = 0,
                X = 0,
                Y = 0,
                Width = bitmap.Width,
                Height = bitmap.Height,
            }
        ];
    }

    /// <summary>Re-detects the photo zones of an imported frame PNG file.</summary>
    public static List<TemplateSlot> DetectPhotoSlotsFromFile(string pngPath)
    {
        if (string.IsNullOrWhiteSpace(pngPath) || !File.Exists(pngPath))
            throw new FileNotFoundException("PNG file not found.", pngPath);

        using var bitmap = SKBitmap.Decode(pngPath)
            ?? throw new InvalidDataException("The image is not a readable PNG.");
        return DetectPhotoSlots(bitmap);
    }

    private readonly record struct DetectedRegion(
        int MinX,
        int MinY,
        int MaxX,
        int MaxY,
        int Area,
        bool TouchesBorder,
        int BorderTouches,
        double FillRatio,
        float RealX,
        float RealY,
        float RealWidth,
        float RealHeight);

    public IReadOnlyList<BoothFrame> GetAllFrames()
    {
        Directory.CreateDirectory(_framesDirectory);
        var list = new List<BoothFrame>();

        foreach (var file in Directory.EnumerateFiles(_framesDirectory, "*.json"))
        {
            try
            {
                var frame = JsonSerializer.Deserialize<BoothFrame>(File.ReadAllText(file), JsonOptions);
                if (frame is not null)
                {
                    frame.Slots ??= [];
                    list.Add(frame);
                }
            }
            catch
            {
                // Skip invalid frame file
            }
        }

        return list.OrderBy(frame => frame.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public BoothFrame? GetById(string? id, FrameCategory? category = null)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        return GetAllFrames().FirstOrDefault(frame =>
            string.Equals(frame.Id, id, StringComparison.OrdinalIgnoreCase)
            && (category is null || frame.Category == category.Value));
    }

    /// <summary>
    /// Picks a random saved frame. When possible the frame in <paramref name="avoidId"/> is skipped
    /// so two consecutive photos don't get the same frame.
    /// </summary>
    public BoothFrame? GetRandomFrame(string? avoidId = null, Random? random = null, FrameCategory? category = null)
    {
        var frames = GetAllFrames()
            .Where(frame => category is null || frame.Category == category.Value)
            .ToList();
        if (frames.Count == 0)
            return null;
        if (frames.Count == 1)
            return frames[0];

        var candidates = string.IsNullOrWhiteSpace(avoidId)
            ? frames
            : frames.Where(frame => !string.Equals(frame.Id, avoidId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0)
            candidates = frames;

        return candidates[(random ?? Random.Shared).Next(candidates.Count)];
    }

    public void Save(BoothFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        Directory.CreateDirectory(_framesDirectory);

        var file = Path.Combine(_framesDirectory, $"{frame.Id}.json");
        var json = JsonSerializer.Serialize(frame, JsonOptions);
        File.WriteAllText(file, json);
    }

    public void Delete(string id)
    {
        var file = Path.Combine(_framesDirectory, $"{id}.json");
        BoothFrame? existing = null;
        if (File.Exists(file))
        {
            try { existing = JsonSerializer.Deserialize<BoothFrame>(File.ReadAllText(file), JsonOptions); }
            catch { }
            File.Delete(file);
        }

        if (existing is not null && !string.IsNullOrWhiteSpace(existing.ImagePath))
        {
            try
            {
                var asset = Path.GetFullPath(existing.ImagePath);
                var assetsRoot = Path.GetFullPath(AssetsDirectory);
                if (asset.StartsWith(assetsRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    && File.Exists(asset))
                    File.Delete(asset);
            }
            catch { }
        }
    }
}
