using System.Buffers.Binary;
using System.Text;

namespace NewPlayer.Services;

public sealed record AudioTagMetadata(
    string Title,
    string Artist,
    string Album,
    int TrackNumber,
    string? Lyrics,
    byte[]? CoverBytes);

/// <summary>
/// Pure-C# streaming audio metadata & embedded album artwork writer.
/// Supports ID3v2.3 (MP3) and Vorbis Comment + Picture metadata blocks (FLAC)
/// without loading the full audio payload into RAM.
/// </summary>
public static class AudioTagWriter
{
    public static async Task WriteTagsAsync(string filePath, AudioTagMetadata meta, CancellationToken ct = default)
    {
        if (!File.Exists(filePath)) return;
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".flac")
            await WriteFlacTagsAsync(filePath, meta, ct);
        else if (ext == ".mp3")
            await WriteMp3Id3v23TagsAsync(filePath, meta, ct);
    }

    // =========================================================================
    // FLAC: STREAMINFO + preserved blocks + VORBIS_COMMENT (4) + PICTURE (6) + PADDING (1) + streamed audio frames
    // =========================================================================
    private static async Task WriteFlacTagsAsync(string filePath, AudioTagMetadata meta, CancellationToken ct)
    {
        var tempPath = filePath + ".tagging";
        try
        {
            await using (var src = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            {
                var magic = new byte[4];
                if (await ReadExactAsync(src, magic, ct) < 4 ||
                    magic[0] != 'f' || magic[1] != 'L' || magic[2] != 'a' || magic[3] != 'C')
                {
                    return; // Not a standard FLAC container
                }

                var preservedBlocks = new List<(byte Type, byte[] Data)>();
                bool isLast = false;
                var header = new byte[4];

                while (!isLast)
                {
                    if (await ReadExactAsync(src, header, ct) < 4) return;
                    isLast = (header[0] & 0x80) != 0;
                    byte blockType = (byte)(header[0] & 0x7F);
                    int len = (header[1] << 16) | (header[2] << 8) | header[3];
                    if (len < 0 || len > 32 * 1024 * 1024) return;

                    // Drop old PADDING (1), VORBIS_COMMENT (4), PICTURE (6) so we write fresh ones
                    if (blockType is 1 or 4 or 6)
                    {
                        src.Seek(len, SeekOrigin.Current);
                    }
                    else
                    {
                        var payload = new byte[len];
                        if (len > 0 && await ReadExactAsync(src, payload, ct) < len) return;
                        preservedBlocks.Add((blockType, payload));
                    }
                }

                var newBlocks = new List<(byte Type, byte[] Data)>();
                // STREAMINFO (type 0) MUST come first per FLAC specification
                foreach (var b in preservedBlocks.Where(x => x.Type == 0))
                    newBlocks.Add(b);
                foreach (var b in preservedBlocks.Where(x => x.Type != 0))
                    newBlocks.Add(b);

                newBlocks.Add((4, BuildVorbisCommentBlock(meta)));

                if (meta.CoverBytes is { Length: > 16 } cover)
                    newBlocks.Add((6, BuildFlacPictureBlock(cover)));

                // Trailing 4KB padding for future tag edits
                newBlocks.Add((1, new byte[4096]));
                newBlocks.RemoveAll(b => b.Data.Length > 0xFFFFFF); // FLAC 24-bit block length limit (16MB)

                await using var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await dst.WriteAsync(magic, ct);

                for (int i = 0; i < newBlocks.Count; i++)
                {
                    var (type, data) = newBlocks[i];
                    bool last = i == newBlocks.Count - 1;
                    var bh = new byte[4];
                    bh[0] = (byte)((last ? 0x80 : 0x00) | (type & 0x7F));
                    bh[1] = (byte)((data.Length >> 16) & 0xFF);
                    bh[2] = (byte)((data.Length >> 8) & 0xFF);
                    bh[3] = (byte)(data.Length & 0xFF);
                    await dst.WriteAsync(bh, ct);
                    if (data.Length > 0)
                        await dst.WriteAsync(data, ct);
                }

                // Stream all audio frames untouched
                await src.CopyToAsync(dst, 81920, ct);
            }

            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static byte[] BuildVorbisCommentBlock(AudioTagMetadata meta)
    {
        using var ms = new MemoryStream();
        WriteLittleEndianString(ms, "NewPlayer");

        var comments = new List<string>();
        if (!string.IsNullOrWhiteSpace(meta.Title)) comments.Add($"TITLE={meta.Title}");
        if (!string.IsNullOrWhiteSpace(meta.Artist))
        {
            comments.Add($"ARTIST={meta.Artist}");
            comments.Add($"ALBUMARTIST={meta.Artist}");
        }
        if (!string.IsNullOrWhiteSpace(meta.Album)) comments.Add($"ALBUM={meta.Album}");
        if (meta.TrackNumber > 0) comments.Add($"TRACKNUMBER={meta.TrackNumber}");
        if (!string.IsNullOrWhiteSpace(meta.Lyrics)) comments.Add($"LYRICS={meta.Lyrics}");

        Span<byte> countBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(countBuf, (uint)comments.Count);
        ms.Write(countBuf);

        foreach (var c in comments)
            WriteLittleEndianString(ms, c);

        return ms.ToArray();
    }

    private static void WriteLittleEndianString(Stream s, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, (uint)bytes.Length);
        s.Write(lenBuf);
        s.Write(bytes);
    }

    private static byte[] BuildFlacPictureBlock(byte[] coverBytes)
    {
        var (mime, width, height) = DetectImageInfo(coverBytes);
        var mimeBytes = Encoding.ASCII.GetBytes(mime);
        var descBytes = Encoding.UTF8.GetBytes("Cover");

        using var ms = new MemoryStream(coverBytes.Length + 64);
        WriteUInt32BE(ms, 3); // Picture type 3 = Cover (front)
        WriteUInt32BE(ms, (uint)mimeBytes.Length);
        ms.Write(mimeBytes);
        WriteUInt32BE(ms, (uint)descBytes.Length);
        ms.Write(descBytes);
        WriteUInt32BE(ms, (uint)width);
        WriteUInt32BE(ms, (uint)height);
        WriteUInt32BE(ms, 24); // Color depth
        WriteUInt32BE(ms, 0);  // Indexed colors
        WriteUInt32BE(ms, (uint)coverBytes.Length);
        ms.Write(coverBytes);
        return ms.ToArray();
    }

    // =========================================================================
    // MP3: Strip old ID3v2 header, prepend ID3v2.3 (UTF-16LE BOM) + APIC + USLT + streamed MP3 audio frames
    // =========================================================================
    private static async Task WriteMp3Id3v23TagsAsync(string filePath, AudioTagMetadata meta, CancellationToken ct)
    {
        var tempPath = filePath + ".tagging";
        try
        {
            var id3Bytes = BuildId3v23Tag(meta);

            await using (var src = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            {
                var header = new byte[10];
                int read = await ReadExactAsync(src, header, ct);
                if (read == 10 && header[0] == 'I' && header[1] == 'D' && header[2] == '3')
                {
                    int tagSize = ((header[6] & 0x7F) << 21)
                                | ((header[7] & 0x7F) << 14)
                                | ((header[8] & 0x7F) << 7)
                                | (header[9] & 0x7F);
                    bool hasFooter = (header[5] & 0x10) != 0;
                    long audioStart = 10L + tagSize + (hasFooter ? 10L : 0L);
                    if (audioStart < src.Length)
                        src.Seek(audioStart, SeekOrigin.Begin);
                    else
                        src.Seek(0, SeekOrigin.Begin);
                }
                else
                {
                    src.Seek(0, SeekOrigin.Begin);
                }

                await using var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await dst.WriteAsync(id3Bytes, ct);
                await src.CopyToAsync(dst, 81920, ct);
            }

            File.Move(tempPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static byte[] BuildId3v23Tag(AudioTagMetadata meta)
    {
        using var frames = new MemoryStream();

        if (!string.IsNullOrWhiteSpace(meta.Title))
            WriteId3TextFrame(frames, "TIT2", meta.Title);
        if (!string.IsNullOrWhiteSpace(meta.Artist))
        {
            WriteId3TextFrame(frames, "TPE1", meta.Artist);
            WriteId3TextFrame(frames, "TPE2", meta.Artist);
        }
        if (!string.IsNullOrWhiteSpace(meta.Album))
            WriteId3TextFrame(frames, "TALB", meta.Album);
        if (meta.TrackNumber > 0)
            WriteId3TextFrame(frames, "TRCK", meta.TrackNumber.ToString());
        if (!string.IsNullOrWhiteSpace(meta.Lyrics))
            WriteId3UsltFrame(frames, meta.Lyrics);
        if (meta.CoverBytes is { Length: > 16 } cover)
            WriteId3ApicFrame(frames, cover);

        var body = frames.ToArray();
        var tag = new byte[10 + body.Length];
        tag[0] = (byte)'I';
        tag[1] = (byte)'D';
        tag[2] = (byte)'3';
        tag[3] = 3; // ID3v2.3
        tag[4] = 0;
        tag[5] = 0;
        // 4-byte synchsafe integer
        int sz = body.Length;
        tag[6] = (byte)((sz >> 21) & 0x7F);
        tag[7] = (byte)((sz >> 14) & 0x7F);
        tag[8] = (byte)((sz >> 7) & 0x7F);
        tag[9] = (byte)(sz & 0x7F);
        Buffer.BlockCopy(body, 0, tag, 10, body.Length);
        return tag;
    }

    private static void WriteId3TextFrame(Stream s, string frameId, string text)
    {
        var textBytes = Encoding.Unicode.GetBytes(text);
        var payload = new byte[1 + 2 + textBytes.Length];
        payload[0] = 0x01; // UTF-16 with BOM
        payload[1] = 0xFF;
        payload[2] = 0xFE;
        Buffer.BlockCopy(textBytes, 0, payload, 3, textBytes.Length);
        WriteId3Frame(s, frameId, payload);
    }

    private static void WriteId3UsltFrame(Stream s, string lyrics)
    {
        var lyricBytes = Encoding.Unicode.GetBytes(lyrics);
        using var ms = new MemoryStream(lyricBytes.Length + 16);
        ms.WriteByte(0x01); // UTF-16 with BOM
        ms.Write("chi"u8);  // Language
        ms.WriteByte(0xFF); ms.WriteByte(0xFE); // Empty description BOM + null terminator
        ms.WriteByte(0x00); ms.WriteByte(0x00);
        ms.WriteByte(0xFF); ms.WriteByte(0xFE); // Lyrics BOM
        ms.Write(lyricBytes);
        WriteId3Frame(s, "USLT", ms.ToArray());
    }

    private static void WriteId3ApicFrame(Stream s, byte[] coverBytes)
    {
        var (mime, _, _) = DetectImageInfo(coverBytes);
        var mimeBytes = Encoding.ASCII.GetBytes(mime);
        using var ms = new MemoryStream(coverBytes.Length + mimeBytes.Length + 8);
        ms.WriteByte(0x00); // ISO-8859-1 encoding for MIME + description
        ms.Write(mimeBytes);
        ms.WriteByte(0x00); // Null-terminated MIME
        ms.WriteByte(0x03); // Picture type 3 = Front Cover
        ms.WriteByte(0x00); // Empty null-terminated description
        ms.Write(coverBytes);
        WriteId3Frame(s, "APIC", ms.ToArray());
    }

    private static void WriteId3Frame(Stream s, string frameId, byte[] payload)
    {
        s.Write(Encoding.ASCII.GetBytes(frameId));
        WriteUInt32BE(s, (uint)payload.Length); // ID3v2.3 uses big-endian 32-bit frame size
        s.WriteByte(0);
        s.WriteByte(0);
        s.Write(payload);
    }

    private static void WriteUInt32BE(Stream s, uint val)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, val);
        s.Write(buf);
    }

    private static async Task<int> ReadExactAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await s.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static (string Mime, int Width, int Height) DetectImageInfo(byte[] data)
    {
        // PNG signature: 89 50 4E 47 0D 0A 1A 0A
        if (data.Length >= 24 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
        {
            int w = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16, 4));
            int h = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20, 4));
            return ("image/png", w, h);
        }

        // JPEG SOF0/SOF2 dimension parsing
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            int i = 2;
            while (i + 9 < data.Length)
            {
                if (data[i] != 0xFF) { i++; continue; }
                byte marker = data[i + 1];
                if (marker == 0xFF) { i++; continue; }
                if (marker is 0xD9 or 0xDA) break;
                if (marker is 0x00 or 0x01 || (marker >= 0xD0 && marker <= 0xD8)) { i += 2; continue; }
                int segLen = (data[i + 2] << 8) | data[i + 3];
                if (segLen < 2) break;
                if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3)
                {
                    int h = (data[i + 5] << 8) | data[i + 6];
                    int w = (data[i + 7] << 8) | data[i + 8];
                    return ("image/jpeg", w, h);
                }
                i += 2 + segLen;
            }
            return ("image/jpeg", 0, 0);
        }

        return ("image/jpeg", 0, 0);
    }
}
