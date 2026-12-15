using System.Buffers.Binary;
using System.IO;
using System.Text;
using CloudLitePlayer.Services;

internal static class MetadataChecks
{
    public static void Run(Action<bool, string> check)
    {
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        static byte[] Big(int n) => [(byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n];
        static byte[] Frame(string id, byte[] payload) => [.. Encoding.ASCII.GetBytes(id), .. Big(payload.Length), 0, 0, .. payload];
        static byte[] Comment(string text)
        {
            var data = Encoding.UTF8.GetBytes(text);
            return [.. BitConverter.GetBytes(data.Length), .. data];
        }
        static byte[] Block(byte type, byte[] data) => [type, .. Big(data.Length)[1..], .. data];

        byte[] tag = [
            .. Frame("TIT2", [3, .. "歌名"u8]), .. Frame("TPE1", [3, .. "歌手"u8]),
            .. Frame("TALB", [3, .. "专辑"u8]), .. Frame("APIC", [0, .. "image/png"u8, 0, 3, 0, .. png])
        ];
        byte[] mp3 = [.. "ID3"u8, 3, 0, 0, 0, 0, (byte)(tag.Length >> 7), (byte)(tag.Length & 127), .. tag];
        var info = new byte[34];
        BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(10), (48000UL << 44) | 96000UL);
        byte[] flac = [.. "fLaC"u8, .. Block(0, info),
            .. Block(4, [.. Comment("test"), 3, 0, 0, 0, .. Comment("TITLE=歌名"), .. Comment("ARTIST=歌手"), .. Comment("ALBUM=专辑")]),
            .. Block(0x86, [.. Big(3), .. Big(9), .. "image/png"u8, .. Big(0), .. Big(1), .. Big(1),
                .. Big(24), .. Big(0), .. Big(png.Length), .. png])];
        var temp = Directory.CreateTempSubdirectory("pure-tune-tags-");
        try
        {
            foreach (var (suffix, bytes) in new[] { (".mp3", mp3), (".flac", flac) })
            {
                var path = Path.Combine(temp.FullName, "音乐 文件" + suffix);
                File.WriteAllBytes(path, bytes);
                var tags = LocalMusicMetadataReader.TryRead(path);
                check(tags is { Title: "歌名", Artist: "歌手", Album: "专辑", FrontCover: true }
                    && png.SequenceEqual(tags.Picture!), suffix + " tags and embedded front cover");
                if (suffix == ".flac") check(tags?.DurationMs == 2000, "FLAC duration from STREAMINFO");
                File.WriteAllBytes(path, bytes[..^1]);
                check(LocalMusicMetadataReader.TryRead(path) == null, suffix + " truncated metadata is ignored");
            }
        }
        finally { temp.Delete(recursive: true); }
    }
}
