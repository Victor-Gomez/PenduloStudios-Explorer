using System.Buffers.Binary;
using System.Text;

namespace PenduloStudiosExplorer.Core.Formats;

/// <summary>
/// Metadata parsed from a RAD Game Tools Bink Video header (<c>BIKb</c>–<c>BIKi</c>, <c>KB2*</c>),
/// including keyframe-table inspection for single-keyframe GOG portrait clips.
/// </summary>
public readonly record struct BinkVideoInfo(
    string Signature,
    int Width,
    int Height,
    int FrameCount,
    double Fps,
    int AudioTrackCount,
    int KeyframeCount,
    bool KeyframeCountKnown)
{
    /// <summary>
    /// True when the clip has multiple frames and only frame 0 (or zero frames) is marked as a keyframe,
    /// such as GOG talking-head portrait movies that retain the surrounding still frame.
    /// </summary>
    public bool IsSingleKeyframe => FrameCount > 1 && KeyframeCountKnown && KeyframeCount <= 1;
}

public static class BinkVideo
{
    public const int MinHeaderSize = 44;

    public static BinkVideoInfo? TryParse(ReadOnlySpan<byte> data)
    {
        if (data.Length < MinHeaderSize)
            return null;

        bool isBik = data[0] == (byte)'B' && data[1] == (byte)'I' && data[2] == (byte)'K'
            && data[3] is (byte)'b' or (byte)'f' or (byte)'g' or (byte)'h' or (byte)'i';
        bool isKb2 = data[0] == (byte)'K' && data[1] == (byte)'B' && data[2] == (byte)'2';
        if (!isBik && !isKb2)
            return null;

        string sig = Encoding.ASCII.GetString(data[..4]);
        uint frameCount = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(8, 4));
        uint width = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(20, 4));
        uint height = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(24, 4));
        uint fpsNum = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(28, 4));
        uint fpsDen = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(32, 4));
        uint audioTracks = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(40, 4));

        if (frameCount == 0 || frameCount > 10_000_000 || width == 0 || width > 16_384 || height == 0 || height > 16_384 || audioTracks > 64)
            return null;

        double fps = fpsDen > 0 ? (double)fpsNum / fpsDen : 0;

        // BIKb has 4 extra header bytes before audio tracks; BIKf..BIKi and KB2 start audio tracks at offset 44.
        int audioOffset = data[3] == (byte)'b' && isBik ? 48 : 44;
        long frameTableOffset = audioOffset + (long)audioTracks * 12;
        long neededForAllFrames = frameTableOffset + (long)frameCount * 4;

        int keyframeCount = 0;
        bool keyframeCountKnown = false;
        if (frameTableOffset >= 0 && neededForAllFrames <= data.Length)
        {
            keyframeCountKnown = true;
            for (int i = 0; i < (int)frameCount; i++)
            {
                uint off = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice((int)frameTableOffset + i * 4, 4));
                if ((off & 1u) != 0)
                    keyframeCount++;
            }
        }

        return new BinkVideoInfo(sig, (int)width, (int)height, (int)frameCount, fps, (int)audioTracks, keyframeCount, keyframeCountKnown);
    }
}
