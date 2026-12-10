using System.Buffers.Binary;
using System.Text;
using PenduloStudiosExplorer.Core.Formats;
using PenduloStudiosExplorer.Core.Metadata;

namespace PenduloStudiosExplorer.Core.FileSystem;

/// <summary>Base type for assets decoded by <see cref="AssetDecoder"/>.</summary>
public abstract record DecodedAsset;

public sealed record DecodedImageAsset(DecodedImage Image, int X, int Y, bool Positioned, string KindLabel) : DecodedAsset;

public sealed record DecodedAnimationAsset(IAnimationAsset Asset) : DecodedAsset;

public sealed record DecodedTextAsset(string Text) : DecodedAsset;

public sealed record DecodedErrorAsset(string Message) : DecodedAsset;

/// <summary>
/// Single source of truth for decoding classified <see cref="FsNode"/> entries across the viewer
/// (<c>ResourceLoader</c>), the scene composer (<see cref="SceneComposition"/>), and the exporter
/// (<c>BatchExporter</c>), so format support and bug fixes never drift between them.
/// </summary>
public static class AssetDecoder
{
    public static bool IsPaletteSized(long length) =>
        length is >= IndexedPalette.MinBlockBytes and <= IndexedPalette.FullBlockBytes
        && length % IndexedPalette.BytesPerColor == 0;

    public static DecodedAsset DecodeBackground(FsNode node, VirtualFileSystem vfs)
    {
        byte[] data = vfs.ReadBytes(node);
        bool indexed = vfs.GameVersion == GameVersion.HollywoodMonsters;
        if (indexed)
        {
            ImageInfo? bgInfo = node.Image;
            if (bgInfo is null || (long)bgInfo.Width * bgInfo.Height != data.Length)
            {
                if (RasterDecoder.DetectIndexed(data) is not { } detected)
                    return new DecodedErrorAsset($"'{node.GetPath()}' no longer decodes as an indexed raster.");
                bgInfo = new ImageInfo { Width = detected.Width, Height = detected.Height };
            }
            IndexedPalette bgPalette = vfs.ScenePaletteFor(node) ?? IndexedPalette.Grayscale;
            return new DecodedImageAsset(
                RasterDecoder.DecodeIndexed(data, bgInfo.Width, bgInfo.Height, bgPalette),
                0, 0, false, "background");
        }
        if (PngDecoder.IsPng(data))
        {
            return PngDecoder.Decode(data) is { } pngImg
                ? new DecodedImageAsset(pngImg, 0, 0, false, "background")
                : new DecodedErrorAsset($"'{node.GetPath()}' failed to decode as PNG.");
        }
        if (JpegDecoder.IsJpeg(data))
        {
            return JpegDecoder.Decode(data) is { } jpgImg
                ? new DecodedImageAsset(jpgImg, 0, 0, false, "background")
                : new DecodedErrorAsset($"'{node.GetPath()}' failed to decode as JPEG.");
        }
        if (BmpDecoder.IsBmp(data))
        {
            return BmpDecoder.Decode(data) is { } bmpImg
                ? new DecodedImageAsset(bmpImg, 0, 0, false, "background")
                : new DecodedErrorAsset($"'{node.GetPath()}' failed to decode as BMP.");
        }
        if (CursorAtlasDecoder.IsAtlas(data))
        {
            return new DecodedImageAsset(CursorAtlasDecoder.DecodeAtlas(data), 0, 0, false, "cursor atlas");
        }
        ImageInfo? info = node.Image;
        if (info is null || info.Width * info.Height * 2 != data.Length)
        {
            if (RasterDecoder.TryDecode(data, vfs.GameVersion) is not { } re)
                return new DecodedErrorAsset($"'{node.GetPath()}' no longer decodes as a raster.");
            return new DecodedImageAsset(re.Image, 0, 0, false, re.Info.IsMask ? "mask layer" : "background");
        }
        return new DecodedImageAsset(RasterDecoder.Decode(data, info.Width, info.Height), 0, 0, false, info.IsMask ? "mask layer" : "background");
    }

    public static DecodedAsset DecodeMask(FsNode node, VirtualFileSystem vfs)
    {
        byte[] data = vfs.ReadBytes(node);
        if (DdsDecoder.IsDds(data))
        {
            return DdsDecoder.Decode(data, colorSeed: node.EntryIndex) is { } ddsImg
                ? new DecodedImageAsset(ddsImg, 0, 0, true, "occluder mask")
                : new DecodedErrorAsset($"'{node.GetPath()}' failed to decode as DDS mask.");
        }
        if (PngDecoder.IsPng(data))
        {
            return PngDecoder.Decode(data) is { } pngImg
                ? new DecodedImageAsset(pngImg, node.Image?.X ?? 0, node.Image?.Y ?? 0, true, "mask layer")
                : new DecodedErrorAsset($"'{node.GetPath()}' failed to decode as PNG mask.");
        }

        byte[]? table1536 = vfs.SceneAttributeTableFor(node);
        byte[]? idMap = table1536 is not null ? RleMaskDecoder.ExtractObjectMapping(table1536) : null;
        ImageInfo? info = node.Image;

        int? sceneW = info?.Width;
        int? sceneH = info?.Height;
        if (sceneW is null)
        {
            var bg = vfs.SceneBackgroundFor(node);
            if (bg is not null)
            {
                sceneW = bg.Width;
                sceneH = bg.Height;
            }
        }

        if (SparseMaskDecoder.Detect(data, sceneW, sceneH) is { } smInfo)
        {
            int w = sceneW ?? smInfo.Width;
            int h = sceneH ?? smInfo.Height;
            DecodedImage img = SparseMaskDecoder.Decode(data, w, h, idMap, colorSeed: node.EntryIndex);
            return new DecodedImageAsset(img, 0, 0, true, "scene mask");
        }

        if (SpanMaskDecoder.IsSpanMask(data))
        {
            DecodedImage img = SpanMaskDecoder.Decode(data);
            return new DecodedImageAsset(img, info?.X ?? 0, info?.Y ?? 0, true, "polygon mask");
        }

        if (info is null)
        {
            if (RleMaskDecoder.TryDecode(data, idMap, sceneW, sceneH, table1536) is not { } md)
                return new DecodedErrorAsset($"'{node.GetPath()}' no longer parses as an RLE scene mask.");
            return new DecodedImageAsset(md.Image, 0, 0, true, "scene mask");
        }

        DecodedImage image = RleMaskDecoder.Decode(data, info.Width, info.Height, idMap, table1536);
        return new DecodedImageAsset(image, 0, 0, true, "scene mask");
    }

    public static DecodedAsset DecodeOverlay(FsNode node, VirtualFileSystem vfs)
    {
        byte[] data = vfs.ReadBytes(node);
        int bytesPerPixel = vfs.GameVersion == GameVersion.HollywoodMonsters ? 1 : 2;
        if (DdsDecoder.IsDds(data))
        {
            return DdsDecoder.Decode(data, colorSeed: node.EntryIndex) is { } ddsImg
                ? new DecodedImageAsset(ddsImg, 0, 0, true, "overlay")
                : new DecodedErrorAsset($"'{node.GetPath()}' failed to decode as DDS overlay.");
        }
        if (PngDecoder.IsPng(data))
        {
            if (PngDecoder.Decode(data) is not { } pngImg)
                return new DecodedErrorAsset($"'{node.GetPath()}' failed to decode as PNG.");
            bool hasBg = vfs.SceneBackgroundFor(node) is not null;
            int x = node.Image?.X ?? 0;
            int y = node.Image?.Y ?? 0;
            bool isChildOfFolder = node.Parent?.Kind == EntryKind.Folder;
            bool positioned = !isChildOfFolder && (hasBg || x != 0 || y != 0);
            return new DecodedImageAsset(pngImg, x, y, positioned, positioned ? "overlay" : "sprite");
        }
        if (JpegDecoder.IsJpeg(data))
        {
            if (JpegDecoder.Decode(data) is not { } jpgImg)
                return new DecodedErrorAsset($"'{node.GetPath()}' failed to decode as JPEG.");
            bool hasBg = vfs.SceneBackgroundFor(node) is not null;
            int x = node.Image?.X ?? 0;
            int y = node.Image?.Y ?? 0;
            bool isChildOfFolder = node.Parent?.Kind == EntryKind.Folder;
            bool positioned = !isChildOfFolder && (hasBg || x != 0 || y != 0);
            return new DecodedImageAsset(jpgImg, x, y, positioned, positioned ? "overlay" : "sprite");
        }
        if (SpriteAsset.Parse(data, bytesPerPixel) is { } sprite1)
        {
            sprite1.Palette = vfs.ScenePaletteFor(node);
            var frame = sprite1.DecodeFrame(0);
            if (frame.Image is null)
                return new DecodedErrorAsset($"'{node.GetPath()}' has empty overlay frame.");
            return new DecodedImageAsset(frame.Image, frame.X, frame.Y, true, "overlay");
        }
        if (OverlayDecoder.TryDecode(data, bytesPerPixel, vfs.ScenePaletteFor(node)) is not { } ov)
            return new DecodedErrorAsset($"'{node.GetPath()}' no longer parses as an overlay.");
        return new DecodedImageAsset(ov.Image, ov.Info.X, ov.Info.Y, true, ov.Info.IsRectangular ? "overlay (rectangular)" : "overlay");
    }

    public static DecodedAsset DecodeAnimation(FsNode node, VirtualFileSystem vfs)
    {
        byte[] data = vfs.ReadBytes(node);
        int bytesPerPixel = vfs.GameVersion == GameVersion.HollywoodMonsters ? 1 : 2;
        if (YesterdayImagePackage.Detect(data) is { } pkg)
            return new DecodedAnimationAsset(pkg);

        if (vfs.GameVersion == GameVersion.HollywoodMonsters && data.Length == HollywoodItemIconsAsset.TotalBytes)
        {
            var icons = new HollywoodItemIconsAsset(data);
            IndexedPalette? sharedPal = vfs.SharedPalette(80);
            icons.Palette = sharedPal is not null ? IndexedPalette.Grayscale.WithTail(sharedPal) : vfs.ScenePaletteFor(node);
            return new DecodedAnimationAsset(icons);
        }

        SpriteAsset? asset = SpriteAsset.Parse(data, bytesPerPixel);
        if (asset is null)
            return new DecodedErrorAsset($"'{node.GetPath()}' no longer parses as a sprite animation.");
        asset.Palette = vfs.ScenePaletteFor(node);
        return new DecodedAnimationAsset(asset);
    }

    public static DecodedAsset DecodeCharacterAnimation(FsNode node, VirtualFileSystem vfs)
    {
        byte[] data = vfs.ReadBytes(node);
        int bpp = vfs.GameVersion == GameVersion.Runaway1 ? 1 : 2;
        CharacterSpriteAsset? asset = CharacterSpriteAsset.Parse(data, bpp);
        if (asset is null)
            return new DecodedErrorAsset($"'{node.GetPath()}' no longer parses as a character animation.");
        if (bpp == 1)
            asset.Palette = vfs.CharacterPaletteFor(node);
        return new DecodedAnimationAsset(asset);
    }

    public static DecodedAsset DecodeActorAnimation(FsNode node, VirtualFileSystem vfs)
    {
        if (node.ArchivePath is null || ActorArchive.FromDataSlot(node.EntryIndex) is not { } animation)
            return new DecodedErrorAsset($"'{node.GetPath()}' is not a slot any actor group claims.");

        byte[]? table = ActorArchive.ReadFrameTable(node.ArchivePath, animation);
        if (table is null)
            return new DecodedErrorAsset($"'{node.GetPath()}' has no frame table at slot {animation.TableSlot}.");

        byte[] data = vfs.ReadBytes(node);
        CharacterSpriteAsset? asset = CharacterSpriteAsset.Parse(table, animation.FrameCount, data, animation.Geometry);
        if (asset is null)
            return new DecodedErrorAsset($"'{node.GetPath()}' no longer parses as an actor animation.");
        asset.Palette = vfs.CharacterPaletteFor(node);
        return new DecodedAnimationAsset(asset);
    }

    public static DecodedAsset DecodeSavegame(FsNode node, VirtualFileSystem vfs)
    {
        byte[] data = vfs.ReadBytes(node);
        if (data.Length < SavegameArchive.ThumbnailBytes)
            return new DecodedErrorAsset($"Save file '{node.Name}' is truncated ({data.Length} bytes).");

        DecodedImage thumb = SavegameArchive.DecodeThumbnail(data);
        int slot = SavegameArchive.GetSlotNumber(node.Name);
        SavegameInfo info = SavegameArchive.ReadMetadata(data, slot, vfs.GameVersion);
        string sceneDesc = info.SceneArchiveName is not null
            ? $"{info.SceneArchiveName} — {SceneCatalog.GetSceneTitle(info.SceneArchiveName, vfs.Language, vfs.GameVersion)}"
            : $"Scene {info.SceneId}";

        var sb = new StringBuilder();
        sb.AppendLine($"Savegame Slot {slot:000}");
        if (!string.IsNullOrEmpty(info.Name))
            sb.AppendLine($"Name: {info.Name}");
        if (!string.IsNullOrEmpty(info.Action))
            sb.AppendLine($"Action: {info.Action}");
        sb.AppendLine($"Scene: {sceneDesc}");
        sb.AppendLine($"Actor Position: ({info.ActorX}, {info.ActorY})");
        sb.AppendLine($"Scene Viewport: ({info.ViewX}, {info.ViewY})");
        sb.AppendLine($"Inventory Count: {info.InventoryCount} items");
        sb.AppendLine($"Thumbnail: 204×120 RGB565 (5x scale reduction)");

        return new DecodedImageAsset(thumb, 0, 0, false, sb.ToString().TrimEnd());
    }

    public static string FormatSceneTableSummary(FsNode node, byte[] data)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Scene Table Entry: {node.Name}");
        if (node.Image is { } img)
            sb.AppendLine($"Scene Geometry: {img.Width}×{img.Height} px");

        int width = data.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(data) : 0;
        int height = data.Length >= 4 ? BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) : 0;
        sb.AppendLine($"Dimensions: {width}×{height} px");
        sb.AppendLine($"Record Size: {data.Length} bytes");

        var cameraPoints = new List<(float X, float Y)>();
        for (int p = 20; p + 8 <= data.Length && p < 120; p += 8)
        {
            float x = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(p));
            float y = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(p + 4));
            if (float.IsFinite(x) && float.IsFinite(y) && x >= 0 && x <= 4000 && y >= 0 && y <= 3000)
                cameraPoints.Add((x, y));
        }
        if (cameraPoints.Count > 0)
        {
            sb.AppendLine($"\nCamera / Viewpoint Coordinates ({cameraPoints.Count}):");
            for (int i = 0; i < cameraPoints.Count; i++)
                sb.AppendLine($"  Point {i + 1}: ({cameraPoints[i].X:F1}, {cameraPoints[i].Y:F1})");
        }
        return sb.ToString();
    }

    public static byte[]? FindFontTableData(FsNode bitmapNode, VirtualFileSystem vfs)
    {
        FsNode? archive = bitmapNode.Parent;
        if (archive is null)
            return null;

        FsNode? tableNode = archive.Children.FirstOrDefault(c => c.EntryIndex == bitmapNode.EntryIndex + 1 && c.Kind == EntryKind.Font);
        if (tableNode is null)
            return null;

        return vfs.ReadBytes(tableNode);
    }

    public static DecodedAsset DecodeFont(FsNode node, VirtualFileSystem vfs)
    {
        if (node.ArchivePath is not null && Path.GetFileName(node.ArchivePath).Equals("RESOURCE.FNT", StringComparison.OrdinalIgnoreCase))
        {
            byte[] fntBytes = File.ReadAllBytes(node.ArchivePath);
            var fonts = YesterdayFontArchive.ReadFonts(fntBytes);
            var match = fonts.FirstOrDefault(f => f.Index == node.EntryIndex) ?? (fonts.Count > 0 ? fonts[0] : null);
            if (match is not null)
            {
                DecodedImage img = FontDecoder.DecodeRgb24(match.BitmapRgb, match.Glyphs);
                return new DecodedImageAsset(img, 0, 0, false, $"{match.Name}, {match.Glyphs.Length} glyphs (24-bit outlined)");
            }
        }

        byte[] data = vfs.ReadBytes(node);
        int recordSize = FontDecoder.RecordSizeFor(vfs.GameVersion);
        if (data.Length % recordSize == 0 && data.Length <= 10_000)
        {
            var glyphs = FontDecoder.ReadGlyphTable(data, recordSize);
            int lineHeight = 0;
            foreach (var g in glyphs)
                lineHeight = Math.Max(lineHeight, g.Top + g.Height);
            var sb = new StringBuilder();
            sb.Append($"Glyph table: {glyphs.Length} glyphs, line height {lineHeight}\n\n");
            for (int i = 0; i < glyphs.Length; i++)
            {
                var g = glyphs[i];
                sb.Append($"  [{i,3}]  offset {g.Offset,5}  top {g.Top,2}  {g.Width}×{g.Height}\n");
            }
            return new DecodedTextAsset(sb.ToString());
        }

        byte[]? tableData = FindFontTableData(node, vfs);
        if (tableData is not null && FontDecoder.IsGlyphTable(tableData, data.Length, recordSize))
        {
            var glyphs = FontDecoder.ReadGlyphTable(tableData, recordSize);
            return new DecodedImageAsset(FontDecoder.Decode(data, glyphs), 0, 0, false, $"font, {glyphs.Length} glyphs");
        }
        return new DecodedErrorAsset($"'{node.GetPath()}' is tagged as a font but its glyph table was not found.");
    }

    public static IndexedPalette? ResolveAssembledPalette(FsNode node, VirtualFileSystem vfs, IndexedPalette rawPal)
    {
        IndexedPalette? assembled = vfs.ScenePaletteFor(node);
        if (assembled is null && rawPal.DefinedCount < IndexedPalette.Colors)
        {
            if (vfs.SharedPalette(IndexedPalette.Colors - rawPal.DefinedCount) is { } tail)
                assembled = rawPal.WithTail(tail);
        }
        return assembled;
    }
}
