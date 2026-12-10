using System.Buffers.Binary;
using System.Text;

namespace PenduloStudiosExplorer.Core.Formats;

/// <summary>Metadata parsed from a RIFF AVI container (<c>avih</c> + video <c>strh</c>).</summary>
public readonly record struct AviVideoInfo(
    int Width,
    int Height,
    int TotalFrames,
    double Fps,
    string? VideoCodec);

public static class AviVideo
{
    public static bool IsAvi(ReadOnlySpan<byte> data) =>
        data.Length >= 12 &&
        data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F' &&
        data[8] == (byte)'A' && data[9] == (byte)'V' && data[10] == (byte)'I' && data[11] == (byte)' ';

    public static AviVideoInfo? TryParse(ReadOnlySpan<byte> data)
    {
        if (!IsAvi(data))
            return null;

        int width = 0, height = 0, totalFrames = 0;
        double fps = 0;
        string? codec = null;
        bool foundAvih = false;

        int pos = 12;
        int limit = Math.Min(data.Length, 4096);
        while (pos + 8 <= limit)
        {
            uint chunkId = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            int payloadStart = pos + 8;

            // "LIST" = 0x5453494C
            if (chunkId == 0x5453494Cu)
            {
                if (payloadStart + 4 > limit)
                    break;
                uint listType = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payloadStart, 4));
                // Descend into "hdrl" (0x6C726468) or "strl" (0x6C727473)
                if (listType is 0x6C726468u or 0x6C727473u)
                {
                    pos = payloadStart + 4;
                    continue;
                }
            }
            // "avih" = 0x68697661
            else if (chunkId == 0x68697661u && chunkSize >= 40 && payloadStart + 40 <= data.Length)
            {
                uint microSecPerFrame = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payloadStart, 4));
                totalFrames = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payloadStart + 16, 4)));
                width = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payloadStart + 32, 4));
                height = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payloadStart + 36, 4));
                fps = microSecPerFrame > 0 ? 1_000_000.0 / microSecPerFrame : 0;
                foundAvih = width > 0 && height > 0;
            }
            // "strh" = 0x68727473
            else if (chunkId == 0x68727473u && chunkSize >= 8 && payloadStart + 8 <= data.Length && codec is null)
            {
                // fccType == "vids" (0x73646976)
                if (BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payloadStart, 4)) == 0x73646976u)
                {
                    ReadOnlySpan<byte> fcc = data.Slice(payloadStart + 4, 4);
                    codec = Encoding.ASCII.GetString(fcc).TrimEnd('\0', ' ');
                }
            }

            long next = (long)payloadStart + chunkSize + (chunkSize & 1u);
            if (next <= pos || next > limit)
                break;
            pos = (int)next;
        }

        return foundAvih ? new AviVideoInfo(width, height, totalFrames, fps, codec) : new AviVideoInfo(0, 0, 0, 0, codec);
    }
}
