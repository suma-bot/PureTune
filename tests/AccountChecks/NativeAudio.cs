using System.IO;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class NativeAudio
{
    // Requires an available Windows audio device. Both generated PCM sources contain silence.
    internal static async Task CheckAsync(string dir)
    {
        static void SilentWav(string path, int rate)
        {
            int bytes = rate * 2 * 2;
            using var w = new BinaryWriter(File.Create(path));
            w.Write("RIFF"u8); w.Write(36 + bytes); w.Write("WAVEfmt "u8); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(2 * rate);
            w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(bytes); w.Write(new byte[bytes]);
        }
        var first = new TrackItem { Source = MusicSource.Netease, Id = 20, Name = "PCM fixture A", DurationMs = 2000 };
        var second = new TrackItem { Source = MusicSource.QQ, Id = 20, ExternalId = "qqB", Name = "PCM fixture B", DurationMs = 2000 };
        var a = Path.Combine(dir, "a.wav"); var b = Path.Combine(dir, "b.wav");
        SilentWav(a, 44100); SilentWav(b, 48000);
        using var engine = new BassGaplessEngine { IsMuted = true, Volume = 0 };
        var advanced = new TaskCompletionSource<TrackItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.GaplessAdvanced += t => advanced.TrySetResult(t);
        engine.PlaybackFailed += (_, _, msg) => advanced.TrySetException(new InvalidOperationException(msg));
        if (!await engine.PlayAsync(first, a, true, null, true, default)) throw new InvalidOperationException("Native BASS mixer unavailable");
        if (!await engine.PreloadNextAsync(second, b, true, default) || !engine.HasPreloaded(TrackKey.From(second)) || engine.HasPreloaded(TrackKey.From(first)))
            throw new InvalidOperationException("Incorrect native preload identity");
        if (await advanced.Task.WaitAsync(TimeSpan.FromSeconds(8)) != second || !engine.HasLoadedTrack(TrackKey.From(second)))
            throw new InvalidOperationException("Wrong stream after native track end");
        Console.WriteLine("PASS: native BASS decoded 44.1/48 kHz silent PCM, preloaded the QQ fixture and advanced at the first stream's end");
    }
}
