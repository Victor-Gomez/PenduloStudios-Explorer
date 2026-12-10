using PenduloStudiosExplorer.Core.FileSystem;
using PenduloStudiosExplorer.Core.Formats;
using Xunit;
using static PenduloStudiosExplorer.Core.Tests.SyntheticAssets;

namespace PenduloStudiosExplorer.Core.Tests;

public class FontDecoderTests
{
    private static readonly (byte Top, byte Height, byte Width)[] Glyphs =
    [
        (5, 12, 9),
        (3, 14, 11),
        (5, 12, 6),
    ];

    [Fact]
    public void ReadsTheRecordsOfAGlyphTable()
    {
        FontDecoder.Glyph[] glyphs = FontDecoder.ReadGlyphTable(GlyphTable(Glyphs));

        Assert.Equal(3, glyphs.Length);
        Assert.Equal(new FontDecoder.Glyph(0, 5, 12, 9), glyphs[0]);
        Assert.Equal(new FontDecoder.Glyph(9 * 12, 3, 14, 11), glyphs[1]);
        Assert.Equal(new FontDecoder.Glyph(9 * 12 + 11 * 14, 5, 12, 6), glyphs[2]);
    }

    [Fact]
    public void AcceptsATableWhoseRecordsTileTheBitmapExactly()
    {
        byte[] table = GlyphTable(Glyphs);
        byte[] bitmap = FontBitmap(Glyphs);

        Assert.True(FontDecoder.IsGlyphTable(table, bitmap.Length));

        // One byte either way and the records no longer end on the bitmap's last byte.
        Assert.False(FontDecoder.IsGlyphTable(table, bitmap.Length - 1));
        Assert.False(FontDecoder.IsGlyphTable(table, bitmap.Length + 1));
    }

    [Fact]
    public void ReadsRunaway2sWiderRecordsToTheSameGlyphs()
    {
        // Runaway 2 and 3 widened the offset to 32 bits -- their bitmaps outgrew 64 KB -- and changed
        // nothing else, so the same table describes the same glyphs either way.
        const int later = FontDecoder.RecordSizeLater;
        Assert.Equal(later, FontDecoder.RecordSizeFor(GameVersion.Runaway2));
        Assert.Equal(later, FontDecoder.RecordSizeFor(GameVersion.Runaway3));
        Assert.Equal(FontDecoder.RecordSize, FontDecoder.RecordSizeFor(GameVersion.Runaway1));

        byte[] table = GlyphTable(Glyphs, later);
        byte[] bitmap = FontBitmap(Glyphs);

        Assert.True(FontDecoder.IsGlyphTable(table, bitmap.Length, later));
        Assert.Equal(FontDecoder.ReadGlyphTable(GlyphTable(Glyphs)), FontDecoder.ReadGlyphTable(table, later));

        // The two record sizes do not accept each other's tables.
        Assert.False(FontDecoder.IsGlyphTable(table, bitmap.Length));
        Assert.False(FontDecoder.IsGlyphTable(GlyphTable(Glyphs), bitmap.Length, later));
    }

    [Fact]
    public void RejectsWhatIsNotATable()
    {
        Assert.False(FontDecoder.IsGlyphTable([], 0));
        // A length that is not a whole number of records.
        Assert.False(FontDecoder.IsGlyphTable(new byte[7], 100));
        // Records that all start at zero: they do not chain.
        Assert.False(FontDecoder.IsGlyphTable(new byte[10], 100));
    }

    [Fact]
    public void LineHeightIsTheTallestTopPlusHeight()
    {
        Assert.Equal(17, FontDecoder.LineHeight(FontDecoder.ReadGlyphTable(GlyphTable(Glyphs))));
    }

    [Fact]
    public void DrawsOutlineAndFillAsSeparateColours()
    {
        byte[] table = GlyphTable(Glyphs);
        byte[] bitmap = FontBitmap(Glyphs);

        DecodedImage image = FontDecoder.Decode(bitmap, FontDecoder.ReadGlyphTable(table));

        Assert.Equal(17, image.Height);
        // The first glyph is 9 wide at top 5: its transparent border, opaque outline ring and fill.
        Assert.Equal((0, 0, 0, 0), Pixel(image, 0, 5));
        Assert.Equal((0, 0, 0, 255), Pixel(image, 1, 6));
        Assert.Equal((255, 255, 255, 255), Pixel(image, 4, 11));
    }

    [Fact]
    public void WrapsTheSheetAtTheGivenWidth()
    {
        byte[] table = GlyphTable(Glyphs);
        byte[] bitmap = FontBitmap(Glyphs);

        DecodedImage narrow = FontDecoder.Decode(bitmap, FontDecoder.ReadGlyphTable(table), maxWidth: 12);

        Assert.True(narrow.Width <= 12);
        // Three glyphs, none of which fits beside another, so three lines of 17 plus the gaps.
        Assert.Equal(17 * 3 + 2, narrow.Height);
    }

    [Fact]
    public void MapChar_HandlesInternationalReleaseVariants()
    {
        // Museum demo (117) and Spanish (119) mark unsupported characters with 255 (no fallback glyph).
        Assert.Equal(FontDecoder.UnsupportedSlot, FontDecoder.MapChar('Œ', 117, FontDecoder.FontVariant.MuseumDemo));
        Assert.Equal(FontDecoder.UnsupportedSlot, FontDecoder.MapChar('Œ', 119, FontDecoder.FontVariant.Spanish));
        Assert.Equal(FontDecoder.UnsupportedSlot, FontDecoder.MapChar('@', 117, FontDecoder.FontVariant.MuseumDemo));
        Assert.Equal(118, FontDecoder.MapChar('@', 119, FontDecoder.FontVariant.Spanish));

        // English CD/GOG & French/Italian use the fallback box at the end (180 for 181 glyphs).
        Assert.Equal(180, FontDecoder.MapChar('Ж', 181, FontDecoder.FontVariant.English));
        Assert.Equal(134, FontDecoder.MapChar('Œ', 181, FontDecoder.FontVariant.FrenchItalian));
        Assert.Equal(135, FontDecoder.MapChar('œ', 181, FontDecoder.FontVariant.FrenchItalian));

        // Czech/Hungarian/Polish (DOS 852) and German demo (DOS 850, 254 for space).
        Assert.Equal(133, FontDecoder.MapChar('č', 181, FontDecoder.FontVariant.CentralEuropean));
        Assert.Equal(158, FontDecoder.MapDosByte(0x88, 181, FontDecoder.FontVariant.CentralEuropean)); // 'ł' in CP852
        Assert.Equal(FontDecoder.SpaceSlot, FontDecoder.MapDosByte(0x20, 181, FontDecoder.FontVariant.GermanDemo));
        Assert.Equal(108, FontDecoder.MapDosByte(0x81, 181, FontDecoder.FontVariant.GermanDemo)); // 'ü' in CP850
    }

    [Fact]
    public void RenderText_PacksContoursUpTo5Px_AndRespectsLeft0x11Spacing()
    {
        // Glyph 0 ('A'): 8x4. Row 0 has ink at cols 0..1 and 0x11 at col 2; rows 1..3 are empty (0x12).
        // Glyph 1 ('B'): 8x4. Row 0..2 are empty (0x12); row 3 has ink at cols 0..7.
        // Because rows don't intersect, 'B' can pack left by the maximum 5 px!
        var g0 = new byte[8 * 4];
        Array.Fill(g0, FontDecoder.OuterSpaceCode);
        g0[0] = 0x10; g0[1] = 0x10; g0[2] = FontDecoder.ContourSpaceCode;

        var g1 = new byte[8 * 4];
        Array.Fill(g1, FontDecoder.OuterSpaceCode);
        for (int c = 0; c < 8; c++)
            g1[3 * 8 + c] = 0x10;

        byte[] bitmap = [.. g0, .. g1];
        var glyphs = new FontDecoder.Glyph[]
        {
            new(0, 0, 4, 8),
            new(g0.Length, 0, 4, 8),
        };

        DecodedImage rendered = FontDecoder.RenderText("AB", bitmap, glyphs);
        // 8 + 8 - 5 = 11 px wide (5 px contour overlap)
        Assert.Equal(11, rendered.Width);
        Assert.Equal(4, rendered.Height);

        // Now test 0x11 left-only spacing: put 0x11 on row 3 of glyph 0 at col 7,
        // and 0x11 on row 3 of glyph 1 at col 0 (which should NOT block).
        g0[3 * 8 + 7] = FontDecoder.ContourSpaceCode;
        g1[3 * 8 + 0] = FontDecoder.ContourSpaceCode; // right glyph's 0x11 doesn't block
        bitmap = [.. g0, .. g1];

        DecodedImage with0x11 = FontDecoder.RenderText("AB", bitmap, glyphs);
        // Col 7 of g0 has 0x11, so g1's ink at col 1 cannot overlap col 7 -> max overlap is 1 px (col 0 of g1 is 0x11).
        Assert.Equal(15, with0x11.Width);
    }
}
