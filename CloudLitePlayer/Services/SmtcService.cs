using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Media;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace CloudLitePlayer.Services;

/// <summary>
/// Windows 原生系统媒体传输控制（SMTC）：
/// 通过 WinRT MediaPlayer.SystemMediaTransportControls 注册（无需手写 COM Interop，Win10 / Win11 100% 稳定显示）：
/// - Win11 Win+A 控制中心 & 锁屏界面显示实时封面、歌名、歌手与切歌控制卡片；
/// - Win10 音量浮窗显示媒体卡片；
/// - 键盘物理多媒体键与蓝牙耳机 AVRCP 按键开箱即用。
/// 不走 MediaPlayer 音频播放（音频仍由 BASS 引擎处理），无后台轮询线程，闲置 CPU 0%。
/// </summary>
public sealed class SmtcService : IDisposable
{
    private MediaPlayer? _dummyPlayer;
    private SystemMediaTransportControls? _smtc;
    private InMemoryRandomAccessStream? _thumbStream;
    private bool _disposed;

    public event Action? PlayRequested;
    public event Action? PauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;

    public bool Initialize(IntPtr hwnd)
    {
        if (_smtc != null)
            return true;

        try
        {
            _dummyPlayer = new MediaPlayer();
            // 关闭 MediaPlayer 自带 CommandManager，完全交由我们的 BASS 引擎接管 SMTC 按钮与状态
            _dummyPlayer.CommandManager.IsEnabled = false;
            _smtc = _dummyPlayer.SystemMediaTransportControls;

            if (_smtc == null)
                return false;

            _smtc.IsEnabled = true;
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.IsNextEnabled = true;
            _smtc.IsPreviousEnabled = true;
            _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
            _smtc.ButtonPressed += OnButtonPressed;

            DiagnosticLogger.Info("SMTC", "Windows SMTC initialized successfully via MediaPlayer.");
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Error("SMTC", $"SMTC initialization failed: {ex.Message}");
            _smtc = null;
            try { _dummyPlayer?.Dispose(); } catch { }
            _dummyPlayer = null;
            return false;
        }
    }

    private void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        switch (args.Button)
        {
            case SystemMediaTransportControlsButton.Play:
                PlayRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.Pause:
                PauseRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.Next:
                NextRequested?.Invoke();
                break;
            case SystemMediaTransportControlsButton.Previous:
                PreviousRequested?.Invoke();
                break;
        }
    }

    public void UpdatePlaybackState(bool isPlaying)
    {
        if (_smtc == null || _disposed) return;
        try
        {
            _smtc.IsEnabled = true;
            var state = isPlaying ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
            bool changed = _smtc.PlaybackStatus != state;
            _smtc.PlaybackStatus = state;
            if (changed && _metadata.Title.Length > 0) Publish();
        }
        catch { }
    }

    private (string Title, string Artist, string Album) _metadata = ("", "", "");
    private int _revision;

    public void UpdateMetadata(string title, string artist, string album)
    {
        if (_smtc == null || _disposed) return;
        ++_revision;
        _metadata = (string.IsNullOrWhiteSpace(title) ? "PureTune" : title, artist ?? "", album ?? "");
        var old = _thumbStream;
        _thumbStream = null;
        Publish();
        old?.Dispose();
    }

    // 每次提交同一首歌的完整快照，避免封面异步到达时覆盖文字。
    private void Publish()
    {
        if (_smtc == null || _disposed) return;
        try
        {
            var updater = _smtc.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            var music = updater.MusicProperties;
            music.Title = _metadata.Title;
            music.Artist = _metadata.Artist;
            music.AlbumTitle = _metadata.Album;
            updater.Thumbnail = _thumbStream == null ? null : RandomAccessStreamReference.CreateFromStream(_thumbStream);
            updater.Update();
        }
        catch (Exception ex) { DiagnosticLogger.Error("SMTC", $"Media update failed: {ex.HResult:X8}"); }
    }

    public async Task UpdateThumbnailAsync(byte[]? imageBytes)
    {
        if (_smtc == null || _disposed) return;
        int revision = ++_revision;
        InMemoryRandomAccessStream? next = null;
        try
        {
            if (imageBytes is { Length: > 0 })
            {
                next = new InMemoryRandomAccessStream();
                await next.WriteAsync(imageBytes.AsBuffer()).AsTask();
                next.Seek(0);
            }
            if (_disposed || revision != _revision) return;
            var old = _thumbStream;
            _thumbStream = next;
            next = null;
            Publish();
            old?.Dispose();
        }
        catch (Exception ex) { DiagnosticLogger.Error("SMTC", $"Artwork failed: {ex.HResult:X8}"); }
        finally { next?.Dispose(); }
    }

    public void UpdateTimeline(TimeSpan position, TimeSpan duration)
    {
        if (_smtc == null || _disposed || duration <= TimeSpan.Zero) return;
        try
        {
            var props = new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                MinSeekTime = TimeSpan.Zero,
                Position = position < TimeSpan.Zero ? TimeSpan.Zero : (position > duration ? duration : position),
                MaxSeekTime = duration,
                EndTime = duration
            };
            _smtc.UpdateTimelineProperties(props);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _thumbStream?.Dispose(); } catch { }
        _thumbStream = null;
        if (_smtc != null)
        {
            try
            {
                _smtc.ButtonPressed -= OnButtonPressed;
                _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
                _smtc.IsEnabled = false;
            }
            catch { }
            _smtc = null;
        }
        try { _dummyPlayer?.Dispose(); } catch { }
        _dummyPlayer = null;
    }
}
