using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace CloudLitePlayer.Services;

internal sealed class LocalMusicMetadata
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public byte[]? Picture { get; set; }
    public bool FrontCover { get; set; }
    public long DurationMs { get; set; }
}

internal static class LocalMusicMetadataReader
{
    private const int MaxTagBytes = 16 * 1024 * 1024;
    private const int MaxCommentBytes = 1024 * 1024;

    public static LocalMusicMetadata? TryRead(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
            if (stream.Length < 12) return null;
            var result = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".flac" => ReadFlac(stream),
                ".mp3" => ReadMp3(stream),
                _ => null
            };
            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private static LocalMusicMetadata ReadFlac(FileStream stream)
    {
        Require(Is(ReadAt(stream, 0, 4), 0, "fLaC"));
        var result = new LocalMusicMetadata();
        long offset = 4, metadataBytes = 0;
        bool last = false, hasStreamInfo = false;
        while (!last)
        {
            var block = ReadAt(stream, offset, 4);
            last = (block[0] & 0x80) != 0;
            int kind = block[0] & 0x7f;
            int size = (block[1] << 16) | (block[2] << 8) | block[3];
            offset += 4;
            metadataBytes += size + 4L;
            Require(metadataBytes <= MaxTagBytes && offset + size <= stream.Length);
            if (kind == 0)
            {
                Require(!hasStreamInfo && size == 34);
                var info = ReadAt(stream, offset, size);
                ulong packed = BinaryPrimitives.ReadUInt64BigEndian(info.AsSpan(10));
                long sampleRate = (long)(packed >> 44);
                long samples = (long)(packed & 0xFFFFFFFFFUL);
                Require(sampleRate > 0);
                if (samples > 0) result.DurationMs = Milliseconds(samples, sampleRate);
                hasStreamInfo = true;
            }
            else if (kind == 4 && size <= MaxCommentBytes) ReadVorbisComments(ReadAt(stream, offset, size), 0, result);
            else if (kind == 6 && !result.FrontCover && size >= 32)
                ReadFlacPicture(ReadAt(stream, offset, size), result);
            offset += size;
        }
        Require(hasStreamInfo);
        return result;
    }

    private static void ReadFlacPicture(byte[] data, LocalMusicMetadata result)
    {
        // Skip the variable MIME and description fields, then four image properties.
        int cursor = 4;
        for (int i = 0; i < 2; i++)
        {
            if (cursor > data.Length - 4) return;
            uint length = Be32(data, cursor);
            cursor += 4;
            if (length > data.Length - cursor) return;
            cursor += (int)length;
        }
        if (cursor > data.Length - 20) return;
        uint count = Be32(data, cursor + 16);
        if (count <= data.Length - cursor - 20)
            SetPicture(data.AsSpan(cursor + 20, (int)count), Be32(data, 0) == 3, result);
    }

    private static void SetPicture(ReadOnlySpan<byte> data, bool front, LocalMusicMetadata result)
    {
        if (result.Picture != null && !front) return;
        if (!data.StartsWith(new byte[] { 0xff, 0xd8, 0xff }) &&
            !data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return;
        result.Picture = data.ToArray();
        result.FrontCover = front;
    }

    private static void ReadId3Picture(ReadOnlySpan<byte> frame, bool legacy, LocalMusicMetadata result)
    {
        if (frame.Length < 6) return;
        int cursor = legacy ? 4 : frame[1..].IndexOf((byte)0) + 2;
        if (cursor < 2 || cursor >= frame.Length) return;
        bool front = frame[cursor++] == 3;
        int width = frame[0] is 1 or 2 ? 2 : 1;
        while (cursor <= frame.Length - width)
        {
            if (frame[cursor] == 0 && (width == 1 || frame[cursor + 1] == 0))
            {
                SetPicture(frame[(cursor + width)..], front, result);
                return;
            }
            cursor += width;
        }
    }

    private static void ReadVorbisComments(byte[] bytes, int offset, LocalMusicMetadata result)
    {
        if (offset + 4 > bytes.Length) return;
        uint vendorLength = U32(bytes, offset);
        if (vendorLength > bytes.Length - offset - 4) return;
        offset += 4 + (int)vendorLength;
        if (offset + 4 > bytes.Length) return;
        uint count = U32(bytes, offset);
        offset += 4;
        for (uint i = 0; i < count && offset + 4 <= bytes.Length; i++)
        {
            uint length = U32(bytes, offset);
            offset += 4;
            if (length > bytes.Length - offset) return;
            string comment = Encoding.UTF8.GetString(bytes, offset, (int)length);
            offset += (int)length;
            int equals = comment.IndexOf('=');
            if (equals < 1) continue;
            string key = comment[..equals], value = comment[(equals + 1)..].Trim();
            if (key.Equals("TITLE", StringComparison.OrdinalIgnoreCase)) result.Title = value;
            else if (key.Equals("ARTIST", StringComparison.OrdinalIgnoreCase) && result.Artist.Length < 4096)
                result.Artist = string.IsNullOrEmpty(result.Artist) ? value : result.Artist + " / " + value;
            else if (key.Equals("ALBUM", StringComparison.OrdinalIgnoreCase)) result.Album = value;
        }
    }

    private static LocalMusicMetadata? ReadMp3(FileStream stream)
    {
        var result = new LocalMusicMetadata();
        var header = ReadAt(stream, 0, 10);
        if (!Is(header, 0, "ID3")) return null;
        Require(header[3] is >= 2 and <= 4);
        int size = SynchSafe(header.AsSpan(6, 4));
        long end = 10L + size + (header[3] == 4 && (header[5] & 0x10) != 0 ? 10 : 0);
        Require(size <= MaxTagBytes && end <= stream.Length);
        var tag = ReadAt(stream, 10, size);
        if ((header[5] & 0x80) != 0)
        {
            using var decoded = new MemoryStream();
            for (int i = 0; i < tag.Length; i++)
            {
                decoded.WriteByte(tag[i]);
                if (tag[i] == 0xff && i + 1 < tag.Length && tag[i + 1] == 0) i++;
            }
            tag = decoded.ToArray();
        }
        int offset = 0;
        if ((header[5] & 0x40) != 0 && header[3] >= 3 && tag.Length >= 4)
            offset = header[3] == 4 ? SynchSafe(tag.AsSpan(0, 4)) : checked((int)Be32(tag, 0) + 4);
        int frameHeaderSize = header[3] == 2 ? 6 : 10;
        while (offset >= 0 && offset + frameHeaderSize <= tag.Length && tag[offset] != 0)
        {
            int idLength = header[3] == 2 ? 3 : 4;
            string id = Encoding.ASCII.GetString(tag, offset, idLength);
            int length = header[3] == 2 ? (tag[offset + 3] << 16) | (tag[offset + 4] << 8) | tag[offset + 5]
                : header[3] == 4 ? SynchSafe(tag.AsSpan(offset + 4, 4)) : checked((int)Be32(tag, offset + 4));
            offset += frameHeaderSize;
            if (length <= 0 || length > tag.Length - offset) break;
            bool encoded = header[3] == 3 ? (tag[offset - 1] & 0xc0) != 0 : header[3] == 4 && (tag[offset - 1] & 0x4c) != 0;
            if (!encoded && id is "TIT2" or "TT2" or "TPE1" or "TP1" or "TALB" or "TAL")
            {
                string value = ReadId3Text(tag.AsSpan(offset, length));
                if (id is "TIT2" or "TT2") result.Title = value;
                else if (id is "TPE1" or "TP1") result.Artist = value;
                else result.Album = value;
            }
            if (!encoded && !result.FrontCover && id is "APIC" or "PIC")
                ReadId3Picture(tag.AsSpan(offset, length), id == "PIC", result);
            offset += length;
        }
        return result;
    }

    private static string ReadId3Text(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2) return string.Empty;
        var text = bytes[1..];
        string value = bytes[0] switch
        {
            0 => Encoding.Latin1.GetString(text),
            1 when text.Length >= 2 && text[0] == 0xfe && text[1] == 0xff => Encoding.BigEndianUnicode.GetString(text[2..]),
            1 when text.Length >= 2 && text[0] == 0xff && text[1] == 0xfe => Encoding.Unicode.GetString(text[2..]),
            1 => Encoding.Unicode.GetString(text),
            2 => Encoding.BigEndianUnicode.GetString(text),
            3 => Encoding.UTF8.GetString(text),
            _ => string.Empty
        };
        return value.Trim('\0', '\ufeff', ' ').Replace("\0", " / ", StringComparison.Ordinal);
    }

    private static int SynchSafe(ReadOnlySpan<byte> value)
    {
        Require(value.Length >= 4 && (value[0] | value[1] | value[2] | value[3]) < 128);
        return (value[0] << 21) | (value[1] << 14) | (value[2] << 7) | value[3];
    }
    private static long Milliseconds(double count, double rate)
    {
        double value = count * 1000 / rate;
        Require(double.IsFinite(value) && value > 0 && value <= long.MaxValue);
        return Math.Max(1, (long)Math.Round(value));
    }
    private static byte[] ReadAt(FileStream stream, long offset, int count)
    {
        Require(offset >= 0 && count >= 0 && offset <= stream.Length - count);
        stream.Position = offset;
        var result = new byte[count];
        stream.ReadExactly(result);
        return result;
    }
    private static bool Is(byte[] bytes, int offset, string ascii)
    {
        if (offset < 0 || offset + ascii.Length > bytes.Length) return false;
        for (int i = 0; i < ascii.Length; i++) if (bytes[offset + i] != ascii[i]) return false;
        return true;
    }
    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    private static uint Be32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("Invalid or truncated audio metadata.");
    }
}
