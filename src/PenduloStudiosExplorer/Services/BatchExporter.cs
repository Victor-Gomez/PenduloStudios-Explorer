using System.IO;
using PenduloStudiosExplorer.Core.FileSystem;
using PenduloStudiosExplorer.Core.Formats;

namespace PenduloStudiosExplorer.Services;

/// <summary>Progress event fired after each file has been considered (exported, skipped, or failed).</summary>
public sealed record BatchExportProgress(string RelativePath, BatchExportResult Result, int Index, int Total);

/// <summary>Per-file outcome from a batch export walk.</summary>
public enum BatchExportResult { Exported, SkippedUnsupported, Failed }

/// <summary>Summary of a completed batch export walk.</summary>
public sealed record BatchExportSummary(int ExportedCount, int SkippedCount, int FailedCount, IReadOnlyList<string> FailedPaths);

/// <summary>What the batch walk writes for each kind of entry.</summary>
/// <param name="AnimationFps">Frame rate stamped into the APNGs. The files store none.</param>
/// <param name="VoiceSampleRate">Sample rate assumed for voice lines.</param>
/// <param name="AnimationFrames">Also write one PNG per frame, in a folder next to the APNG.</param>
public sealed record BatchExportOptions(double AnimationFps, int VoiceSampleRate, bool AnimationFrames = false);

/// <summary>
/// Walks a subtree of the virtual file system and writes every entry it knows how to convert,
/// preserving the tree's folder hierarchy under an output root:
/// <list type="bullet">
///   <item><description>backgrounds and overlays → <c>.png</c> (overlays carry <c>_at_X_Y</c>, their screen position);</description></item>
///   <item><description>animations → <c>.png</c> APNG on the union bounding box, plus optionally <c>&lt;name&gt;_frames/frame_NNNN_xX_yY.png</c>;</description></item>
///   <item><description>music, ambient, cinematic and voice → <c>.wav</c>;</description></item>
///   <item><description>videos → restored <c>.bik</c>;</description></item>
///   <item><description>lip-sync tracks → <c>.txt</c>, one value per line;</description></item>
///   <item><description>everything else is skipped.</description></item>
/// </list>
/// A <c>manifest.json</c>-style summary is not written; the file names carry the positions instead.
/// </summary>
public static class BatchExporter
{
    public static BatchExportSummary ExportSubtree(
        FsNode root,
        VirtualFileSystem vfs,
        string outputDirectory,
        BatchExportOptions options,
        Action<BatchExportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(vfs);
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        ArgumentNullException.ThrowIfNull(options);

        Directory.CreateDirectory(outputDirectory);

        int exported = 0, skipped = 0, failed = 0;
        var failedPaths = new List<string>();
        var failedGate = new object();
        string rootPath = root.GetPath();

        List<FsNode> files = root.IsFile ? [root] : vfs.EnumerateFiles(root).ToList();
        int total = files.Count;
        int index = 0;

        // Pre-create destination directories once so parallel workers never race on CreateDirectory.
        var workItems = new List<(FsNode File, string RelativePath, string DestDir)>(files.Count);
        var createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (FsNode file in files)
        {
            string relativePath = RelativePath(rootPath, file.GetPath());
            int lastSlash = relativePath.LastIndexOf('\\');
            string relativeDir = lastSlash >= 0 ? relativePath[..lastSlash] : string.Empty;
            string destinationDir = Path.Combine(outputDirectory, SanitizeRelativePath(relativeDir));
            if (createdDirs.Add(destinationDir))
                Directory.CreateDirectory(destinationDir);
            workItems.Add((file, relativePath, destinationDir));
        }

        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 6),
        };

        Parallel.ForEach(workItems, parallelOptions, item =>
        {
            BatchExportResult result;
            try
            {
                result = ExportOne(item.File, vfs, item.DestDir, options);
            }
            catch (Exception ex)
            {
                Log.Exception($"Batch export '{item.File.GetPath()}'", ex);
                result = BatchExportResult.Failed;
            }

            switch (result)
            {
                case BatchExportResult.Exported: Interlocked.Increment(ref exported); break;
                case BatchExportResult.SkippedUnsupported: Interlocked.Increment(ref skipped); break;
                case BatchExportResult.Failed:
                    Interlocked.Increment(ref failed);
                    lock (failedGate)
                        failedPaths.Add(item.RelativePath);
                    break;
            }

            int completed = Interlocked.Increment(ref index);
            progress?.Invoke(new BatchExportProgress(item.RelativePath, result, completed, total));
        });

        return new BatchExportSummary(exported, skipped, failed, failedPaths);
    }

    /// <summary>The file name (without directory) an entry exports as, so single-item export and batch export agree.</summary>
    public static string ExportFileName(FsNode node)
    {
        ImageInfo? img = node.Image;
        return node.Kind switch
        {
            EntryKind.Background when img is not null => $"{node.Name}_{img.Width}x{img.Height}{(img.IsMask ? "_mask" : "")}.png",
            EntryKind.Mask when img is not null => $"{node.Name}_{img.Width}x{img.Height}_mask.png",
            EntryKind.Overlay when img is not null => $"{node.Name}_{img.Width}x{img.Height}_at_{img.X}_{img.Y}.png",
            EntryKind.Animation or EntryKind.CharacterAnimation or EntryKind.ActorAnimation => $"{node.Name}.png",
            EntryKind.Font => $"{node.Name}.png",
            EntryKind.Music or EntryKind.Ambient or EntryKind.Cinematic or EntryKind.Voice =>
                node.Audio?.Format == AudioFormat.Mp3 ? $"{node.Name}.mp3" : $"{node.Name}.wav",
            EntryKind.Video => Path.GetExtension(node.Name).Equals(".smk", StringComparison.OrdinalIgnoreCase)
                ? node.Name
                : node.VideoExtension is { } vext
                    ? (node.NodeType & FsNodeType.InArchive) != 0
                        ? $"{node.Name}{vext}"
                        : $"{Path.GetFileNameWithoutExtension(node.Name)}_{Path.GetExtension(node.Name).TrimStart('.')}{vext}"
                    : $"{Path.GetFileNameWithoutExtension(node.Name)}_{Path.GetExtension(node.Name).TrimStart('.')}.bik",
            EntryKind.Viseme or EntryKind.Dialogue or EntryKind.SceneTable => $"{node.Name}.txt",
            EntryKind.Savegame => $"{node.Name}.png",
            _ when (node.GameVersion == GameVersion.HollywoodMonsters)
                   && node.Size is >= IndexedPalette.MinBlockBytes and <= IndexedPalette.FullBlockBytes
                   && node.Size % IndexedPalette.BytesPerColor == 0 => $"{node.Name}_palette.png",
            _ when node.ArchivePath is not null
                   && ActorArchive.IsActorArchive(Path.GetFileName(node.ArchivePath), node.GameVersion ?? GameVersion.Runaway1)
                   && ActorArchive.FromDataSlot(node.EntryIndex) is not null => $"{node.Name}.png",
            _ => $"{node.Name}.bin",
        };
    }

    private static BatchExportResult ExportOne(FsNode file, VirtualFileSystem vfs, string destinationDir, BatchExportOptions options)
    {
        string name = SanitizeSegment(ExportFileName(file));
        string path = Path.Combine(destinationDir, name);
        bool indexed = vfs.GameVersion == GameVersion.HollywoodMonsters;

        switch (file.Kind)
        {
            case EntryKind.Background:
            {
                byte[] data = vfs.ReadBytes(file);
                if (PngDecoder.IsPng(data) && PngDecoder.Decode(data) is not null)
                {
                    File.WriteAllBytes(path, data);
                    return BatchExportResult.Exported;
                }
                if (AssetDecoder.DecodeBackground(file, vfs) is DecodedImageAsset bgImg)
                {
                    PngWriter.Write(bgImg.Image, path);
                    return BatchExportResult.Exported;
                }
                throw new InvalidDataException("not a background image");
            }

            case EntryKind.Mask:
            {
                if (AssetDecoder.DecodeMask(file, vfs) is DecodedImageAsset maskImg)
                {
                    PngWriter.Write(maskImg.Image, path);
                    return BatchExportResult.Exported;
                }
                throw new InvalidDataException("not a mask");
            }

            case EntryKind.Overlay:
            {
                byte[] data = vfs.ReadBytes(file);
                if (PngDecoder.IsPng(data) && PngDecoder.Decode(data) is not null)
                {
                    File.WriteAllBytes(path, data);
                    return BatchExportResult.Exported;
                }
                if (AssetDecoder.DecodeOverlay(file, vfs) is DecodedImageAsset ovImg)
                {
                    PngWriter.Write(ovImg.Image, path);
                    return BatchExportResult.Exported;
                }
                return BatchExportResult.Failed;
            }

            case EntryKind.Animation:
            {
                if (AssetDecoder.DecodeAnimation(file, vfs) is DecodedAnimationAsset anim)
                {
                    ExportAnimation(anim.Asset, path, options.AnimationFps, options.AnimationFrames);
                    return BatchExportResult.Exported;
                }
                throw new InvalidDataException("not a sprite animation or image package");
            }

            case EntryKind.CharacterAnimation:
            {
                if (AssetDecoder.DecodeCharacterAnimation(file, vfs) is DecodedAnimationAsset charAnim)
                {
                    ExportAnimation(charAnim.Asset, path, options.AnimationFps, options.AnimationFrames);
                    return BatchExportResult.Exported;
                }
                throw new InvalidDataException("not a character animation");
            }

            case EntryKind.ActorAnimation:
            {
                if (AssetDecoder.DecodeActorAnimation(file, vfs) is DecodedAnimationAsset actorAnim)
                {
                    ExportAnimation(actorAnim.Asset, path, options.AnimationFps, options.AnimationFrames);
                    return BatchExportResult.Exported;
                }
                throw new InvalidDataException("not an actor animation");
            }

            case EntryKind.Music:
            case EntryKind.Ambient:
            case EntryKind.Cinematic:
            case EntryKind.Voice:
            {
                AudioInfo pcm = file.Audio ?? VirtualFileSystem.AmbientPcm;
                using Stream src = vfs.OpenFile(file);
                using FileStream dst = File.Create(path);
                if (pcm.Format == AudioFormat.RawPcm)
                {
                    int rate = file.Kind == EntryKind.Voice ? options.VoiceSampleRate : pcm.SampleRate;
                    dst.Write(WavWriter.Header((int)Math.Min(src.Length, int.MaxValue), rate, pcm.Channels, pcm.BitsPerSample));
                }
                src.CopyTo(dst);
                return BatchExportResult.Exported;
            }

            case EntryKind.Video:
            {
                using FileStream dst = File.Create(path);
                return vfs.RestoreVideo(file, dst) ? BatchExportResult.Exported : BatchExportResult.Failed;
            }

            case EntryKind.Viseme:
            {
                File.WriteAllText(path, VisemeArchive.ToText(vfs.ReadBytes(file)));
                return BatchExportResult.Exported;
            }

            case EntryKind.Dialogue:
            {
                File.WriteAllText(path, file.Subtitle ?? "");
                return BatchExportResult.Exported;
            }


            case EntryKind.Font:
                switch (AssetDecoder.DecodeFont(file, vfs))
                {
                    case DecodedImageAsset fontImg:
                        PngWriter.Write(fontImg.Image, path);
                        return BatchExportResult.Exported;
                    case DecodedTextAsset fontTxt:
                        File.WriteAllText(Path.ChangeExtension(path, ".txt"), fontTxt.Text);
                        return BatchExportResult.Exported;
                    default:
                        return BatchExportResult.Failed;
                }

            case EntryKind.Savegame:
                if (AssetDecoder.DecodeSavegame(file, vfs) is DecodedImageAsset saveImg)
                {
                    PngWriter.Write(saveImg.Image, path);
                    return BatchExportResult.Exported;
                }
                return BatchExportResult.Failed;

            case EntryKind.SceneTable:
            {
                byte[] data = vfs.ReadBytes(file);
                File.WriteAllText(path, AssetDecoder.FormatSceneTableSummary(file, data));
                return BatchExportResult.Exported;
            }

            default:
                if (indexed && AssetDecoder.IsPaletteSized(file.Size))
                {
                    byte[] data = vfs.ReadBytes(file);
                    if (IndexedPalette.TryParse(data) is { } pal)
                    {
                        IndexedPalette? assembled = AssetDecoder.ResolveAssembledPalette(file, vfs, pal);
                        DecodedImage img = PaletteDecoder.RenderGrid(assembled ?? pal, definedCount: (assembled ?? pal).DefinedCount);
                        PngWriter.Write(img, path);
                        return BatchExportResult.Exported;
                    }
                }
                if (file.ArchivePath is not null
                    && ActorArchive.IsActorArchive(Path.GetFileName(file.ArchivePath), vfs.GameVersion)
                    && ActorArchive.FromDataSlot(file.EntryIndex) is not null
                    && AssetDecoder.DecodeActorAnimation(file, vfs) is DecodedAnimationAsset actorAnim2)
                {
                    ExportAnimation(actorAnim2.Asset, path, options.AnimationFps, options.AnimationFrames);
                    return BatchExportResult.Exported;
                }
                return BatchExportResult.SkippedUnsupported;
        }
    }

    /// <summary>
    /// Writes an animation as an APNG at <paramref name="apngPath"/> and, when asked, every frame as a
    /// cropped PNG named with its screen position in <c>&lt;stem&gt;_frames/</c> next to it. Empty frames
    /// get no file; the APNG keeps a 1×1 placeholder so numbering stays 1:1.
    /// </summary>
    public static (int Frames, int FramesWritten) ExportAnimation(IAnimationAsset asset, string apngPath, double fps, bool frames = false)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ApngWriter.Write(asset, apngPath, fps);

        int written = 0;
        if (frames)
        {
            string dir = Path.Combine(Path.GetDirectoryName(apngPath) ?? ".", Path.GetFileNameWithoutExtension(apngPath) + "_frames");
            written = ExportImageSequence(asset, dir);
        }
        return (asset.FrameCount, written);
    }

    /// <summary>Exports each frame of the animation as an individual PNG into <paramref name="dir"/>.</summary>
    public static int ExportImageSequence(IAnimationAsset asset, string dir, string prefix = "frame")
    {
        ArgumentNullException.ThrowIfNull(asset);
        Directory.CreateDirectory(dir);
        int written = 0;
        for (int i = 0; i < asset.FrameCount; i++)
        {
            SpriteFrame frame = asset.DecodeFrame(i);
            if (frame.Image is null)
                continue;
            PngWriter.Write(frame.Image, Path.Combine(dir, $"{prefix}_{i:0000}_x{frame.X}_y{frame.Y}.png"));
            written++;
        }
        return written;
    }

    /// <summary>Exports the animation as a packed sprite sheet PNG and accompanying JSON atlas.</summary>
    public static (int Frames, string PngPath, string JsonPath) ExportSpriteSheet(IAnimationAsset asset, string pngPath, double fps)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentException.ThrowIfNullOrEmpty(pngPath);
        SpriteSheetWriter.Write(asset, pngPath, fps);
        string jsonPath = Path.ChangeExtension(pngPath, ".json");
        return (asset.FrameCount, pngPath, jsonPath);
    }

    private static string RelativePath(string rootPath, string fullPath)
    {
        if (fullPath.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase))
        {
            string rel = fullPath[rootPath.Length..].TrimStart('\\');
            if (rel.Length > 0)
                return rel;
        }
        int lastSlash = fullPath.LastIndexOf('\\');
        return lastSlash >= 0 ? fullPath[(lastSlash + 1)..] : fullPath;
    }

    private static string SanitizeRelativePath(string relativePath)
    {
        if (string.IsNullOrEmpty(relativePath))
            return string.Empty;
        return string.Join(Path.DirectorySeparatorChar, relativePath.Split('\\', StringSplitOptions.RemoveEmptyEntries).Select(SanitizeSegment));
    }

    public static string SanitizeSegment(string segment)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var chars = segment.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0)
                chars[i] = '_';
        }
        string result = new string(chars).Trim();
        return result.Length == 0 ? "_" : result;
    }
}
