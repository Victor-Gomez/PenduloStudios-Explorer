using System.Buffers.Binary;
using PenduloStudiosExplorer.Core.FileSystem;

namespace PenduloStudiosExplorer.Core.Formats;

/// <summary>
/// The outlined fonts, which live in <c>RESOURCE.000</c> as a pair of slots: a glyph bitmap
/// and, in the slot immediately after it, a glyph table. See <c>docs/formats/global-data.md</c>.
/// <para>
/// The bitmap is one byte per pixel, <c>Width</c> bytes per row, <c>Height</c> rows, with no run-length
/// encoding and no scanline markers. A byte in <c>0x00..0x10</c> is an opaque shade on a 17-step ramp
/// from the outline colour (<c>0x00</c>) to the fill colour (<c>0x10</c>); <c>0x11</c> and <c>0x12</c>
/// are both transparent. The glyphs are outlined, not antialiased, so reading the byte as alpha throws
/// the outline away.
/// </para>
/// </summary>
public static class FontDecoder
{
    /// <summary>Size of one <i>Runaway 1</i> glyph record: <c>{ u16 Offset, u8 Top, u8 Height, u8 Width }</c>.</summary>
    public const int RecordSize = 5;

    /// <summary>
    /// Size of one <i>Runaway 2</i> / <i>Runaway 3</i> glyph record: <c>{ u32 Offset, u8 Top, u8 Height,
    /// u8 Width }</c>. Their bitmaps outgrew a 16-bit offset -- Runaway 3's largest is 107,900 bytes --
    /// so only the offset's width changed; everything else about the format is Runaway 1's.
    /// </summary>
    public const int RecordSizeLater = 7;

    /// <summary>Which of the two record sizes a game uses.</summary>
    public static int RecordSizeFor(GameVersion game) =>
        game is GameVersion.Runaway2 or GameVersion.Runaway3 or GameVersion.TheNextBigThing or GameVersion.Yesterday ? RecordSizeLater : RecordSize;

    /// <summary>The last opaque shade. <c>0x00</c> is pure outline, <see cref="FillShade"/> pure fill.</summary>
    public const byte FillShade = 0x10;

    /// <summary>Transparent contour band that hugs a glyph and contributes only to the left glyph's spacing.</summary>
    public const byte ContourSpaceCode = 0x11;

    /// <summary>Transparent outer space beyond the glyph contour.</summary>
    public const byte OuterSpaceCode = 0x12;

    /// <summary>Maximum horizontal overlap (in pixels) when contour-packing adjacent glyphs.</summary>
    public const int MaxContourOverlap = 5;

    /// <summary>Sentinel slot returned by character mapping for a space character.</summary>
    public const byte SpaceSlot = 254;

    /// <summary>Sentinel slot returned by character mapping when a release has no glyph for the character.</summary>
    public const byte UnsupportedSlot = 255;

    /// <summary><i>Runaway 1</i> release-specific font glyph table variants.</summary>
    public enum FontVariant
    {
        Spanish,
        MuseumDemo,
        English,
        FrenchItalian,
        CentralEuropean,
        GermanDemo,
    }

    /// <summary>One glyph's placement in the bitmap and on the line.</summary>
    /// <param name="Offset">Byte offset of the glyph's pixels in the bitmap.</param>
    /// <param name="Top">Blank rows above the glyph on its line.</param>
    public readonly record struct Glyph(int Offset, int Top, int Height, int Width);

    /// <summary>Reads a glyph table. The caller has already checked the length is a multiple of <paramref name="recordSize"/>.</summary>
    public static Glyph[] ReadGlyphTable(ReadOnlySpan<byte> table, int recordSize = RecordSize)
    {
        if (recordSize is not (RecordSize or RecordSizeLater))
            throw new ArgumentOutOfRangeException(nameof(recordSize));

        var glyphs = new Glyph[table.Length / recordSize];
        for (int i = 0; i < glyphs.Length; i++)
        {
            ReadOnlySpan<byte> r = table.Slice(i * recordSize, recordSize);
            int offset = recordSize == RecordSize
                ? BinaryPrimitives.ReadUInt16LittleEndian(r)
                : (int)BinaryPrimitives.ReadUInt32LittleEndian(r);
            glyphs[i] = new Glyph(offset, r[recordSize - 3], r[recordSize - 2], r[recordSize - 1]);
        }
        return glyphs;
    }

    /// <summary>
    /// Tells whether <paramref name="table"/> is the glyph table for a bitmap of
    /// <paramref name="bitmapSize"/> bytes. The records tile the bitmap exactly -- each one starts where
    /// the previous ended and the last ends on the bitmap's final byte -- which is the format check, and
    /// nothing else in the archive has been seen to satisfy it by accident.
    /// </summary>
    public static bool IsGlyphTable(ReadOnlySpan<byte> table, long bitmapSize, int recordSize = RecordSize)
    {
        if (table.Length == 0 || recordSize is not (RecordSize or RecordSizeLater)
            || table.Length % recordSize != 0 || bitmapSize <= 0)
        {
            return false;
        }

        long expected = 0;
        foreach (Glyph g in ReadGlyphTable(table, recordSize))
        {
            if (g.Width == 0 || g.Height == 0 || g.Offset != expected)
                return false;
            expected += (long)g.Width * g.Height;
        }

        return expected == bitmapSize;
    }

    /// <summary>The line height the table implies: the tallest <c>Top + Height</c>.</summary>
    public static int LineHeight(IReadOnlyList<Glyph> glyphs)
    {
        int h = 0;
        foreach (Glyph g in glyphs)
            h = Math.Max(h, g.Top + g.Height);
        return h;
    }

    /// <summary>
    /// Renders every glyph of a font onto one sheet, wrapping at <paramref name="maxWidth"/> pixels, each
    /// glyph sitting on its line at its own <c>Top</c>. Fill is drawn white, outline black, the shades in
    /// between interpolated; everything else is transparent.
    /// </summary>
    public static DecodedImage Decode(ReadOnlySpan<byte> bitmap, IReadOnlyList<Glyph> glyphs, int maxWidth = 640)
    {
        int lineHeight = LineHeight(glyphs);
        if (glyphs.Count == 0 || lineHeight == 0)
            return DecodedImage.Transparent(0, 0);

        // Lay the glyphs out first so the sheet can be sized to what they actually need.
        var placed = new (int X, int Y, Glyph G)[glyphs.Count];
        int x = 0, y = 0, used = 0;
        for (int i = 0; i < glyphs.Count; i++)
        {
            Glyph g = glyphs[i];
            if (x > 0 && x + g.Width > maxWidth)
            {
                x = 0;
                y += lineHeight + 1;
            }
            placed[i] = (x, y, g);
            x += g.Width + 1;
            used = Math.Max(used, x);
        }

        var image = DecodedImage.Transparent(Math.Max(1, Math.Min(used, maxWidth)), y + lineHeight);
        foreach ((int px, int py, Glyph g) in placed)
        {
            for (int row = 0; row < g.Height; row++)
            {
                int dy = py + g.Top + row;
                if (dy < 0 || dy >= image.Height)
                    continue;

                for (int col = 0; col < g.Width; col++)
                {
                    int src = g.Offset + row * g.Width + col;
                    if (src >= bitmap.Length)
                        continue;

                    byte shade = bitmap[src];
                    if (shade > FillShade)
                        continue;

                    int dx = px + col;
                    if (dx < 0 || dx >= image.Width)
                        continue;

                    byte v = (byte)(shade * 255 / FillShade);
                    int di = (dy * image.Width + dx) * 4;
                    image.Pixels[di] = v;
                    image.Pixels[di + 1] = v;
                    image.Pixels[di + 2] = v;
                    image.Pixels[di + 3] = 255;
                }
            }
        }

        return image;
    }

    /// <summary>
    /// Renders every glyph of a 24-bit outlined font (as found in Yesterday's <c>RESOURCE.FNT</c>) onto one sheet.
    /// Channel 0 and 2 encode outline alpha, channel 1 encodes fill alpha.
    /// </summary>
    public static DecodedImage DecodeRgb24(ReadOnlySpan<byte> bitmapRgb, IReadOnlyList<Glyph> glyphs, int maxWidth = 640)
    {
        int lineHeight = LineHeight(glyphs);
        if (glyphs.Count == 0 || lineHeight == 0)
            return DecodedImage.Transparent(0, 0);

        var placed = new (int X, int Y, Glyph G)[glyphs.Count];
        int x = 0, y = 0, used = 0;
        for (int i = 0; i < glyphs.Count; i++)
        {
            Glyph g = glyphs[i];
            if (x > 0 && x + g.Width > maxWidth)
            {
                x = 0;
                y += lineHeight + 1;
            }
            placed[i] = (x, y, g);
            x += g.Width + 1;
            used = Math.Max(used, x);
        }

        var image = DecodedImage.Transparent(Math.Max(1, Math.Min(used, maxWidth)), y + lineHeight);
        foreach ((int px, int py, Glyph g) in placed)
        {
            for (int row = 0; row < g.Height; row++)
            {
                int dy = py + g.Top + row;
                if (dy < 0 || dy >= image.Height)
                    continue;

                for (int col = 0; col < g.Width; col++)
                {
                    int src = g.Offset + (row * g.Width + col) * 3;
                    if (src + 2 >= bitmapRgb.Length)
                        continue;

                    int aOut = bitmapRgb[src];
                    int aBody = bitmapRgb[src + 1];
                    if (aOut == 0 && aBody == 0)
                        continue;

                    int aOutEff = (aOut * (255 - aBody)) / 255;
                    int aTotal = Math.Clamp(aBody + aOutEff, 0, 255);
                    byte rgb = aTotal > 0 ? (byte)((255 * aBody) / aTotal) : (byte)0;

                    int dx = px + col;
                    if (dx < 0 || dx >= image.Width)
                        continue;

                    int di = (dy * image.Width + dx) * 4;
                    image.Pixels[di] = rgb;
                    image.Pixels[di + 1] = rgb;
                    image.Pixels[di + 2] = rgb;
                    image.Pixels[di + 3] = (byte)aTotal;
                }
            }
        }

        return image;
    }

    /// <summary>Infers the <see cref="FontVariant"/> from a font's glyph count.</summary>
    public static FontVariant DetectVariant(int glyphCount) => glyphCount switch
    {
        117 => FontVariant.MuseumDemo,
        119 => FontVariant.Spanish,
        _ => FontVariant.FrenchItalian,
    };

    /// <summary>
    /// Maps a Unicode character to its <i>Runaway 1</i> glyph slot index, <see cref="SpaceSlot"/> (254)
    /// for space, or <see cref="UnsupportedSlot"/> (255) / fallback box when unmapped.
    /// </summary>
    public static byte MapChar(char ch, int glyphCount, FontVariant variant = FontVariant.FrenchItalian)
    {
        if (ch == ' ')
            return SpaceSlot;

        int slot = ch switch
        {
            >= 'A' and <= 'Z' => ch - 'A',
            >= 'a' and <= 'n' => 26 + (ch - 'a'),
            'ñ' => 40,
            >= 'o' and <= 'z' => 41 + (ch - 'o'),
            'á' => 53,
            'é' => 54,
            'í' => 55,
            'ó' => 56,
            'ú' => 57,
            >= '0' and <= '9' => 58 + (ch - '0'),
            '(' => 68,
            ')' => 69,
            '-' => 70,
            '+' => 71,
            '=' => 72,
            '<' => 73,
            '>' => 74,
            '/' => 75,
            '\\' => 76,
            '\'' => 77,
            ';' => 78,
            '.' => 79,
            ':' => 80,
            '"' => 81,
            '¡' => 82,
            '!' => 83,
            '¿' => 84,
            '?' => 85,
            'Ñ' => 86,
            '[' => 87,
            ']' => 88,
            '#' => 89,
            '´' => 90,
            '▶' => 91,
            '`' => 92,
            'ß' => 93,
            'Ç' => 94,
            'ç' => 95,
            'à' => 96,
            'è' => 97,
            'ì' => 98,
            'ò' => 99,
            'ù' => 100,
            'Á' => 101,
            'É' => 102,
            'Í' => 103,
            'Ó' => 104,
            'Ú' => 105,
            '©' => 106,
            '¯' => 107,
            'ü' => 108,
            'Ü' => 109,
            '«' => 110,
            '»' => 111,
            '$' => 112,
            '&' => 113,
            '®' => 114,
            '▲' => 115,
            '▼' => 116,
            '●' => 117,
            '@' => 118,
            _ => MapExtendedChar(ch, variant),
        };

        if (slot >= 0 && slot < glyphCount)
            return (byte)slot;

        // Museum demo (117) and Spanish (119) mark unsupported characters with 255 (no fallback glyph).
        if (variant is FontVariant.MuseumDemo or FontVariant.Spanish || glyphCount <= 119)
            return UnsupportedSlot;

        // English CD/GOG, French/Italian, Central European, and German demo place the missing-character box at the end.
        return (byte)(glyphCount - 1);
    }

    private static int MapExtendedChar(char ch, FontVariant variant) => variant switch
    {
        FontVariant.CentralEuropean => ch switch
        {
            'â' => 119, 'ê' => 120, 'î' => 121, 'ô' => 122, 'û' => 123,
            'Â' => 124, 'Ê' => 125, 'Î' => 126, 'Ô' => 127, 'Û' => 128,
            'ä' => 129, 'ö' => 130, 'Ä' => 131, 'Ö' => 132,
            'č' => 133, 'ď' => 134, 'ě' => 135, 'ň' => 136, 'ř' => 137,
            'š' => 138, 'ť' => 139, 'ů' => 140, 'ž' => 141,
            'Č' => 142, 'Ď' => 143, 'Ě' => 144, 'Ň' => 145, 'Ř' => 146,
            'Š' => 147, 'Ť' => 148, 'Ů' => 149, 'Ž' => 150,
            'ő' => 151, 'ű' => 152, 'Ő' => 153, 'Ű' => 154,
            'ą' => 155, 'ć' => 156, 'ę' => 157, 'ł' => 158, 'ń' => 159,
            'ś' => 160, 'ź' => 161, 'ż' => 162,
            'Ą' => 163, 'Ć' => 164, 'Ę' => 165, 'Ł' => 166, 'Ń' => 167,
            'Ś' => 168, 'Ź' => 169, 'Ż' => 170,
            _ => -1,
        },
        _ => ch switch
        {
            // French / Italian circumflexes, diaereses, ligatures, and German umlauts
            'â' => 119, 'ê' => 120, 'î' => 121, 'ô' => 122, 'û' => 123,
            'Â' => 124, 'Ê' => 125, 'Î' => 126, 'Ô' => 127, 'Û' => 128,
            'ë' => 129, 'ï' => 130, 'ÿ' => 131, 'Ë' => 132, 'Ï' => 133,
            'Œ' => 134, 'œ' => 135,
            'ä' => 136, 'ö' => 137, 'Ä' => 138, 'Ö' => 139,
            'À' => 140, 'È' => 141, 'Ì' => 142, 'Ò' => 143, 'Ù' => 144,
            'Ÿ' => 145, 'å' => 146, 'Å' => 147, 'æ' => 148, 'Æ' => 149,
            _ => -1,
        },
    };

    /// <summary>
    /// Maps a single-byte DOS code page character (CP852 for <see cref="FontVariant.CentralEuropean"/>,
    /// CP850 for all other variants) to its glyph slot index.
    /// </summary>
    public static byte MapDosByte(byte b, int glyphCount, FontVariant variant)
    {
        if (b == 0x20)
            return SpaceSlot;
        char ch = b < 0x80
            ? (char)b
            : variant == FontVariant.CentralEuropean
                ? Cp852High[b - 0x80]
                : Cp850High[b - 0x80];
        return ch == '\0' ? (variant is FontVariant.MuseumDemo or FontVariant.Spanish || glyphCount <= 119 ? UnsupportedSlot : (byte)(glyphCount - 1)) : MapChar(ch, glyphCount, variant);
    }

    /// <summary>Known <i>Hollywood Monsters</i> <c>MONSTERS.EXE</c> virtual addresses for the 256-byte character map.</summary>
    public static ReadOnlySpan<uint> MonstersExeCharMapVas => [0x004fe60cu, 0x00501540u, 0x00503ff8u];

    /// <summary>
    /// Reads the 256-byte character-to-glyph-slot lookup table from a <i>Hollywood Monsters</i>
    /// <c>MONSTERS.EXE</c> PE32 image at one of the known VAs (<c>0x004fe60c</c>, <c>0x00501540</c>,
    /// <c>0x00503ff8</c>), where <c>0xFE</c> denotes space and <c>0xFF</c> denotes an unsupported character.
    /// </summary>
    public static byte[]? TryReadMonstersExeCharMap(ReadOnlySpan<byte> exeBytes)
    {
        if (exeBytes.Length < 0x100 || exeBytes[0] != (byte)'M' || exeBytes[1] != (byte)'Z')
            return null;

        uint peOffset = BinaryPrimitives.ReadUInt32LittleEndian(exeBytes.Slice(0x3C, 4));
        if (peOffset > (uint)(exeBytes.Length - 24) ||
            exeBytes[(int)peOffset] != (byte)'P' || exeBytes[(int)peOffset + 1] != (byte)'E' ||
            exeBytes[(int)peOffset + 2] != 0 || exeBytes[(int)peOffset + 3] != 0)
        {
            return null;
        }

        ushort numSections = BinaryPrimitives.ReadUInt16LittleEndian(exeBytes.Slice((int)peOffset + 6, 2));
        ushort optHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(exeBytes.Slice((int)peOffset + 20, 2));
        int optStart = (int)peOffset + 24;
        if (optHeaderSize < 32 || optStart + optHeaderSize > exeBytes.Length)
            return null;

        uint imageBase = BinaryPrimitives.ReadUInt32LittleEndian(exeBytes.Slice(optStart + 28, 4));
        int secStart = optStart + optHeaderSize;
        if (secStart + numSections * 40 > exeBytes.Length)
            return null;

        foreach (uint va in MonstersExeCharMapVas)
        {
            if (va < imageBase)
                continue;
            uint rva = va - imageBase;

            for (int s = 0; s < numSections; s++)
            {
                int sh = secStart + s * 40;
                uint virtSize = BinaryPrimitives.ReadUInt32LittleEndian(exeBytes.Slice(sh + 8, 4));
                uint virtAddr = BinaryPrimitives.ReadUInt32LittleEndian(exeBytes.Slice(sh + 12, 4));
                uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(exeBytes.Slice(sh + 16, 4));
                uint rawOffset = BinaryPrimitives.ReadUInt32LittleEndian(exeBytes.Slice(sh + 20, 4));
                uint span = Math.Max(virtSize, rawSize);

                if (rva < virtAddr || rva >= virtAddr + span)
                    continue;

                long fileOff = rawOffset + (rva - virtAddr);
                if (fileOff < 0 || fileOff + 256 > exeBytes.Length)
                    continue;

                ReadOnlySpan<byte> candidate = exeBytes.Slice((int)fileOff, 256);
                if (IsValidMonstersCharMap(candidate))
                    return candidate.ToArray();
            }
        }

        return null;
    }

    private static bool IsValidMonstersCharMap(ReadOnlySpan<byte> map)
    {
        if (map.Length != 256 || map[0x20] != SpaceSlot)
            return false;

        for (int c = 'A'; c <= 'Z'; c++)
        {
            if (map[c] >= SpaceSlot)
                return false;
        }
        for (int c = '0'; c <= '9'; c++)
        {
            if (map[c] >= SpaceSlot)
                return false;
        }
        return true;
    }

    /// <summary>
    /// Renders single-byte encoded text (e.g. <i>Hollywood Monsters</i> CP850) using an explicit
    /// 256-byte character map (<c>0xFE</c> = space, <c>0xFF</c> = unsupported) and contour packing.
    /// </summary>
    public static DecodedImage RenderTextWithCharMap(
        ReadOnlySpan<byte> textBytes,
        ReadOnlySpan<byte> bitmap,
        IReadOnlyList<Glyph> glyphs,
        ReadOnlySpan<byte> charMap256,
        int spaceWidth = 6)
    {
        int lineHeight = LineHeight(glyphs);
        if (textBytes.IsEmpty || glyphs.Count == 0 || lineHeight == 0 || charMap256.Length < 256)
            return DecodedImage.Transparent(0, 0);

        int maxCanvasWidth = 0;
        var slots = new List<byte>(textBytes.Length);
        foreach (byte b in textBytes)
        {
            byte slot = charMap256[b];
            slots.Add(slot);
            if (slot == SpaceSlot)
                maxCanvasWidth += spaceWidth;
            else if (slot < glyphs.Count)
                maxCanvasWidth += glyphs[slot].Width;
        }

        if (maxCanvasWidth <= 0)
            return DecodedImage.Transparent(0, 0);

        return RenderSlots(slots, maxCanvasWidth, lineHeight, bitmap, glyphs, spaceWidth);
    }

    /// <summary>
    /// Renders <paramref name="text"/> onto a transparent BGRA32 image using <i>Runaway 1</i> contour
    /// packing: adjacent glyphs pack with up to <see cref="MaxContourOverlap"/> (5 px) of horizontal
    /// overlap, <see cref="ContourSpaceCode"/> (<c>0x11</c>) contributes only to the left glyph's
    /// spacing, and where two drawn glyphs overlap, the brighter shade value wins.
    /// </summary>
    public static DecodedImage RenderText(
        string text,
        ReadOnlySpan<byte> bitmap,
        IReadOnlyList<Glyph> glyphs,
        FontVariant variant = FontVariant.FrenchItalian,
        int spaceWidth = 6)
    {
        int lineHeight = LineHeight(glyphs);
        if (string.IsNullOrEmpty(text) || glyphs.Count == 0 || lineHeight == 0)
            return DecodedImage.Transparent(0, 0);

        // Worst-case width: sum of glyph widths + spaces.
        int maxCanvasWidth = 0;
        var slots = new List<byte>(text.Length);
        foreach (char ch in text)
        {
            byte slot = MapChar(ch, glyphs.Count, variant);
            slots.Add(slot);
            if (slot == SpaceSlot)
                maxCanvasWidth += spaceWidth;
            else if (slot < glyphs.Count)
                maxCanvasWidth += glyphs[slot].Width;
        }

        if (maxCanvasWidth <= 0)
            return DecodedImage.Transparent(0, 0);

        return RenderSlots(slots, maxCanvasWidth, lineHeight, bitmap, glyphs, spaceWidth);
    }

    private static DecodedImage RenderSlots(
        List<byte> slots,
        int maxCanvasWidth,
        int lineHeight,
        ReadOnlySpan<byte> bitmap,
        IReadOnlyList<Glyph> glyphs,
        int spaceWidth)
    {

        var canvas = new byte[lineHeight * maxCanvasWidth];
        Array.Fill(canvas, OuterSpaceCode);

        int cursorX = 0;
        int usedWidth = 0;
        bool hasPlacedGlyph = false;

        foreach (byte slot in slots)
        {
            if (slot == SpaceSlot)
            {
                cursorX += spaceWidth;
                hasPlacedGlyph = false;
                continue;
            }
            if (slot == UnsupportedSlot || slot >= glyphs.Count)
                continue;

            Glyph g = glyphs[slot];
            int overlap = 0;
            if (hasPlacedGlyph)
            {
                int maxTry = Math.Min(MaxContourOverlap, cursorX);
                for (int candidate = maxTry; candidate >= 1; candidate--)
                {
                    if (!CollidesWithLeft(canvas, maxCanvasWidth, lineHeight, cursorX - candidate, bitmap, g))
                    {
                        overlap = candidate;
                        break;
                    }
                }
            }

            int placeX = cursorX - overlap;
            for (int row = 0; row < g.Height; row++)
            {
                int dy = g.Top + row;
                if (dy < 0 || dy >= lineHeight)
                    continue;

                for (int col = 0; col < g.Width; col++)
                {
                    int src = g.Offset + row * g.Width + col;
                    if (src >= bitmap.Length)
                        continue;

                    byte shade = bitmap[src];
                    int dx = placeX + col;
                    if (dx < 0 || dx >= maxCanvasWidth)
                        continue;

                    int ci = dy * maxCanvasWidth + dx;
                    if (shade <= FillShade)
                    {
                        // Brighter shade wins when two drawn glyphs overlap.
                        if (canvas[ci] > FillShade || shade > canvas[ci])
                            canvas[ci] = shade;
                    }
                    else if (shade == ContourSpaceCode && canvas[ci] == OuterSpaceCode)
                    {
                        // 0x11 contributes only to the left glyph's spacing.
                        canvas[ci] = ContourSpaceCode;
                    }
                }
            }

            cursorX = placeX + g.Width;
            usedWidth = Math.Max(usedWidth, cursorX);
            hasPlacedGlyph = true;
        }

        int finalWidth = Math.Max(1, usedWidth);
        var image = DecodedImage.Transparent(finalWidth, lineHeight);
        for (int y = 0; y < lineHeight; y++)
        {
            for (int x = 0; x < finalWidth; x++)
            {
                byte shade = canvas[y * maxCanvasWidth + x];
                if (shade > FillShade)
                    continue;

                byte v = (byte)(shade * 255 / FillShade);
                int di = (y * finalWidth + x) * 4;
                image.Pixels[di] = v;
                image.Pixels[di + 1] = v;
                image.Pixels[di + 2] = v;
                image.Pixels[di + 3] = 255;
            }
        }

        return image;
    }

    private static bool CollidesWithLeft(
        ReadOnlySpan<byte> canvas,
        int canvasWidth,
        int canvasHeight,
        int placeX,
        ReadOnlySpan<byte> bitmap,
        Glyph rightGlyph)
    {
        for (int row = 0; row < rightGlyph.Height; row++)
        {
            int dy = rightGlyph.Top + row;
            if (dy < 0 || dy >= canvasHeight)
                continue;

            for (int col = 0; col < rightGlyph.Width; col++)
            {
                int src = rightGlyph.Offset + row * rightGlyph.Width + col;
                if (src >= bitmap.Length)
                    continue;

                // Only opaque pixels of the right glyph are tested; 0x11 does not contribute to right spacing.
                if (bitmap[src] > FillShade)
                    continue;

                int dx = placeX + col;
                if (dx < 0 || dx >= canvasWidth)
                    continue;

                // Left glyph's opaque pixels (0x00..0x10) AND its 0x11 contour band block placement.
                if (canvas[dy * canvasWidth + dx] <= ContourSpaceCode)
                    return true;
            }
        }
        return false;
    }

    private static readonly char[] Cp850High =
    [
        'Ç', 'ü', 'é', 'â', 'ä', 'à', 'å', 'ç', 'ê', 'ë', 'è', 'ï', 'î', 'ì', 'Ä', 'Å',
        'É', 'æ', 'Æ', 'ô', 'ö', 'ò', 'û', 'ù', 'ÿ', 'Ö', 'Ü', 'ø', '£', 'Ø', '×', 'ƒ',
        'á', 'í', 'ó', 'ú', 'ñ', 'Ñ', 'ª', 'º', '¿', '®', '¬', '½', '¼', '¡', '«', '»',
        '░', '▒', '▓', '│', '┤', 'Á', 'Â', 'À', '©', '╣', '║', '╗', '╝', '¢', '¥', '┐',
        '└', '┴', '┬', '├', '─', '┼', 'ã', 'Ã', '╚', '╔', '╩', '╦', '╠', '═', '╬', '¤',
        'ð', 'Ð', 'Ê', 'Ë', 'È', 'ı', 'Í', 'Î', 'Ï', '┘', '┌', '█', '▄', '¦', 'Ì', '▀',
        'Ó', 'ß', 'Ô', 'Ò', 'õ', 'Õ', 'µ', 'þ', 'Þ', 'Ú', 'Û', 'Ù', 'ý', 'Ý', '¯', '´',
        '\u00AD', '±', '‗', '¾', '¶', '§', '÷', '¸', '°', '¨', '·', '¹', '³', '²', '■', '\u00A0',
    ];

    private static readonly char[] Cp852High =
    [
        'Ç', 'ü', 'é', 'â', 'ä', 'ů', 'ć', 'ç', 'ł', 'ë', 'Ő', 'ő', 'î', 'Ź', 'Ä', 'Ć',
        'É', 'Ĺ', 'ĺ', 'ô', 'ö', 'Ľ', 'ľ', 'Ś', 'ś', 'Ö', 'Ü', 'Ť', 'ť', 'Ł', '×', 'č',
        'á', 'í', 'ó', 'ú', 'Ą', 'ą', 'Ž', 'ž', 'Ę', 'ę', '¬', 'ź', 'Č', 'ş', '«', '»',
        '░', '▒', '▓', '│', '┤', 'Á', 'Â', 'Ě', 'Ş', '╣', '║', '╗', '╝', 'Ż', 'ż', '┐',
        '└', '┴', '┬', '├', '─', '┼', 'Ă', 'ă', '╚', '╔', '╩', '╦', '╠', '═', '╬', '¤',
        'đ', 'Đ', 'Ď', 'Ë', 'ď', 'Ň', 'Í', 'Î', 'ě', '┘', '┌', '█', '▄', 'Ţ', 'Ů', '▀',
        'Ó', 'ß', 'Ô', 'Ń', 'ń', 'ň', 'Š', 'š', 'Ŕ', 'Ú', 'ŕ', 'Ű', 'ý', 'Ý', 'ţ', '´',
        '\u00AD', '˝', '˛', 'ˇ', '˘', '§', '÷', '¸', '°', '¨', '˙', 'ű', 'Ř', 'ř', '■', '\u00A0',
    ];
}

