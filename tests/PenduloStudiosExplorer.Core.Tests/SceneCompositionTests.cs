using PenduloStudiosExplorer.Core.FileSystem;
using PenduloStudiosExplorer.Core.Formats;
using Xunit;
using static PenduloStudiosExplorer.Core.Tests.SyntheticAssets;

namespace PenduloStudiosExplorer.Core.Tests;

/// <summary>
/// The scene composer: layers built from a scene archive, the per-layer clock, straight-alpha blending,
/// and the composed loop handed to the APNG writer. Game-specific decoding is covered in each game's file.
/// </summary>
public class SceneCompositionTests
{
    private static FsNode SceneArchive(VirtualFileSystem vfs, string name) =>
        vfs.FindNode(vfs.Root, $"\\{VirtualFileSystem.ScenesFolder}\\{name}")!;

    [Fact]
    public void Build_PlacesEveryOverlayAndAnimationInArchiveOrder()
    {
        using var install = new FakeInstall();
        VirtualFileSystem vfs = VirtualFileSystem.Init(install.Root);

        SceneComposition composition = SceneComposition.Build(SceneArchive(vfs, "RESOURCE.H09"), vfs)!;

        Assert.Equal((204, 120), (composition.Width, composition.Height));
        Assert.Equal(["e02", "e03"], composition.Layers.Select(l => l.Node!.Name));
        Assert.Equal([SceneLayerKind.Overlay, SceneLayerKind.Animation], composition.Layers.Select(l => l.Kind));
        Assert.Equal(2, composition.Layers[1].FrameCount);
        Assert.True(composition.HasAnimation);
        Assert.All(composition.Layers, l => Assert.True(l.VisibleByDefault));
    }

    [Fact]
    public void Build_ReturnsNullWithoutABackground()
    {
        using var install = new FakeInstall();
        VirtualFileSystem vfs = VirtualFileSystem.Init(install.Root);

        // A node outside the scene archives has no background to place anything on.
        FsNode music = vfs.Root.Children.First(c => c.Name == VirtualFileSystem.MusicFolder).Children[0];
        Assert.Null(SceneComposition.Build(music, vfs));
    }

    [Fact]
    public void Render_PlacesEachAnimationFrameAtItsOwnScreenPosition()
    {
        using var install = new FakeInstall();
        VirtualFileSystem vfs = VirtualFileSystem.Init(install.Root);
        SceneComposition composition = SceneComposition.Build(SceneArchive(vfs, "RESOURCE.H09"), vfs)!;
        SpriteAsset sprite = SpriteAsset.Parse(install.Sprite)!;
        DecodedImage frame0 = sprite.DecodeFrame(0).Image!;
        DecodedImage frame1 = sprite.DecodeFrame(1).Image!;

        DecodedImage tick0 = composition.Render(0, _ => true);
        DecodedImage tick1 = composition.Render(1, _ => true);
        DecodedImage tick2 = composition.Render(2, _ => true); // wraps back to frame 0

        // Frame 0 paints (10, 20); frame 1 paints (11, 21) and leaves (10, 20) to the background.
        Assert.Equal(Pixel(frame0, 0, 0), Pixel(tick0, 10, 20));
        Assert.Equal(Pixel(frame1, 0, 0), Pixel(tick1, 11, 21));
        Assert.Equal(Pixel(composition.Background, 10, 20), Pixel(tick1, 10, 20));
        Assert.Equal(tick0.Pixels, tick2.Pixels);

        // A null tick is the paused view: every layer on its still frame.
        Assert.Equal(tick0.Pixels, composition.Render(null, _ => true).Pixels);
    }

    [Fact]
    public void Render_LeavesHiddenLayersOut_AndCanDropTheBackground()
    {
        using var install = new FakeInstall();
        VirtualFileSystem vfs = VirtualFileSystem.Init(install.Root);
        SceneComposition composition = SceneComposition.Build(SceneArchive(vfs, "RESOURCE.H09"), vfs)!;

        Assert.Equal(composition.Background.Pixels, composition.Render(0, _ => false).Pixels);

        DecodedImage layersOnly = composition.Render(0, _ => true, includeBackground: false);
        Assert.Equal(0, Pixel(layersOnly, 0, 0).A);
        Assert.Equal(255, Pixel(layersOnly, 10, 20).A);
    }

    [Fact]
    public void ToAnimation_IsAFullSceneLoopTheApngWriterTakesFrameForFrame()
    {
        using var install = new FakeInstall();
        VirtualFileSystem vfs = VirtualFileSystem.Init(install.Root);
        SceneComposition composition = SceneComposition.Build(SceneArchive(vfs, "RESOURCE.H09"), vfs)!;

        IAnimationAsset loop = composition.ToAnimation(_ => true);
        Assert.Equal(2, loop.FrameCount);
        Assert.Equal((0, 0, 204, 120), loop.Bounds);
        Assert.Equal(composition.Render(1, _ => true).Pixels, loop.DecodeFrame(1).Image!.Pixels);

        using var ms = new MemoryStream();
        ApngWriter.Write(loop, ms, fps: 15);
        Assert.True(ms.Length > 0);

        // With the animated prop hidden there is nothing to loop: one frame.
        Assert.Equal(1, composition.ToAnimation(l => l.Kind != SceneLayerKind.Animation).FrameCount);
    }

    [Fact]
    public void StillFrame_SkipsLeadingBlankFrames()
    {
        // Runaway 3 animations can open on a blank frame; the paused scene must not show the prop missing.
        byte[] data = Sprite([new Frame([]), new Frame([(5, 6, [Rgb565(0, 255, 0)])])]);
        var layer = new SceneLayer(null, "e09", SpriteAsset.Parse(data)!);

        Assert.Equal(SceneLayerKind.Animation, layer.Kind);
        Assert.Equal(1, layer.StillFrameIndex);
        Assert.True(layer.FrameAt(0).IsEmpty);
        Assert.Equal((5, 6), (layer.FrameAt(-1).X, layer.FrameAt(-1).Y)); // negative ticks wrap too
    }

    [Fact]
    public void LoopLength_IsTheLongestAnimationCapped()
    {
        var still = new SceneLayer(null, SceneLayerKind.Overlay, "still", DecodedImage.Transparent(1, 1), 0, 0);
        Assert.Equal(1, SceneComposition.LoopLength([]));
        Assert.Equal(1, SceneComposition.LoopLength([still]));

        var frames = Enumerable.Range(0, 700).Select(i => new Frame([(i % 50, 0, [Rgb565(255, 0, 0)])])).ToList();
        var long1 = new SceneLayer(null, "long", SpriteAsset.Parse(Sprite(frames))!);
        Assert.Equal(SceneComposition.MaxLoopFrames, SceneComposition.LoopLength([still, long1]));
    }

    [Fact]
    public void Masks_AreHiddenByDefaultAndDrawnAsATint()
    {
        var mask = new SceneLayer(null, SceneLayerKind.Mask, "e04  mask", DecodedImage.Transparent(1, 1), 0, 0);
        Assert.False(mask.VisibleByDefault);
        Assert.Equal(0.55, mask.Opacity);
    }

    [Fact]
    public void BlendOver_IsStraightAlphaOver()
    {
        static DecodedImage Solid(byte b, byte g, byte r, byte a) => new(1, 1, [b, g, r, a]);

        // Opaque source replaces.
        DecodedImage canvas = Solid(0, 0, 200, 255);
        SceneComposition.BlendOver(canvas, Solid(100, 0, 0, 255), 0, 0);
        Assert.Equal([100, 0, 0, 255], canvas.Pixels);

        // Half alpha over opaque mixes half and half and stays opaque.
        canvas = Solid(0, 0, 200, 255);
        SceneComposition.BlendOver(canvas, Solid(200, 0, 0, 128), 0, 0);
        Assert.Equal(255, canvas.Pixels[3]);
        Assert.InRange(canvas.Pixels[0], 99, 101);
        Assert.InRange(canvas.Pixels[2], 99, 101);

        // Over a transparent canvas the colour is the source's, not darkened towards black.
        canvas = DecodedImage.Transparent(1, 1);
        SceneComposition.BlendOver(canvas, Solid(200, 0, 0, 128), 0, 0);
        Assert.Equal([200, 0, 0, 128], canvas.Pixels);

        // Opacity scales the source alpha; zero draws nothing; off-canvas pixels are dropped.
        canvas = Solid(0, 0, 200, 255);
        SceneComposition.BlendOver(canvas, Solid(200, 0, 0, 255), 0, 0, opacity: 0);
        Assert.Equal([0, 0, 200, 255], canvas.Pixels);
        SceneComposition.BlendOver(canvas, Solid(200, 0, 0, 255), 5, -3);
        Assert.Equal([0, 0, 200, 255], canvas.Pixels);
    }
}
