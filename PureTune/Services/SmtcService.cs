using System.IO;
using System.Runtime.InteropServices;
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
    internal const string AppUserModelId = "i-han9.PureTune";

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

    // ─── Windows Control Center App Identity (Start Menu .lnk + AUMID) ──────

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr ptr;
        public IntPtr ptr2;
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCoClass { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PropertyKey pkey);
        void GetValue(ref PropertyKey key, out PropVariant pv);
        void SetValue(ref PropertyKey key, ref PropVariant pv);
        void Commit();
    }

    private static readonly PropertyKey PkeyAppUserModelId = new()
    {
        fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
        pid = 5
    };

    /// <summary>Windows 控制中心通过开始菜单快捷方式及其 System.AppUserModel.ID 解析未打包应用的名称与图标。</summary>
    internal static void EnsurePlayerShortcut()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)
            || !string.Equals(Path.GetFileName(exe), "PureTune.exe", StringComparison.OrdinalIgnoreCase))
            return;
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (string.IsNullOrWhiteSpace(programs)) return;
        var link = Path.Combine(programs, "PureTune.lnk");
        if (SyncShortcut(link, exe, Path.GetDirectoryName(exe)!, "PureTune 轻量原生桌面音乐播放器"))
        {
            try { SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero); } catch { }
            DiagnosticLogger.Info("SMTC", $"Updated Start Menu shortcut for Control Center identity: {exe}");
        }
    }

    private static bool SyncShortcut(string shortcutPath, string targetPath, string workingDir, string description)
    {
        bool exists = File.Exists(shortcutPath);
        if (exists)
        {
            IShellLinkW? probeLink = null;
            try
            {
                probeLink = (IShellLinkW)new ShellLinkCoClass();
                ((IPersistFile)probeLink).Load(shortcutPath, 0);
                var pathBuf = new System.Text.StringBuilder(1024);
                probeLink.GetPath(pathBuf, pathBuf.Capacity, IntPtr.Zero, 0);
                string currentTarget = pathBuf.ToString();

                var iconBuf = new System.Text.StringBuilder(1024);
                probeLink.GetIconLocation(iconBuf, iconBuf.Capacity, out int currentIconIdx);
                string currentIcon = iconBuf.ToString();

                string currentAumid = string.Empty;
                var probeStore = (IPropertyStore)probeLink;
                var key = PkeyAppUserModelId;
                probeStore.GetValue(ref key, out var existingPv);
                try
                {
                    if (existingPv.vt == 31 && existingPv.ptr != IntPtr.Zero)
                        currentAumid = Marshal.PtrToStringUni(existingPv.ptr) ?? string.Empty;
                }
                finally { PropVariantClear(ref existingPv); }

                if (!string.IsNullOrEmpty(currentTarget)
                    && !string.Equals(Path.GetFileName(currentTarget), "PureTune.exe", StringComparison.OrdinalIgnoreCase))
                    return false;

                if (string.Equals(currentTarget, targetPath, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(currentIcon, targetPath, StringComparison.OrdinalIgnoreCase)
                    && currentIconIdx == 0
                    && string.Equals(currentAumid, AppUserModelId, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch { }
            finally
            {
                if (probeLink != null && Marshal.IsComObject(probeLink))
                    Marshal.FinalReleaseComObject(probeLink);
            }
        }

        IShellLinkW? shellLink = null;
        try
        {
            if (exists)
            {
                try { File.SetAttributes(shortcutPath, FileAttributes.Normal); } catch { }
            }

            shellLink = (IShellLinkW)new ShellLinkCoClass();
            shellLink.SetPath(targetPath);
            shellLink.SetWorkingDirectory(workingDir);
            shellLink.SetDescription(description);
            shellLink.SetIconLocation(targetPath, 0);

            var propStore = (IPropertyStore)shellLink;
            var pv = new PropVariant
            {
                vt = 31, // VT_LPWSTR
                ptr = Marshal.StringToCoTaskMemUni(AppUserModelId)
            };
            try
            {
                var key = PkeyAppUserModelId;
                propStore.SetValue(ref key, ref pv);
                propStore.Commit();
            }
            finally { PropVariantClear(ref pv); }

            ((IPersistFile)shellLink).Save(shortcutPath, true);
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLogger.Warn("SMTC", $"Shortcut sync failed: {ex.Message}");
            return false;
        }
        finally
        {
            if (shellLink != null && Marshal.IsComObject(shellLink))
                Marshal.FinalReleaseComObject(shellLink);
        }
    }
}
