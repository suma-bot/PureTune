using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace CloudLitePlayer.Services;

internal sealed class LocalMusicMetadata
{
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string Lyrics { get; set; } = string.Empty;
    public byte[]? Picture { get; set; }
    public bool HasPicture { get; set; }
    public bool FrontCover { get; set; }
    public long DurationMs { get; set; }
}

internal static class LocalMusicMetadataReader
{
    private const int MaxTagBytes = 32 * 1024 * 1024;
    private const int MaxCommentBytes = 4 * 1024 * 1024;
    private const int MaxCoverBytes = 16 * 1024 * 1024;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly Encoding Gb18030Encoding;

    private static readonly string[] CoverExtensions = [".jpg", ".jpeg", ".png", ".webp", ".bmp"];
    private static readonly string[] FolderCoverStems = ["cover", "folder", "front", "album"];

    static LocalMusicMetadataReader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding gb;
        try { gb = Encoding.GetEncoding("GB18030"); }
        catch { gb = Encoding.UTF8; }
        Gb18030Encoding = gb;
    }

    public static LocalMusicMetadata? TryRead(string path, bool includePicture = true, bool includeLyrics = true)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.RandomAccess);
            if (stream.Length < 12) return null;
            return Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".flac" => ReadFlac(stream, includePicture, includeLyrics),
                ".mp3" => ReadMp3(stream, includePicture, includeLyrics),
                ".m4a" or ".mp4" => ReadMp4(stream, includePicture, includeLyrics),
                ".aac" => ReadMp3(stream, includePicture, includeLyrics) ?? ReadMp4(stream, includePicture, includeLyrics),
                ".ogg" or ".opus" => ReadOgg(stream, includePicture, includeLyrics),
                ".wav" => ReadWav(stream, includePicture, includeLyrics),
                ".wma" => ReadWma(stream, includePicture, includeLyrics),
                _ => null
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>判断本地音频是否存在内嵌封面或同目录侧车封面（无需把图片字节全部拷贝进内存）。</summary>
    public static bool HasAnyCover(string audioPath, LocalMusicMetadata? preloaded = null)
    {
        if (preloaded != null)
        {
            if (preloaded.HasPicture || preloaded.Picture is { Length: > 0 })
                return true;
        }
        else
        {
            var meta = TryRead(audioPath, includePicture: false, includeLyrics: false);
            if (meta?.HasPicture == true)
                return true;
        }
        return TryFindSidecarCoverPath(audioPath) != null;
    }

    /// <summary>读取本地音频封面字节（优先内嵌封面，无内嵌时回退同目录同名/cover/folder 封面）。</summary>
    public static (byte[] Bytes, string MimeType)? TryReadCover(string audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath))
            return null;

        var meta = TryRead(audioPath, includePicture: true, includeLyrics: false);
        if (meta?.Picture is { Length: > 0 } embedded)
            return (embedded, DetectImageMime(embedded));

        string? sidecar = TryFindSidecarCoverPath(audioPath);
        if (!string.IsNullOrEmpty(sidecar))
        {
            try
            {
                var info = new FileInfo(sidecar);
                if (info.Exists && info.Length > 0 && info.Length <= MaxCoverBytes)
                {
                    var bytes = File.ReadAllBytes(sidecar);
                    if (IsRecognizedImage(bytes))
                        return (bytes, DetectImageMime(bytes));
                }
            }
            catch { }
        }
        return null;
    }

    public static string? TryFindSidecarCoverPath(string audioPath)
    {
        try
        {
            string? dir = Path.GetDirectoryName(audioPath);
            string stem = Path.GetFileNameWithoutExtension(audioPath);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return null;

            // 1. 同名封面：<歌曲名>.jpg/.jpeg/.png/.webp
            foreach (var ext in CoverExtensions)
            {
                string candidate = Path.Combine(dir, stem + ext);
                if (File.Exists(candidate))
                    return candidate;
            }

            // 2. 专辑目录常见封面：cover.jpg / folder.jpg / front.jpg
            foreach (var coverStem in FolderCoverStems)
            {
                foreach (var ext in CoverExtensions)
                {
                    string candidate = Path.Combine(dir, coverStem + ext);
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>自动探测 BOM / UTF-8 / UTF-16 / GB18030 读取本地文本（专治中文 GBK/ANSI .lrc 乱码或读取失败）。</summary>
    public static string ReadTextWithAutoEncoding(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        return DecodeTextFileBytes(bytes);
    }

    internal static string DecodeTextFileBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return string.Empty;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes[3..]);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes[2..]);

        // 启发式检测无 BOM UTF-16
        if (bytes.Length >= 4 && bytes.Length % 2 == 0)
        {
            int zeroEven = 0, zeroOdd = 0, sample = Math.Min(bytes.Length, 256);
            for (int i = 0; i < sample; i += 2)
            {
                if (bytes[i] == 0) zeroEven++;
                if (bytes[i + 1] == 0) zeroOdd++;
            }
            int pairs = sample / 2;
            if (zeroOdd > pairs / 3 && zeroEven < pairs / 10)
                return Encoding.Unicode.GetString(bytes);
            if (zeroEven > pairs / 3 && zeroOdd < pairs / 10)
                return Encoding.BigEndianUnicode.GetString(bytes);
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Gb18030Encoding.GetString(bytes);
        }
    }

    internal static string DetectImageMime(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) return "image/jpeg";
        if (data.Length >= 8 && data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (data.Length >= 12 && IsAscii(data, 0, "RIFF") && IsAscii(data, 8, "WEBP")) return "image/webp";
        if (data.Length >= 6 && (IsAscii(data, 0, "GIF87a") || IsAscii(data, 0, "GIF89a"))) return "image/gif";
        if (data.Length >= 2 && data[0] == 0x42 && data[1] == 0x4D) return "image/bmp";
        return "image/jpeg";
    }

    internal static bool IsRecognizedImage(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return false;
        return (data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF) ||
               data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
               (IsAscii(data, 0, "RIFF") && IsAscii(data, 8, "WEBP")) ||
               IsAscii(data, 0, "GIF87a") || IsAscii(data, 0, "GIF89a") ||
               (data[0] == 0x42 && data[1] == 0x4D);
    }

    // ==================== FLAC ====================

    private static LocalMusicMetadata ReadFlac(FileStream stream, bool includePicture, bool includeLyrics)
    {
        var result = new LocalMusicMetadata();
        long offset = 0;

        // 兼容带有前置 ID3v2 标签的 FLAC（部分无损下载工具会写前置 ID3）
        var lead = ReadAt(stream, 0, 10);
        if (Is(lead, 0, "ID3") && lead[3] is >= 2 and <= 4)
        {
            int id3Size = TrySynchSafe(lead.AsSpan(6, 4));
            if (id3Size >= 0)
            {
                long id3End = 10L + id3Size + (lead[3] == 4 && (lead[5] & 0x10) != 0 ? 10 : 0);
                if (id3End <= stream.Length - 4 && id3Size <= MaxTagBytes)
                {
                    var id3Data = ReadAt(stream, 0, (int)id3End);
                    ParseId3v2Buffer(id3Data, result, includePicture, includeLyrics);
                    offset = id3End;
                    while (offset < stream.Length - 4 && offset < id3End + 1024)
                    {
                        var probe = ReadAt(stream, offset, 4);
                        if (Is(probe, 0, "fLaC")) break;
                        offset++;
                    }
                }
            }
        }

        Require(offset <= stream.Length - 4 && Is(ReadAt(stream, offset, 4), 0, "fLaC"));
        offset += 4;
        long metadataBytes = 0;
        bool last = false, hasStreamInfo = false;
        while (!last && offset + 4 <= stream.Length)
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
            else if (kind == 4 && size <= MaxCommentBytes)
            {
                ReadVorbisComments(ReadAt(stream, offset, size), 0, result, includePicture, includeLyrics);
            }
            else if (kind == 6 && size >= 32 && size <= MaxCoverBytes)
            {
                if (!includePicture)
                {
                    result.HasPicture = true;
                }
                else if (!result.FrontCover)
                {
                    ReadFlacPicture(ReadAt(stream, offset, size), result, includePicture: true);
                }
            }
            offset += size;
        }
        Require(hasStreamInfo);
        return result;
    }

    private static void ReadFlacPicture(ReadOnlySpan<byte> data, LocalMusicMetadata result, bool includePicture)
    {
        if (data.Length < 32) return;
        uint picType = BinaryPrimitives.ReadUInt32BigEndian(data);
        int cursor = 4;
        for (int i = 0; i < 2; i++)
        {
            if (cursor > data.Length - 4) return;
            uint length = BinaryPrimitives.ReadUInt32BigEndian(data[cursor..]);
            cursor += 4;
            if (length > (uint)(data.Length - cursor)) return;
            cursor += (int)length;
        }
        if (cursor > data.Length - 20) return;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(data[(cursor + 16)..]);
        if (count > 0 && count <= (uint)(data.Length - cursor - 20))
            SetPicture(data.Slice(cursor + 20, (int)count), picType == 3, result, includePicture);
    }

    private static void ReadVorbisComments(byte[] bytes, int offset, LocalMusicMetadata result, bool includePicture, bool includeLyrics)
    {
        if (offset + 4 > bytes.Length) return;
        uint vendorLength = U32(bytes, offset);
        if (vendorLength > bytes.Length - offset - 4) return;
        offset += 4 + (int)vendorLength;
        if (offset + 4 > bytes.Length) return;
        uint count = U32(bytes, offset);
        offset += 4;
        string vorbisArtist = string.Empty;
        for (uint i = 0; i < count && offset + 4 <= bytes.Length; i++)
        {
            uint length = U32(bytes, offset);
            offset += 4;
            if (length > bytes.Length - offset) return;
            string comment = Encoding.UTF8.GetString(bytes, offset, (int)length);
            offset += (int)length;
            int equals = comment.IndexOf('=');
            if (equals < 1) continue;
            string key = comment[..equals].Trim();
            string rawValue = comment[(equals + 1)..];
            string value = rawValue.Trim();

            if (key.Equals("TITLE", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(value)) result.Title = value;
            }
            else if (key.Equals("ARTIST", StringComparison.OrdinalIgnoreCase) && vorbisArtist.Length < 4096)
            {
                if (!string.IsNullOrEmpty(value))
                    vorbisArtist = string.IsNullOrEmpty(vorbisArtist) ? value : vorbisArtist + " / " + value;
            }
            else if (key.Equals("ALBUM", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(value)) result.Album = value;
            }
            else if (includeLyrics && IsLyricsTagName(key))
            {
                SetLyrics(rawValue, result);
            }
            else if (key.Equals("METADATA_BLOCK_PICTURE", StringComparison.OrdinalIgnoreCase))
            {
                if (!includePicture)
                {
                    if (value.Length > 32) result.HasPicture = true;
                }
                else if (!result.FrontCover && value.Length > 32)
                {
                    try
                    {
                        byte[] decoded = Convert.FromBase64String(value);
                        ReadFlacPicture(decoded, result, includePicture: true);
                    }
                    catch { }
                }
            }
        }
        if (!string.IsNullOrEmpty(vorbisArtist))
            result.Artist = vorbisArtist;
    }

    // ==================== MP3 / ID3v2 / ID3v1 ====================

    private static LocalMusicMetadata? ReadMp3(FileStream stream, bool includePicture, bool includeLyrics)
    {
        var result = new LocalMusicMetadata();
        bool parsedAny = false;

        var header = ReadAt(stream, 0, 10);
        if (Is(header, 0, "ID3") && header[3] is >= 2 and <= 4)
        {
            int size = TrySynchSafe(header.AsSpan(6, 4));
            if (size >= 0 && size <= MaxTagBytes && 10L + size <= stream.Length)
            {
                var full = ReadAt(stream, 0, 10 + size);
                parsedAny = ParseId3v2Buffer(full, result, includePicture, includeLyrics);
            }
        }

        // ID3v1 兜底（老 MP3 无 ID3v2 或部分字段缺失时）
        if (stream.Length >= 128 &&
            (string.IsNullOrEmpty(result.Title) || string.IsNullOrEmpty(result.Artist) || string.IsNullOrEmpty(result.Album)))
        {
            var tail = ReadAt(stream, stream.Length - 128, 128);
            if (Is(tail, 0, "TAG"))
            {
                parsedAny = true;
                if (string.IsNullOrEmpty(result.Title)) result.Title = DecodeLegacyBytes(tail.AsSpan(3, 30));
                if (string.IsNullOrEmpty(result.Artist)) result.Artist = DecodeLegacyBytes(tail.AsSpan(33, 30));
                if (string.IsNullOrEmpty(result.Album)) result.Album = DecodeLegacyBytes(tail.AsSpan(63, 30));
            }
        }

        return parsedAny ? result : null;
    }

    private static bool ParseId3v2Buffer(byte[] buffer, LocalMusicMetadata result, bool includePicture, bool includeLyrics)
    {
        if (buffer.Length < 10 || !Is(buffer, 0, "ID3")) return false;
        byte version = buffer[3];
        if (version is < 2 or > 4) return false;
        byte flags = buffer[5];
        int size = TrySynchSafe(buffer.AsSpan(6, 4));
        if (size <= 0 || size > MaxTagBytes || 10 + size > buffer.Length) return false;

        byte[] tag = buffer.AsSpan(10, size).ToArray();
        bool tagUnsync = (flags & 0x80) != 0;
        if (tagUnsync && version < 4)
            tag = RemoveUnsync(tag);

        int offset = 0;
        if ((flags & 0x40) != 0 && version >= 3 && tag.Length >= 4)
        {
            int extSize = version == 4 ? TrySynchSafe(tag.AsSpan(0, 4)) : checked((int)Be32(tag, 0) + 4);
            if (extSize >= 4 && extSize < tag.Length)
                offset = extSize;
        }

        int frameHeaderSize = version == 2 ? 6 : 10;
        string? albumArtistFallback = null;

        while (offset >= 0 && offset + frameHeaderSize <= tag.Length && tag[offset] != 0)
        {
            int idLength = version == 2 ? 3 : 4;
            string id = Encoding.ASCII.GetString(tag, offset, idLength);
            if (!IsValidId3FrameId(id))
                break;

            int length;
            if (version == 2)
            {
                length = (tag[offset + 3] << 16) | (tag[offset + 4] << 8) | tag[offset + 5];
            }
            else if (version == 4)
            {
                int ss = TrySynchSafe(tag.AsSpan(offset + 4, 4));
                int rawBe = (int)Be32(tag, offset + 4);
                // 兼容部分工具在 ID3v2.4 里误写非 synchsafe 大端帧长
                if (ss < 0 || (ss != rawBe && rawBe > 0 && offset + frameHeaderSize + rawBe <= tag.Length &&
                    (offset + frameHeaderSize + ss >= tag.Length || !LooksLikeNextFrameOrPadding(tag, offset + frameHeaderSize + ss, version))))
                {
                    length = rawBe;
                }
                else
                {
                    length = ss;
                }
            }
            else
            {
                length = (int)Be32(tag, offset + 4);
            }

            byte flag1 = version >= 3 ? tag[offset + 8] : (byte)0;
            byte flag2 = version >= 3 ? tag[offset + 9] : (byte)0;
            offset += frameHeaderSize;
            if (length <= 0 || length > tag.Length - offset) break;

            var rawFrame = tag.AsSpan(offset, length);
            offset += length;

            bool compressedOrEncrypted = version == 3
                ? (flag2 & 0xC0) != 0
                : version == 4 && (flag2 & 0x0C) != 0;
            if (compressedOrEncrypted) continue;

            ReadOnlySpan<byte> frame = rawFrame;
            byte[]? unsyncBuf = null;
            if (version == 4 && (tagUnsync || (flag2 & 0x02) != 0))
            {
                unsyncBuf = RemoveUnsync(rawFrame);
                frame = unsyncBuf;
            }

            int payloadOffset = 0;
            if (version == 3 && (flag2 & 0x20) != 0) payloadOffset += 1; // Grouping identity
            if (version == 4)
            {
                if ((flag1 & 0x40) != 0) payloadOffset += 1; // Grouping identity
                if ((flag2 & 0x01) != 0) payloadOffset += 4; // Data length indicator
            }
            if (payloadOffset >= frame.Length) continue;
            frame = frame[payloadOffset..];

            if (id is "TIT2" or "TT2")
            {
                string v = ReadId3Text(frame);
                if (!string.IsNullOrEmpty(v)) result.Title = v;
            }
            else if (id is "TPE1" or "TP1")
            {
                string v = ReadId3Text(frame);
                if (!string.IsNullOrEmpty(v)) result.Artist = v;
            }
            else if (id is "TPE2" or "TP2")
            {
                string v = ReadId3Text(frame);
                if (!string.IsNullOrEmpty(v)) albumArtistFallback = v;
            }
            else if (id is "TALB" or "TAL")
            {
                string v = ReadId3Text(frame);
                if (!string.IsNullOrEmpty(v)) result.Album = v;
            }
            else if (id is "APIC" or "PIC")
            {
                if (!includePicture)
                    result.HasPicture = true;
                else if (!result.FrontCover)
                    ReadId3Picture(frame, id == "PIC", result, includePicture: true);
            }
            else if (includeLyrics && id is "USLT" or "ULT")
            {
                string text = ReadId3Uslt(frame);
                if (!string.IsNullOrWhiteSpace(text))
                    SetLyrics(text, result);
            }
            else if (includeLyrics && id is "SYLT" or "SLT")
            {
                string text = ReadId3Sylt(frame);
                if (!string.IsNullOrWhiteSpace(text))
                    SetLyrics(text, result, preferSynced: true);
            }
            else if (includeLyrics && id is "TXXX" or "TXX")
            {
                var (desc, val) = ReadId3Txxx(frame);
                if (IsLyricsTagName(desc) && !string.IsNullOrWhiteSpace(val))
                    SetLyrics(val, result);
            }
        }

        if (string.IsNullOrEmpty(result.Artist) && !string.IsNullOrEmpty(albumArtistFallback))
            result.Artist = albumArtistFallback;

        return true;
    }

    private static bool IsValidId3FrameId(string id)
    {
        foreach (char c in id)
        {
            if (!((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')))
                return false;
        }
        return true;
    }

    private static bool LooksLikeNextFrameOrPadding(byte[] tag, int pos, byte version)
    {
        if (pos >= tag.Length) return true;
        if (tag[pos] == 0) return true;
        int idLen = version == 2 ? 3 : 4;
        if (pos + idLen > tag.Length) return false;
        for (int i = 0; i < idLen; i++)
        {
            byte b = tag[pos + i];
            if (!((b >= 'A' && b <= 'Z') || (b >= '0' && b <= '9')))
                return false;
        }
        return true;
    }

    private static byte[] RemoveUnsync(ReadOnlySpan<byte> input)
    {
        using var ms = new MemoryStream(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            ms.WriteByte(input[i]);
            if (input[i] == 0xFF && i + 1 < input.Length && input[i + 1] == 0x00)
                i++;
        }
        return ms.ToArray();
    }

    private static void ReadId3Picture(ReadOnlySpan<byte> frame, bool legacy, LocalMusicMetadata result, bool includePicture)
    {
        if (frame.Length < 6) return;
        int cursor = legacy ? 4 : frame[1..].IndexOf((byte)0) + 2;
        if (cursor >= 2 && cursor < frame.Length)
        {
            bool front = frame[cursor++] == 3;
            int width = frame[0] is 1 or 2 ? 2 : 1;
            int scan = cursor;
            while (scan <= frame.Length - width)
            {
                if (frame[scan] == 0 && (width == 1 || frame[scan + 1] == 0))
                {
                    var img = frame[(scan + width)..];
                    if (IsRecognizedImage(img))
                    {
                        SetPicture(img, front, result, includePicture);
                        return;
                    }
                    break;
                }
                scan += width;
            }
        }

        // 兜底：部分非标 APIC 帧描述缺少终止符，直接搜索前 256 字节内的 JPEG/PNG/WebP 魔数
        int searchLimit = Math.Min(frame.Length - 12, 256);
        for (int i = 1; i <= searchLimit; i++)
        {
            if (IsRecognizedImage(frame[i..]))
            {
                SetPicture(frame[i..], front: true, result, includePicture);
                return;
            }
        }
    }

    private static string ReadId3Uslt(ReadOnlySpan<byte> frame)
    {
        // Format: [encoding:1][lang:3][content descriptor\0(\0)][lyrics text]
        if (frame.Length < 5) return string.Empty;
        byte encoding = frame[0];
        var body = frame[4..];
        int termLen = encoding is 1 or 2 ? 2 : 1;
        int descEnd = FindNullTerminator(body, termLen);
        var lyricsBytes = descEnd >= 0 ? body[(descEnd + termLen)..] : body;
        return DecodeId3String(encoding, lyricsBytes, preserveNewlines: true);
    }

    private static string ReadId3Sylt(ReadOnlySpan<byte> frame)
    {
        // Format: [encoding:1][lang:3][timestampFormat:1][contentType:1][descriptor\0(\0)] + repeated [text\0(\0)][uint32 timestamp]
        if (frame.Length < 8) return string.Empty;
        byte encoding = frame[0];
        byte tsFormat = frame[4];
        if (tsFormat != 2) return string.Empty; // 2 = milliseconds
        int termLen = encoding is 1 or 2 ? 2 : 1;
        var body = frame[6..];
        int descEnd = FindNullTerminator(body, termLen);
        if (descEnd < 0) return string.Empty;

        int pos = descEnd + termLen;
        var sb = new StringBuilder();
        while (pos < body.Length)
        {
            int textEnd = FindNullTerminator(body[pos..], termLen);
            if (textEnd < 0 || pos + textEnd + termLen + 4 > body.Length)
                break;
            string piece = DecodeId3String(encoding, body.Slice(pos, textEnd), preserveNewlines: false);
            uint ms = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(pos + textEnd + termLen, 4));
            pos += textEnd + termLen + 4;

            if (!string.IsNullOrWhiteSpace(piece))
            {
                var ts = TimeSpan.FromMilliseconds(ms);
                int totalMin = (int)ts.TotalMinutes;
                sb.Append('[').Append(totalMin.ToString("00")).Append(':')
                  .Append(ts.Seconds.ToString("00")).Append('.')
                  .Append((ts.Milliseconds / 10).ToString("00")).Append(']')
                  .AppendLine(piece.Trim());
            }
        }
        return sb.ToString();
    }

    private static (string Desc, string Value) ReadId3Txxx(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 3) return (string.Empty, string.Empty);
        byte encoding = frame[0];
        var body = frame[1..];
        int termLen = encoding is 1 or 2 ? 2 : 1;
        int split = FindNullTerminator(body, termLen);
        if (split < 0) return (string.Empty, string.Empty);
        string desc = DecodeId3String(encoding, body[..split], preserveNewlines: false);
        string val = DecodeId3String(encoding, body[(split + termLen)..], preserveNewlines: true);
        return (desc, val);
    }

    private static int FindNullTerminator(ReadOnlySpan<byte> data, int width)
    {
        for (int i = 0; i <= data.Length - width; i += width)
        {
            if (data[i] == 0 && (width == 1 || data[i + 1] == 0))
                return i;
        }
        return -1;
    }

    private static string ReadId3Text(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2) return string.Empty;
        return DecodeId3String(bytes[0], bytes[1..], preserveNewlines: false);
    }

    private static string DecodeId3String(byte encoding, ReadOnlySpan<byte> text, bool preserveNewlines)
    {
        if (text.Length == 0) return string.Empty;
        string value = encoding switch
        {
            0 => DecodeLegacyBytes(text),
            1 when text.Length >= 2 && text[0] == 0xFE && text[1] == 0xFF => Encoding.BigEndianUnicode.GetString(text[2..]),
            1 when text.Length >= 2 && text[0] == 0xFF && text[1] == 0xFE => Encoding.Unicode.GetString(text[2..]),
            1 => Encoding.Unicode.GetString(text),
            2 => Encoding.BigEndianUnicode.GetString(text),
            3 => Encoding.UTF8.GetString(text),
            _ => DecodeLegacyBytes(text)
        };
        value = value.Trim('\0', '\ufeff');
        if (!preserveNewlines)
            return value.Trim().Replace("\0", " / ", StringComparison.Ordinal);
        return value.Replace("\0", string.Empty, StringComparison.Ordinal).Trim();
    }

    private static string DecodeLegacyBytes(ReadOnlySpan<byte> bytes)
    {
        // 去掉末尾填充空字节
        int end = bytes.Length;
        while (end > 0 && bytes[end - 1] == 0) end--;
        if (end == 0) return string.Empty;
        var slice = bytes[..end];

        bool hasHighByte = false;
        foreach (byte b in slice)
        {
            if (b >= 0x80) { hasHighByte = true; break; }
        }
        if (!hasHighByte)
            return Encoding.ASCII.GetString(slice).Trim();

        try
        {
            return StrictUtf8.GetString(slice).Trim();
        }
        catch (DecoderFallbackException)
        {
            return Gb18030Encoding.GetString(slice).Trim();
        }
    }

    // ==================== M4A / MP4 ====================

    private static LocalMusicMetadata? ReadMp4(FileStream stream, bool includePicture, bool includeLyrics)
    {
        if (stream.Length < 16) return null;
        var head = ReadAt(stream, 0, 12);
        if (!Is(head, 4, "ftyp") && !Is(head, 4, "moov") && !Is(head, 4, "mdat") && !Is(head, 4, "free"))
            return null;

        var result = new LocalMusicMetadata();
        bool foundMoov = false;
        WalkMp4Boxes(stream, 0, stream.Length, 0, result, includePicture, includeLyrics, ref foundMoov);
        return foundMoov ? result : null;
    }

    private static void WalkMp4Boxes(
        FileStream stream,
        long start,
        long end,
        int depth,
        LocalMusicMetadata result,
        bool includePicture,
        bool includeLyrics,
        ref bool foundMoov)
    {
        if (depth > 8) return;
        long pos = start;
        while (pos + 8 <= end)
        {
            var hdr = ReadAt(stream, pos, 8);
            ulong size = Be32(hdr, 0);
            int headerLen = 8;
            if (size == 1)
            {
                if (pos + 16 > end) break;
                size = BinaryPrimitives.ReadUInt64BigEndian(ReadAt(stream, pos + 8, 8));
                headerLen = 16;
            }
            else if (size == 0)
            {
                size = (ulong)(end - pos);
            }

            if (size < (ulong)headerLen || pos + (long)size > end)
                break;

            long boxEnd = pos + (long)size;
            long payloadStart = pos + headerLen;
            long payloadLen = boxEnd - payloadStart;

            if (Is(hdr, 4, "moov"))
            {
                foundMoov = true;
                WalkMp4Boxes(stream, payloadStart, boxEnd, depth + 1, result, includePicture, includeLyrics, ref foundMoov);
            }
            else if (Is(hdr, 4, "mvhd") && payloadLen >= 20 && payloadLen <= 256)
            {
                var mvhd = ReadAt(stream, payloadStart, (int)payloadLen);
                byte ver = mvhd[0];
                if (ver == 0 && mvhd.Length >= 20)
                {
                    uint timescale = Be32(mvhd, 12);
                    uint dur = Be32(mvhd, 16);
                    if (timescale > 0 && dur > 0) result.DurationMs = Milliseconds(dur, timescale);
                }
                else if (ver == 1 && mvhd.Length >= 32)
                {
                    uint timescale = Be32(mvhd, 20);
                    ulong dur = BinaryPrimitives.ReadUInt64BigEndian(mvhd.AsSpan(24, 8));
                    if (timescale > 0 && dur > 0) result.DurationMs = Milliseconds(dur, timescale);
                }
            }
            else if (Is(hdr, 4, "udta"))
            {
                WalkMp4Boxes(stream, payloadStart, boxEnd, depth + 1, result, includePicture, includeLyrics, ref foundMoov);
            }
            else if (Is(hdr, 4, "meta"))
            {
                // QuickTime/MP4 meta box usually starts with 4-byte version/flags before child boxes
                long childStart = payloadStart;
                if (payloadLen >= 12)
                {
                    var probe = ReadAt(stream, payloadStart + 4, 8);
                    if (Is(probe, 4, "hdlr") || Is(probe, 4, "ilst") || Is(probe, 4, "keys"))
                        childStart = payloadStart + 4;
                }
                WalkMp4Boxes(stream, childStart, boxEnd, depth + 1, result, includePicture, includeLyrics, ref foundMoov);
            }
            else if (Is(hdr, 4, "ilst"))
            {
                ReadMp4Ilst(stream, payloadStart, boxEnd, result, includePicture, includeLyrics);
            }

            pos = boxEnd;
        }
    }

    private static void ReadMp4Ilst(FileStream stream, long start, long end, LocalMusicMetadata result, bool includePicture, bool includeLyrics)
    {
        long pos = start;
        while (pos + 8 <= end)
        {
            var hdr = ReadAt(stream, pos, 8);
            uint size = Be32(hdr, 0);
            if (size < 8 || pos + size > end) break;
            long itemEnd = pos + size;
            long payloadStart = pos + 8;

            bool isTitle = hdr[4] == 0xA9 && hdr[5] == 'n' && hdr[6] == 'a' && hdr[7] == 'm';
            bool isArtist = hdr[4] == 0xA9 && hdr[5] == 'A' && hdr[6] == 'R' && hdr[7] == 'T';
            bool isAlbum = hdr[4] == 0xA9 && hdr[5] == 'a' && hdr[6] == 'l' && hdr[7] == 'b';
            bool isLyrics = hdr[4] == 0xA9 && hdr[5] == 'l' && hdr[6] == 'y' && hdr[7] == 'r';
            bool isCover = Is(hdr, 4, "covr");
            bool isFreeform = Is(hdr, 4, "----");

            if (isTitle || isArtist || isAlbum || (isLyrics && includeLyrics) || isCover || (isFreeform && includeLyrics))
            {
                string freeformName = string.Empty;
                long sub = payloadStart;
                while (sub + 8 <= itemEnd)
                {
                    var sh = ReadAt(stream, sub, 8);
                    uint ssize = Be32(sh, 0);
                    if (ssize < 8 || sub + ssize > itemEnd) break;
                    long subPayload = sub + 8;
                    int subLen = (int)(ssize - 8);

                    if (isFreeform && Is(sh, 4, "name") && subLen > 4 && subLen <= 1024)
                    {
                        var nb = ReadAt(stream, subPayload + 4, subLen - 4);
                        freeformName = Encoding.UTF8.GetString(nb).Trim();
                    }
                    else if (Is(sh, 4, "data") && subLen > 8)
                    {
                        int dataLen = subLen - 8;
                        if (isCover)
                        {
                            if (!includePicture)
                            {
                                result.HasPicture = true;
                            }
                            else if (!result.FrontCover && dataLen <= MaxCoverBytes)
                            {
                                var img = ReadAt(stream, subPayload + 8, dataLen);
                                SetPicture(img, front: true, result, includePicture: true);
                            }
                        }
                        else if (dataLen <= MaxCommentBytes)
                        {
                            var tb = ReadAt(stream, subPayload + 8, dataLen);
                            string text = DecodeTextFileBytes(tb);
                            if (isTitle && !string.IsNullOrWhiteSpace(text)) result.Title = text.Trim();
                            else if (isArtist && !string.IsNullOrWhiteSpace(text)) result.Artist = text.Trim();
                            else if (isAlbum && !string.IsNullOrWhiteSpace(text)) result.Album = text.Trim();
                            else if (isLyrics && !string.IsNullOrWhiteSpace(text)) SetLyrics(text, result);
                            else if (isFreeform && IsLyricsTagName(freeformName) && !string.IsNullOrWhiteSpace(text)) SetLyrics(text, result);
                        }
                    }
                    sub += ssize;
                }
            }

            pos = itemEnd;
        }
    }

    // ==================== OGG / OPUS ====================

    private static LocalMusicMetadata? ReadOgg(FileStream stream, bool includePicture, bool includeLyrics)
    {
        if (stream.Length < 28 || !Is(ReadAt(stream, 0, 4), 0, "OggS"))
            return null;

        var result = new LocalMusicMetadata();
        long offset = 0;
        using var packet = new MemoryStream();
        int packetCount = 0;
        int pagesRead = 0;

        while (offset + 27 <= stream.Length && pagesRead < 64 && packetCount < 3)
        {
            var hdr = ReadAt(stream, offset, 27);
            if (!Is(hdr, 0, "OggS")) break;
            int segCount = hdr[26];
            if (offset + 27 + segCount > stream.Length) break;
            var segTable = ReadAt(stream, offset + 27, segCount);
            long dataOffset = offset + 27 + segCount;
            int pageBodyLen = 0;
            foreach (byte b in segTable) pageBodyLen += b;
            if (dataOffset + pageBodyLen > stream.Length) break;

            long segPos = dataOffset;
            for (int i = 0; i < segCount; i++)
            {
                int segLen = segTable[i];
                if (segLen > 0 && packet.Length + segLen <= MaxTagBytes)
                {
                    var chunk = ReadAt(stream, segPos, segLen);
                    packet.Write(chunk, 0, chunk.Length);
                }
                segPos += segLen;

                if (segLen < 255)
                {
                    packetCount++;
                    if (packetCount == 2)
                    {
                        var pkt = packet.ToArray();
                        if (pkt.Length > 7 && pkt[0] == 3 && Is(pkt, 1, "vorbis"))
                            ReadVorbisComments(pkt, 7, result, includePicture, includeLyrics);
                        else if (pkt.Length > 8 && Is(pkt, 0, "OpusTags"))
                            ReadVorbisComments(pkt, 8, result, includePicture, includeLyrics);
                        return result;
                    }
                    packet.SetLength(0);
                }
            }

            offset = dataOffset + pageBodyLen;
            pagesRead++;
        }

        return result;
    }

    // ==================== WAV (RIFF ID3 + LIST INFO) ====================

    private static LocalMusicMetadata? ReadWav(FileStream stream, bool includePicture, bool includeLyrics)
    {
        if (stream.Length < 12) return null;
        var riff = ReadAt(stream, 0, 12);
        if (!Is(riff, 0, "RIFF") || !Is(riff, 8, "WAVE")) return null;

        var result = new LocalMusicMetadata();
        long pos = 12;
        int chunks = 0;
        while (pos + 8 <= stream.Length && chunks++ < 256)
        {
            var hdr = ReadAt(stream, pos, 8);
            string id = Encoding.ASCII.GetString(hdr, 0, 4);
            uint size = U32(hdr, 4);
            long payloadStart = pos + 8;
            if (payloadStart + size > stream.Length) break;

            if (id.Equals("id3 ", StringComparison.OrdinalIgnoreCase) && size >= 10 && size <= MaxTagBytes)
            {
                var id3Bytes = ReadAt(stream, payloadStart, (int)size);
                ParseId3v2Buffer(id3Bytes, result, includePicture, includeLyrics);
            }
            else if (id == "LIST" && size >= 4 && size <= MaxCommentBytes)
            {
                var listData = ReadAt(stream, payloadStart, (int)size);
                if (Is(listData, 0, "INFO"))
                {
                    int cur = 4;
                    while (cur + 8 <= listData.Length)
                    {
                        string subId = Encoding.ASCII.GetString(listData, cur, 4);
                        uint subSize = U32(listData, cur + 4);
                        cur += 8;
                        if (subSize > listData.Length - cur) break;
                        string val = DecodeLegacyBytes(listData.AsSpan(cur, (int)subSize));
                        if (subId == "INAM" && string.IsNullOrEmpty(result.Title) && !string.IsNullOrEmpty(val)) result.Title = val;
                        else if (subId == "IART" && string.IsNullOrEmpty(result.Artist) && !string.IsNullOrEmpty(val)) result.Artist = val;
                        else if (subId == "IPRD" && string.IsNullOrEmpty(result.Album) && !string.IsNullOrEmpty(val)) result.Album = val;
                        cur += (int)subSize + ((subSize & 1) == 1 ? 1 : 0);
                    }
                }
            }

            pos = payloadStart + size + ((size & 1) == 1 ? 1 : 0);
        }

        return result;
    }

    // ==================== WMA (ASF Header) ====================

    private static readonly byte[] AsfHeaderGuid =
        [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C];
    private static readonly byte[] AsfContentDescGuid =
        [0x33, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C];
    private static readonly byte[] AsfExtContentDescGuid =
        [0x40, 0xA4, 0xD0, 0xD2, 0x07, 0xE3, 0xD2, 0x11, 0x97, 0xF0, 0x00, 0xA0, 0xC9, 0x5E, 0xA8, 0x50];

    private static LocalMusicMetadata? ReadWma(FileStream stream, bool includePicture, bool includeLyrics)
    {
        if (stream.Length < 30) return null;
        var hdr = ReadAt(stream, 0, 30);
        if (!hdr.AsSpan(0, 16).SequenceEqual(AsfHeaderGuid)) return null;

        ulong totalSize = BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(16, 8));
        if (totalSize < 30 || totalSize > (ulong)Math.Min(stream.Length, MaxTagBytes)) return null;

        var result = new LocalMusicMetadata();
        long pos = 30;
        long end = (long)totalSize;

        while (pos + 24 <= end)
        {
            var oh = ReadAt(stream, pos, 24);
            ulong objSize = BinaryPrimitives.ReadUInt64LittleEndian(oh.AsSpan(16, 8));
            if (objSize < 24 || pos + (long)objSize > end) break;
            int bodyLen = (int)(objSize - 24);

            if (oh.AsSpan(0, 16).SequenceEqual(AsfContentDescGuid) && bodyLen >= 10 && bodyLen <= MaxCommentBytes)
            {
                var body = ReadAt(stream, pos + 24, bodyLen);
                int titleLen = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(0, 2));
                int authorLen = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2, 2));
                int off = 10;
                if (off + titleLen <= body.Length && titleLen > 0)
                    result.Title = Encoding.Unicode.GetString(body, off, titleLen).Trim('\0', ' ');
                off += titleLen;
                if (off + authorLen <= body.Length && authorLen > 0)
                    result.Artist = Encoding.Unicode.GetString(body, off, authorLen).Trim('\0', ' ');
            }
            else if (oh.AsSpan(0, 16).SequenceEqual(AsfExtContentDescGuid) && bodyLen >= 2 && bodyLen <= MaxTagBytes)
            {
                var body = ReadAt(stream, pos + 24, bodyLen);
                int count = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(0, 2));
                int off = 2;
                for (int i = 0; i < count && off + 2 <= body.Length; i++)
                {
                    int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(off, 2));
                    off += 2;
                    if (off + nameLen + 4 > body.Length) break;
                    string name = Encoding.Unicode.GetString(body, off, nameLen).Trim('\0', ' ');
                    off += nameLen;
                    ushort valType = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(off, 2));
                    int valLen = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(off + 2, 2));
                    off += 4;
                    if (off + valLen > body.Length) break;

                    if (valType == 0) // Unicode string
                    {
                        string val = Encoding.Unicode.GetString(body, off, valLen).Trim('\0');
                        if (name.Equals("WM/AlbumTitle", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                            result.Album = val.Trim();
                        else if (includeLyrics && name.Equals("WM/Lyrics", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(val))
                            SetLyrics(val, result);
                    }
                    else if (valType == 1 && name.Equals("WM/Picture", StringComparison.OrdinalIgnoreCase) && valLen > 10)
                    {
                        if (!includePicture)
                        {
                            result.HasPicture = true;
                        }
                        else if (!result.FrontCover)
                        {
                            // WM/Picture: [type:1][dataLen:4][mime\0\0][desc\0\0][image bytes]
                            var picSpan = body.AsSpan(off, valLen);
                            int limit = Math.Min(picSpan.Length - 12, 256);
                            for (int p = 5; p <= limit; p++)
                            {
                                if (IsRecognizedImage(picSpan[p..]))
                                {
                                    SetPicture(picSpan[p..], picSpan[0] == 3, result, includePicture: true);
                                    break;
                                }
                            }
                        }
                    }
                    off += valLen;
                }
            }

            pos += (long)objSize;
        }

        return result;
    }

    // ==================== Shared Helpers ====================

    private static bool IsLyricsTagName(string key) =>
        key.Equals("LYRICS", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("UNSYNCEDLYRICS", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("UNSYNCED LYRICS", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("SYNCEDLYRICS", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("SYNCED LYRICS", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("LRC", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("USLT", StringComparison.OrdinalIgnoreCase);

    private static void SetLyrics(string raw, LocalMusicMetadata result, bool preferSynced = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        string cleaned = raw.Trim();
        if (string.IsNullOrEmpty(result.Lyrics))
        {
            result.Lyrics = cleaned;
            return;
        }
        bool incomingTimed = cleaned.Contains('[') && cleaned.Contains(':');
        bool existingTimed = result.Lyrics.Contains('[') && result.Lyrics.Contains(':');
        if ((preferSynced || incomingTimed) && !existingTimed)
            result.Lyrics = cleaned;
    }

    private static void SetPicture(ReadOnlySpan<byte> data, bool front, LocalMusicMetadata result, bool includePicture)
    {
        if (!IsRecognizedImage(data)) return;
        result.HasPicture = true;
        if (!includePicture)
        {
            if (front) result.FrontCover = true;
            return;
        }
        if (result.Picture != null && !front) return;
        result.Picture = data.ToArray();
        result.FrontCover = front;
    }

    private static int TrySynchSafe(ReadOnlySpan<byte> value)
    {
        if (value.Length < 4 || (value[0] | value[1] | value[2] | value[3]) >= 128)
            return -1;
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

    private static bool Is(byte[] bytes, int offset, string ascii) => IsAscii(bytes.AsSpan(), offset, ascii);

    private static bool IsAscii(ReadOnlySpan<byte> bytes, int offset, string ascii)
    {
        if (offset < 0 || offset + ascii.Length > bytes.Length) return false;
        for (int i = 0; i < ascii.Length; i++)
            if (bytes[offset + i] != ascii[i]) return false;
        return true;
    }

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    private static uint Be32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("Invalid or truncated audio metadata.");
    }
}
