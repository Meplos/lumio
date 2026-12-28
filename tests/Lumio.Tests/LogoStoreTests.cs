using Lumio.Imaging;
using SkiaSharp;
using Xunit;

namespace Lumio.Tests;

public sealed class LogoStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"lumio_logo_{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static byte[] CreatePng(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = SKColors.DodgerBlue };
            canvas.DrawRect(new SKRect(0, 0, width / 2f, height), paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public void Import_NormalizesToPng_AndDeleteRemovesIt()
    {
        var store = new LogoStore(_tempDir);
        Assert.Null(store.GetLogoPath());

        using var stream = new MemoryStream(CreatePng(40, 20));
        var path = store.Import(stream, "my-logo.png");

        Assert.True(File.Exists(path));
        Assert.Equal(store.LogoPath, path);
        Assert.Equal(path, store.GetLogoPath());
        using (var decoded = SKBitmap.Decode(path))
        {
            Assert.NotNull(decoded);
            Assert.Equal(40, decoded.Width);
            Assert.Equal(20, decoded.Height);
        }

        store.Delete();
        Assert.Null(store.GetLogoPath());
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Import_UnreadableImage_Throws()
    {
        var store = new LogoStore(_tempDir);
        using var stream = new MemoryStream("not an image"u8.ToArray());

        Assert.Throws<InvalidDataException>(() => store.Import(stream, "logo.png"));
    }
}
