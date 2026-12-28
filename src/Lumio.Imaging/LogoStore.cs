using SkiaSharp;

namespace Lumio.Imaging;

/// <summary>
/// Stores the logo the admin imported for the photos. The image is normalized to PNG (keeping
/// transparency) so any supported source format (PNG, JPG, WebP, BMP) can be rendered reliably.
/// </summary>
public sealed class LogoStore
{
    private const string FileName = "custom-logo.png";

    private readonly string _logoDirectory;

    public LogoStore(string? customDirectory = null)
    {
        _logoDirectory = customDirectory
            ?? Lumio.Core.Storage.LumioDataFolder.Resolve(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Lumio",
                "Logo");
    }

    public string LogoDirectory => _logoDirectory;

    public string LogoPath => Path.Combine(_logoDirectory, FileName);

    /// <summary>Path of the stored custom logo, or <c>null</c> when none has been imported.</summary>
    public string? GetLogoPath() => File.Exists(LogoPath) ? LogoPath : null;

    public string Import(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new FileNotFoundException("Logo image not found.", sourcePath);

        using var stream = File.OpenRead(sourcePath);
        return Import(stream, Path.GetFileName(sourcePath));
    }

    public string Import(Stream stream, string sourceFileName)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        var bytes = memory.ToArray();
        if (bytes.Length == 0)
            throw new InvalidDataException("The logo image is empty.");

        using var decodeStream = new MemoryStream(bytes, writable: false);
        using var bitmap = SKBitmap.Decode(decodeStream)
            ?? throw new InvalidDataException("The logo image is not a readable picture.");
        if (bitmap.Width <= 0 || bitmap.Height <= 0)
            throw new InvalidDataException("The logo image has no valid dimensions.");

        Directory.CreateDirectory(_logoDirectory);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);

        var tempPath = LogoPath + ".tmp";
        File.WriteAllBytes(tempPath, encoded.ToArray());
        File.Move(tempPath, LogoPath, overwrite: true);
        return LogoPath;
    }

    public void Delete()
    {
        try
        {
            if (File.Exists(LogoPath))
                File.Delete(LogoPath);
        }
        catch
        {
            // The renderer also checks that the file exists, so a locked file cannot leak into photos.
        }
    }
}
