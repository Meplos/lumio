using Lumio.Camera;
using SkiaSharp;

namespace Lumio.Tests;

public class PartySceneTests
{
    [Fact]
    public void RenderLayeredPng_ProducesValidLayers_InLandscapeAndPortrait()
    {
        foreach (var (width, height) in new[] { (640, 360), (360, 640) })
        {
            var (background, bulbsA, bulbsB) = PartyScene.RenderLayeredPng(width, height);

            using var bg = SKBitmap.Decode(background);
            using var layerA = SKBitmap.Decode(bulbsA);
            using var layerB = SKBitmap.Decode(bulbsB);

            Assert.NotNull(bg);
            Assert.NotNull(layerA);
            Assert.NotNull(layerB);
            Assert.Equal(width, bg.Width);
            Assert.Equal(height, bg.Height);
            Assert.Equal(width, layerA.Width);
            Assert.Equal(height, layerA.Height);
            Assert.Equal(width, layerB.Width);
            Assert.Equal(height, layerB.Height);
        }
    }

    [Fact]
    public void RenderLayeredPng_UsesTheProvidedAccentColors()
    {
        var warm = new[] { new SKColor(255, 220, 40), new SKColor(255, 90, 20) };
        var cool = new[] { new SKColor(40, 220, 255), new SKColor(80, 90, 255) };

        var warmBackground = PartyScene.RenderLayeredPng(320, 240, warm).Background;
        var coolBackground = PartyScene.RenderLayeredPng(320, 240, cool).Background;
        var warmBulbs = PartyScene.RenderLayeredPng(320, 240, warm).BulbsA;
        var coolBulbs = PartyScene.RenderLayeredPng(320, 240, cool).BulbsA;

        Assert.NotEqual(warmBackground, coolBackground);
        Assert.NotEqual(warmBulbs, coolBulbs);
    }

    [Fact]
    public void DrawBackdrop_AnimatedTwinklesGently()
    {
        using var first = new SKBitmap(320, 240);
        using var second = new SKBitmap(320, 240);
        using var canvas1 = new SKCanvas(first);
        using var canvas2 = new SKCanvas(second);

        PartyScene.DrawBackdrop(canvas1, 320, 240, 0f, animated: true);
        PartyScene.DrawBackdrop(canvas2, 320, 240, 2.5f, animated: true);
        canvas1.Flush();
        canvas2.Flush();

        Assert.NotEqual(first.Bytes, second.Bytes);
    }
}
