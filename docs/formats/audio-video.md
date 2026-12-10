# Audio and video

The engine stores music, sound effects, voice acting, and cutscene video across several dedicated archives and container formats.

## Audio formats

### 1. Raw PCM audio (*Runaway 1* & *Hollywood Monsters*)

All sound in *Runaway 1* and *Hollywood Monsters* is stored as headerless, uncompressed PCM audio:

#### Runaway 1
- **Music (`RESOURCE.M<nn>`)**: 16-bit signed stereo PCM at **16,000 Hz**.
- **Ambient & SFX (`RESOURCE.S<nn>`)**: 16-bit signed stereo PCM at **22,050 Hz**.
- **Cinematic audio (`RESOURCE.002`)**: 16-bit signed stereo PCM at **22,050 Hz**.
- **Voice acting (`DATAACA<0-6>.000`)**: 8-bit unsigned mono PCM at **16,000 Hz**.

#### Hollywood Monsters
- **Music & Cinematic audio** (`RESOURCE.M<nn>`, `RESOURCE.002`): 16-bit signed mono PCM at **11,025 Hz**.
- **Sound effects** (`RESOURCE.S<nn>`, `RESOURCE.001`): 8-bit unsigned mono PCM at **11,025 Hz**.
- **Voice acting** (`RESOURCE.004`): 8-bit unsigned mono PCM at **22,050 Hz** — twice the effect rate.
- **Resident sound effects** (`RESOURCE.000` entries `0x55`–`0x62`): the 14 effects that must be audible
  in every scene live in the tail of the global archive rather than in a sound bank, at the same 8-bit
  11,025 Hz shape. Several slots are byte-for-byte aliases of one another (`0x55`, `0x59` and `0x5d` are
  one sound; `0x57`, `0x5a`, `0x5e` and `0x61` another), which is how the engine's effect table addresses
  16 effect ids across 14 entries. The explorer plays and exports them like any other clip.

Voice is the one bank that runs at 22,050 Hz, so it carries its own PCM shape rather than sharing the
sound-effect one. And unlike *Runaway*'s voice lines, *Hollywood Monsters*' are not subject to the
adjustable voice sample rate in Settings: that setting exists because *Runaway* stores no rate at all.

No rate or channel count is stored anywhere. The streams are mono rather than interleaved stereo: the
autocorrelation of the 16-bit music decays smoothly from lag 1, which it would not do if consecutive
samples belonged to different channels. (Cinematics use Smacker `.smk` files rather than Bink data and keyfiles).

The rates were not obvious. `Monsters.exe` builds its `WAVEFORMATEX` at runtime rather than storing one,
so there is no structure to read off, and both 11,025 and 22,050 appear in the binary as bare constants.
Two independent checks settled them:

- **Sound effects: an embedded header.** One slot of `RESOURCE.S01` (offset 1,867,614, 25,572 bytes) was
  shipped as a complete RIFF/WAVE file rather than a bare stream, and its `fmt ` chunk states PCM, mono,
  **11,025 Hz, 8-bit**. It is the only self-describing audio in the game, and it describes the bank it
  sits in.
- **Music and voice: by ear.** Exporting the same bytes under both rates and listening is decisive for
  tempo and pitch: music is right at 11,025 Hz and plays at double tempo at 22,050, while voice is right
  at 22,050 Hz and drags at 11,025.

This matches the ScummVM `hollywood` engine, a separate work-in-progress reverse-engineering effort, which
reads music and effects as 11,025 Hz and Spanish speech as 22,050 Hz. Note that it reads the **Italian**
release's speech as 11,025 Hz 16-bit instead, so the voice rate may be per-release; the figures above were
checked against a Spanish install.

#### WAV encapsulation

To play or export raw PCM streams, the decoder synthesizes a standard 44-byte RIFF/WAVE header:

```text
0x00: "RIFF"
0x04: u32 (PayloadSize + 36)
0x08: "WAVE"
0x0C: "fmt "
0x10: u32 16                    -- format chunk size
0x14: u16 1                     -- PCM format code
0x16: u16 Channels              -- 1 (mono) or 2 (stereo)
0x18: u32 SampleRate            -- 16000 or 22050
0x1C: u32 ByteRate              -- SampleRate * Channels * (BitsPerSample / 8)
0x20: u16 BlockAlign            -- Channels * (BitsPerSample / 8)
0x22: u16 BitsPerSample         -- 8 or 16
0x24: "data"
0x28: u32 PayloadSize
0x2C: <raw PCM bytes>
```

### 2. MPEG-1 Audio Layer III / MP3 (*Runaway 2 & 3*)

Starting with *Runaway 2*, dialogue and music tracks are encoded as standard MP3 frames:
- Sync word: `0xFF 0xFB` or `0xFF 0xFA` (11-bit MPEG sync).
- Decoded in-process via NLayer or routed to LibVLC for streaming playback.

## Video formats

### 1. Bink Video (`.bik`)

Cutscenes in `Datav/` across *Runaway* 1, 2, 3, *The Next BIG Thing*, and *Yesterday* are standard RAD Game Tools Bink Video files ("BIKi" or "KB2" fourcc).

#### Header encryption and restoration

In *Runaway 1* and *Runaway 2*, the first 1024 bytes of every `DATAV*.<nnn>` file on disk are zeroed or filled with obfuscated dummy data to prevent direct opening with standard video players.

The real 1024-byte headers are packed in the encrypted `DATAVC00.<nnn>` keyfile (see [archives.md](archives.md)). The explorer restores the original `.bik` file in memory:

```csharp
byte[] restoredHeader = keyfile.GetHeader(videoFilename); // 1024 bytes
Stream videoStream = new ConcatenatedStream(
    new MemoryStream(restoredHeader),
    new SubStream(fileStream, offset: 1024)
);
```

Additional *Runaway 1* release variants (per ScummVM's `hollywood/runaway/video.cpp`):
- **CD releases (`DATAVC00.001`):** Cutscenes are **AVI (MSMPEG4v3)** rather than Bink, and headers are restored by subtracting the 1024-byte stub (`entry[i] - entry[1024 + i]`) rather than XOR-chaining.
- **Museum demo (`RESOURCE.D06`):** Embedded cutscenes use **TrueMotion 2A (TM2A)**.
- **GOG portrait movies:** Talking-head Bink clips have only an initial keyframe and retain the surrounding still frame; random-access seeking requires decoding from frame 0 or caching reference frames.

### 2. Smacker Video (`.smk` — *Hollywood Monsters*)

Cinematics and cutscenes in *Hollywood Monsters* (1997) are standard RAD Game Tools Smacker Video files (`.smk`, fourcc signatures `SMK2` or `SMK4`).

#### Header structure (104 bytes)

```text
0x00: u32 Signature          -- "SMK2" (0x324B4D53) or "SMK4" (0x344B4D53)
0x04: u32 Width              -- Frame width in pixels
0x08: u32 Height             -- Frame height in pixels
0x0C: u32 TotalFrames        -- Total frame count
0x10: i32 FrameRate          -- Frame rate parameter:
                                > 0: fps = 1000.0 / FrameRate (milliseconds per frame)
                                < 0: fps = 100000.0 / (-FrameRate)
                                = 0: fps = 10.0
0x14: u32 Flags              -- Bit 0: ring frame; Bits 1..7: audio track mask
0x18: u32 AudioSizes[7]      -- Compressed size of each audio stream
0x34: u32 TreesSize          -- Huffman trees section size
0x38: u32 MMapSize           -- Macroblock map size
0x3C: u32 MClrSize           -- Color map size
0x40: u32 FullSize           -- Full frame data size
0x44: u32 TypeSize           -- Frame type data size
0x48: u32 AudioRates[7]      -- Audio track format flags:
                                Bits 0..23: sample rate (e.g. 11025 or 22050 Hz)
                                Bit 26: 16-bit PCM (1) or 8-bit (0)
                                Bit 27: stereo (1) or mono (0)
0x64: u32 Dummy              -- Reserved padding
```

LibVLC's bundled `libavcodec`/`libavformat` natively demuxes and plays Smacker video and audio streams directly without external codecs.

## Decoders

- [`WavWriter`](../../src/PenduloStudiosExplorer.Core/Formats/WavWriter.cs)
- [`VideoKeyfile`](../../src/PenduloStudiosExplorer.Core/FileSystem/VideoKeyfile.cs)
- [`SmackerVideo`](../../src/PenduloStudiosExplorer.Core/Formats/SmackerVideo.cs)
- Tests: [`WriterTests`](../../tests/PenduloStudiosExplorer.Core.Tests/WriterTests.cs), [`HollywoodMonstersTests`](../../tests/PenduloStudiosExplorer.Core.Tests/HollywoodMonstersTests.cs)
