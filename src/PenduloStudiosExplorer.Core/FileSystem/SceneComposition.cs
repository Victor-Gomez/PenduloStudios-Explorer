using PenduloStudiosExplorer.Core.Formats;

namespace PenduloStudiosExplorer.Core.FileSystem;

/// <summary>What a <see cref="SceneLayer"/> is, which decides how the composer treats it.</summary>
public enum SceneLayerKind
{
    /// <summary>A still drawn over the background: a row-record overlay, a one-frame sprite, a PNG/JPEG.</summary>
    Overlay,

    /// <summary>An animated prop: a sprite with more than one frame, played in place at its screen positions.</summary>
    Animation,

    /// <summary>A scene mask (RLE zones) or an occluder (DDS alpha). Diagnostic, not art: hidden by default.</summary>
    Mask,
}

/// <summary>
/// One entry of a scene archive placed on the scene: either a still at a fixed position or an animation
/// whose frames carry their own screen positions. Frames are decoded on first use and kept.
/// </summary>
public sealed class SceneLayer
{
    private readonly IAnimationAsset? _animation;
    private readonly SpriteFrame?[] _frames;

    /// <summary>A still layer at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public SceneLayer(FsNode? node, SceneLayerKind kind, string description, DecodedImage image, int x, int y)
    {
        ArgumentNullException.ThrowIfNull(image);
        Node = node;
        Kind = kind;
        Description = description;
        _frames = [new SpriteFrame(image, x, y)];
    }

    /// <summary>An animated layer; every frame is placed at the position the asset gives it.</summary>
    public SceneLayer(FsNode? node, string description, IAnimationAsset animation)
    {
        ArgumentNullException.ThrowIfNull(animation);
        Node = node;
        Kind = animation.FrameCount > 1 ? SceneLayerKind.Animation : SceneLayerKind.Overlay;
        Description = description;
        _animation = animation;
        _frames = new SpriteFrame?[Math.Max(1, animation.FrameCount)];
    }

    /// <summary>The archive entry this layer came from; <see langword="null"/> for synthetic layers.</summary>
    public FsNode? Node { get; }

    public SceneLayerKind Kind { get; }

    /// <summary>A short label: the entry name and what it is ("e05  anim prop (12f)").</summary>
    public string Description { get; }

    /// <summary>Whether the layer is shown when the scene is first opened. Masks start hidden.</summary>
    public bool VisibleByDefault => Kind != SceneLayerKind.Mask;

    /// <summary>Drawn at this opacity over whatever is below it: masks are a tint, everything else is art.</summary>
    public double Opacity => Kind == SceneLayerKind.Mask ? 0.55 : 1.0;

    public int FrameCount => _frames.Length;

    /// <summary>
    /// The frame to show when the scene is still: the first one with pixels. Runaway 3 animations can
    /// open on a blank frame, and showing that one would make the prop look missing.
    /// </summary>
    public int StillFrameIndex
    {
        get
        {
            for (int i = 0; i < FrameCount; i++)
                if (!FrameAt(i).IsEmpty)
                    return i;
            return 0;
        }
    }

    /// <summary>
    /// The frame shown at <paramref name="tick"/> of the scene clock: every animation loops on its own
    /// length, so a 4-frame prop and a 10-frame prop drift against each other as they do in the game.
    /// </summary>
    public SpriteFrame FrameAt(int tick)
    {
        int index = ((tick % FrameCount) + FrameCount) % FrameCount;
        if (_frames[index] is { } cached)
            return cached;
        SpriteFrame frame = _animation!.DecodeFrame(index);
        _frames[index] = frame;
        return frame;
    }
}

/// <summary>
/// A scene archive assembled the way the game draws it: the background, then every overlay, animated
/// prop and mask on top in archive order, each at its own screen position.
/// <para>
/// Building it decodes per game, the same way <c>ResourceLoader</c> does for a single entry: one byte
/// per pixel through the entry's own palette block in Hollywood Monsters, RGB565 in Runaway 1-3, PNG and
/// JPEG at the scanned position in The Next BIG Thing and Yesterday, DDS alpha occluders as masks.
/// </para>
/// <para>
/// The engine stores no timing and no draw order beyond the archive order, so neither is invented here:
/// layers stack in entry order and all animations advance together on one clock.
/// </para>
/// </summary>
public sealed class SceneComposition
{
    /// <summary>Upper bound on frames in an exported loop, so one 400-frame prop can't produce a gigabyte APNG.</summary>
    public const int MaxLoopFrames = 600;

    public SceneComposition(DecodedImage background, IReadOnlyList<SceneLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(background);
        ArgumentNullException.ThrowIfNull(layers);
        Background = background;
        Layers = layers;
    }

    public DecodedImage Background { get; }

    /// <summary>Every placeable entry, in archive order -- which is the order they are drawn in.</summary>
    public IReadOnlyList<SceneLayer> Layers { get; }

    public int Width => Background.Width;

    public int Height => Background.Height;

    /// <summary>Whether any layer animates, i.e. whether there is anything to play.</summary>
    public bool HasAnimation => Layers.Any(l => l.Kind == SceneLayerKind.Animation);

    /// <summary>
    /// Frames in one pass of the given layers: the longest animation among them, capped at
    /// <see cref="MaxLoopFrames"/>. Shorter props wrap inside it. (The true common period is the LCM of
    /// the lengths, which for real scenes runs to thousands of frames.)
    /// </summary>
    public static int LoopLength(IEnumerable<SceneLayer> layers) =>
        Math.Min(MaxLoopFrames, layers.Select(l => l.FrameCount).DefaultIfEmpty(1).Max());

    /// <summary>
    /// Builds the composition for a scene archive node, or <see langword="null"/> when the archive has no
    /// background to place anything on. An entry that fails to decode is left out, not fatal.
    /// </summary>
    public static SceneComposition? Build(FsNode archive, VirtualFileSystem vfs, Action<FsNode, Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(vfs);

        DecodedImage? background = vfs.SceneBackgroundFor(archive);
        if (background is null)
            return null;

        var layers = new List<SceneLayer>();
        foreach (FsNode child in archive.Children.OrderBy(c => c.EntryIndex))
        {
            if (child.IsDirectory)
                continue; // embedded packages (Yesterday's comic panels) are not placed on the scene
            if (child.Kind is not (EntryKind.Overlay or EntryKind.Animation or EntryKind.Mask))
                continue;
            try
            {
                if (BuildLayer(child, vfs, background) is { } layer)
                    layers.Add(layer);
            }
            catch (Exception ex)
            {
                onError?.Invoke(child, ex);
            }
        }
        return new SceneComposition(background, layers);
    }

    private static SceneLayer? BuildLayer(FsNode child, VirtualFileSystem vfs, DecodedImage background)
    {
        byte[] data = vfs.ReadBytes(child);
        bool indexed = vfs.GameVersion == GameVersion.HollywoodMonsters;
        int bytesPerPixel = indexed ? 1 : 2;
        IndexedPalette? palette = vfs.ScenePaletteFor(child);

        // Before the RLE test: The Next BIG Thing's occluders are classified as masks, and as RLE runs they
        // would simply fail to decode and drop out of the scene.
        if (DdsDecoder.IsDds(data))
        {
            DecodedImage? occluder = DdsDecoder.Decode(data, colorSeed: child.EntryIndex);
            return occluder is null ? null : new SceneLayer(child, SceneLayerKind.Mask, $"{child.Name}  occluder", occluder, 0, 0);
        }

        if (child.Kind == EntryKind.Mask)
        {
            DecodedImage? mask = RleMaskDecoder.TryDecode(data, idMap: null, background.Width, background.Height)?.Image;
            return mask is null ? null : new SceneLayer(child, SceneLayerKind.Mask, $"{child.Name}  mask", mask, 0, 0);
        }

        if (PngDecoder.IsPng(data) || JpegDecoder.IsJpeg(data))
        {
            DecodedImage? image = PngDecoder.IsPng(data) ? PngDecoder.Decode(data) : JpegDecoder.Decode(data);
            if (image is null)
                return null;
            string what = PngDecoder.IsPng(data) ? "png" : "jpeg";
            return new SceneLayer(child, SceneLayerKind.Overlay, $"{child.Name}  overlay ({what})",
                image, child.Image?.X ?? 0, child.Image?.Y ?? 0);
        }

        if (child.Kind == EntryKind.Animation)
        {
            // Hollywood Monsters' inventory icon strip is classified as an animation but is UI, not a prop.
            if (indexed && data.Length == HollywoodItemIconsAsset.TotalBytes)
                return null;
            if (SpriteAsset.Parse(data, bytesPerPixel) is not { } anim)
                return null;
            anim.Palette = palette;
            string what = anim.FrameCount > 1 ? $"anim prop ({anim.FrameCount}f)" : "overlay (sprite)";
            return new SceneLayer(child, $"{child.Name}  {what}", anim);
        }

        // Overlay: a one-frame sprite or a row-record overlay.
        if (SpriteAsset.Parse(data, bytesPerPixel) is { } sprite)
        {
            sprite.Palette = palette;
            return new SceneLayer(child, $"{child.Name}  overlay (sprite)", sprite);
        }
        if (OverlayDecoder.TryDecode(data, bytesPerPixel, palette) is { } ov)
        {
            string what = ov.Info.IsRectangular ? "overlay (rect)" : "overlay";
            return new SceneLayer(child, SceneLayerKind.Overlay, $"{child.Name}  {what}", ov.Image, ov.Info.X, ov.Info.Y);
        }
        return null;
    }

    /// <summary>
    /// The scene at <paramref name="tick"/> with only the layers <paramref name="isVisible"/> accepts, as
    /// one image the size of the background; a <see langword="null"/> tick shows every layer at its
    /// <see cref="SceneLayer.StillFrameIndex"/>, as the paused view does. Layers are blended over in
    /// archive order with straight alpha, so Flag 5/7 sprites with real alpha come out as on screen.
    /// </summary>
    public DecodedImage Render(int? tick, Func<SceneLayer, bool> isVisible, bool includeBackground = true)
    {
        ArgumentNullException.ThrowIfNull(isVisible);
        DecodedImage canvas = includeBackground
            ? new DecodedImage(Width, Height, (byte[])Background.Pixels.Clone())
            : DecodedImage.Transparent(Width, Height);

        foreach (SceneLayer layer in Layers)
        {
            if (!isVisible(layer))
                continue;
            int frameTick = tick is { } t && layer.Kind == SceneLayerKind.Animation ? t : layer.StillFrameIndex;
            SpriteFrame frame = layer.FrameAt(frameTick);
            if (frame.Image is { } image)
                BlendOver(canvas, image, frame.X, frame.Y, layer.Opacity);
        }
        return canvas;
    }

    /// <summary>
    /// The composed scene as an animation of <see cref="LoopLength"/> full-scene frames, for
    /// <see cref="ApngWriter"/>. Each frame is rendered when asked for, not held.
    /// </summary>
    public IAnimationAsset ToAnimation(Func<SceneLayer, bool> isVisible, bool includeBackground = true)
    {
        ArgumentNullException.ThrowIfNull(isVisible);
        int length = LoopLength(Layers.Where(l => l.Kind == SceneLayerKind.Animation && isVisible(l)));
        return new ComposedAnimation(this, isVisible, includeBackground, length);
    }

    /// <summary>
    /// Straight-alpha "over": <c>out = src·a + dst·(1 − a)</c> for colour, <c>a + dA·(1 − a)</c> for
    /// alpha, with <c>a</c> the source alpha times <paramref name="opacity"/>. Pixels outside the canvas
    /// are dropped.
    /// </summary>
    public static void BlendOver(DecodedImage canvas, DecodedImage source, int x, int y, double opacity = 1.0)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        ArgumentNullException.ThrowIfNull(source);
        int scale = (int)Math.Round(Math.Clamp(opacity, 0, 1) * 255);
        if (scale == 0)
            return;

        byte[] dst = canvas.Pixels, src = source.Pixels;
        int sx0 = Math.Max(0, -x), sy0 = Math.Max(0, -y);
        int sx1 = Math.Min(source.Width, canvas.Width - x), sy1 = Math.Min(source.Height, canvas.Height - y);
        for (int sy = sy0; sy < sy1; sy++)
        {
            int si = (sy * source.Width + sx0) * 4;
            int di = ((y + sy) * canvas.Width + x + sx0) * 4;
            for (int sx = sx0; sx < sx1; sx++, si += 4, di += 4)
            {
                int a = src[si + 3] * scale / 255;
                if (a == 0)
                    continue;
                if (a == 255)
                {
                    dst[di] = src[si];
                    dst[di + 1] = src[si + 1];
                    dst[di + 2] = src[si + 2];
                    dst[di + 3] = 255;
                    continue;
                }

                int da = dst[di + 3];
                int outA = a + da * (255 - a) / 255;
                for (int c = 0; c < 3; c++)
                {
                    // Weight the destination colour by its own alpha so a transparent canvas doesn't darken.
                    int num = src[si + c] * a + dst[di + c] * da * (255 - a) / 255;
                    dst[di + c] = (byte)(outA == 0 ? 0 : (num + outA / 2) / outA);
                }
                dst[di + 3] = (byte)outA;
            }
        }
    }

    private sealed class ComposedAnimation(
        SceneComposition scene, Func<SceneLayer, bool> isVisible, bool includeBackground, int length) : IAnimationAsset
    {
        public int FrameCount => length;

        public (int X, int Y, int Width, int Height) Bounds => (0, 0, scene.Width, scene.Height);

        public SpriteFrame DecodeFrame(int index) => new(scene.Render(index, isVisible, includeBackground), 0, 0);

        public string? Verify() => null;
    }
}
