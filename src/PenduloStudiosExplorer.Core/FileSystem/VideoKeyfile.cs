using System.Buffers.Binary;
using System.Text;

namespace PenduloStudiosExplorer.Core.FileSystem;

/// <summary>
/// <c>Datav/DATAVC00.&lt;nnn&gt;</c>. Supports two formats:
/// <list type="bullet">
///   <item><description>
///     <b>Bink keyfile</b> (standard <i>Runaway 1</i> / <i>2</i>): <c>u32 data_offset = 8 + N*15</c>,
///     <c>u32 N</c>, <c>N × 15</c>-byte filename records, <c>N × 2048</c>-byte header blocks.
///     Records and blocks are XOR-chained with seed <c>data_offset &amp; 0xFF</c>.
///   </description></item>
///   <item><description>
///     <b>CD release AVI keyfile</b> (<i>Runaway 1</i> CD <c>DATAVC00.001</c>): no header or filename
///     table — a flat sequence of 2048-byte records where <c>record[1024..2047]</c> matches the
///     1024-byte stub at offset 0 of the target <c>DATAV*</c> file and <c>record[0..1023]</c> stores
///     byte-wise sums so <c>original[i] = (record[i] - record[1024 + i]) &amp; 0xFF</c>.
///   </description></item>
/// </list>
/// </summary>
public sealed class VideoKeyfile
{
    public const int HeaderBytes = 1024;
    private const int RecordSize = 15;
    private const int BlockSize = 2048;

    private readonly Dictionary<string, byte[]> _headers;
    private readonly List<(byte[] Stub, byte[] Header)>? _aviRecords;

    private VideoKeyfile(Dictionary<string, byte[]> headers, byte seed)
    {
        _headers = headers;
        Seed = seed;
    }

    private VideoKeyfile(List<(byte[] Stub, byte[] Header)> aviRecords)
    {
        _headers = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        _aviRecords = aviRecords;
    }

    public byte Seed { get; }

    /// <summary>True when this is a <i>Runaway 1</i> CD release AVI keyfile (<c>DATAVC00.001</c>).</summary>
    public bool IsCdAvi => _aviRecords is not null;

    public int Count => _aviRecords?.Count ?? _headers.Count;

    /// <summary>Video file names (upper-case) the keyfile carries headers for (empty for stub-matched CD AVI keyfiles).</summary>
    public IEnumerable<string> Names => _headers.Keys;

    /// <summary>True for <c>DATAVC00.*</c>, the keyfile's own name.</summary>
    public static bool IsKeyfileName(string fileName) =>
        Path.GetFileNameWithoutExtension(fileName).Equals("DATAVC00", StringComparison.OrdinalIgnoreCase);

    /// <summary>Parses a keyfile. <see langword="null"/> if the bytes don't have the expected shape.</summary>
    public static VideoKeyfile? Parse(ReadOnlySpan<byte> keydata)
    {
        if (keydata.Length < 16)
            return null;

        uint dataOff = BinaryPrimitives.ReadUInt32LittleEndian(keydata);
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(keydata.Slice(4));
        if (n > 0 && n <= 100_000 && dataOff == 8 + n * RecordSize && keydata.Length == dataOff + n * BlockSize)
        {
            byte seed = (byte)(dataOff & 0xFF);
            var headers = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < n; i++)
            {
                byte[] rec = XorChainDecode(keydata.Slice(8 + i * RecordSize, RecordSize), seed);
                int nul = Array.IndexOf(rec, (byte)0, 0, 13);
                string name = Encoding.ASCII.GetString(rec, 0, nul < 0 ? 13 : nul).ToUpperInvariant();
                if (name.Length == 0)
                    continue;
                headers[name] = XorChainDecode(keydata.Slice((int)dataOff + i * BlockSize, HeaderBytes), seed);
            }

            return new VideoKeyfile(headers, seed);
        }

        // CD release AVI keyfile: flat sequence of 2048-byte records with no header or filename table.
        if (keydata.Length >= BlockSize && keydata.Length % BlockSize == 0)
        {
            int recordCount = keydata.Length / BlockSize;
            var records = new List<(byte[] Stub, byte[] Header)>(recordCount);
            bool anyRiffAvi = false;

            for (int r = 0; r < recordCount; r++)
            {
                ReadOnlySpan<byte> block = keydata.Slice(r * BlockSize, BlockSize);
                var header = new byte[HeaderBytes];
                for (int i = 0; i < HeaderBytes; i++)
                    header[i] = (byte)((block[i] - block[HeaderBytes + i]) & 0xFF);

                if (header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F' &&
                    header[8] == (byte)'A' && header[9] == (byte)'V' && header[10] == (byte)'I' && header[11] == (byte)' ')
                {
                    anyRiffAvi = true;
                }

                records.Add((block.Slice(HeaderBytes, HeaderBytes).ToArray(), header));
            }

            if (anyRiffAvi)
                return new VideoKeyfile(records);
        }

        return null;
    }

    public static VideoKeyfile? Load(string path) => Parse(File.ReadAllBytes(path));

    /// <summary>The restored 1024-byte header for <paramref name="videoFileName"/>, or <see langword="null"/> if the keyfile has none.</summary>
    public byte[]? HeaderFor(string videoFileName) =>
        _headers.TryGetValue(Path.GetFileName(videoFileName), out byte[]? h) ? h : null;

    /// <summary>The restored 1024-byte AVI header matching a 1024-byte replacement <paramref name="stub"/>, or <see langword="null"/>.</summary>
    public byte[]? HeaderForStub(ReadOnlySpan<byte> stub)
    {
        if (_aviRecords is null || stub.Length < HeaderBytes)
            return null;

        ReadOnlySpan<byte> prefix = stub[..HeaderBytes];
        foreach ((byte[] recStub, byte[] header) in _aviRecords)
        {
            if (recStub.AsSpan().SequenceEqual(prefix))
                return header;
        }
        return null;
    }

    /// <summary>Returns the restored 1024-byte header for a video file on disk (by filename for Bink, or by 1024-byte stub for CD AVI).</summary>
    public byte[]? HeaderForFile(string videoPath)
    {
        if (!IsCdAvi)
            return HeaderFor(videoPath);

        if (!File.Exists(videoPath))
            return null;

        Span<byte> stub = stackalloc byte[HeaderBytes];
        using FileStream fs = File.OpenRead(videoPath);
        if (fs.Length < HeaderBytes)
            return null;
        fs.ReadExactly(stub);
        return HeaderForStub(stub);
    }

    /// <summary>True when this keyfile can restore <paramref name="videoPath"/>.</summary>
    public bool CanRestore(string videoPath) => HeaderForFile(videoPath) is not null;

    /// <summary>Writes the restored video file: the decoded header followed by everything after the junk.</summary>
    public bool Restore(string videoPath, Stream output)
    {
        if (!File.Exists(videoPath))
            return false;

        using FileStream src = File.OpenRead(videoPath);
        if (src.Length < HeaderBytes)
            return false;

        byte[]? header;
        if (IsCdAvi)
        {
            Span<byte> stub = stackalloc byte[HeaderBytes];
            src.ReadExactly(stub);
            header = HeaderForStub(stub);
        }
        else
        {
            header = HeaderFor(videoPath);
        }

        if (header is null)
            return false;

        output.Write(header);
        src.Position = HeaderBytes;
        src.CopyTo(output);
        return true;
    }

    internal static byte[] XorChainDecode(ReadOnlySpan<byte> raw, byte seed)
    {
        var plain = new byte[raw.Length];
        if (raw.Length == 0)
            return plain;
        plain[0] = (byte)(raw[0] ^ seed);
        for (int i = 1; i < raw.Length; i++)
            plain[i] = (byte)(raw[i] ^ raw[i - 1]);
        return plain;
    }
}
