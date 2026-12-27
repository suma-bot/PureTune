using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace CloudLitePlayer.Views;

public partial class InstallerWindow : Window
{
    internal const string AppUserModelId = "i-han9.PureTune";
    private const string RegistryKeyPath = @"Software\PureTune";
    private const string RegistryDirValue = "InstallDir";

    private readonly string _selfExe;
    private string _installDir = string.Empty;
    private string _targetExe = string.Empty;
    private bool _isUpgrade;

    public InstallerWindow()
    {
        InitializeComponent();

        _selfExe = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty;
        var initialDir = ResolveInitialInstallDir();
        ApplyInstallDir(initialDir);
    }

    private static string ResolveInitialInstallDir()
    {
        // 1. If previously installed, remember the exact directory for seamless in-place upgrade
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key?.GetValue(RegistryDirValue) is string saved && !string.IsNullOrWhiteSpace(saved))
                return saved;
        }
        catch { }

        // 2. Prefer non-C fixed drive (D:\PureTune, E:\PureTune, ...)
        try
        {
            var nonCDrive = DriveInfo.GetDrives()
                .Where(d => d.IsReady && d.DriveType == DriveType.Fixed &&
                            !d.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase))
                .OrderBy(d => d.Name)
                .FirstOrDefault();

            if (nonCDrive != null)
                return Path.Combine(nonCDrive.RootDirectory.FullName, "PureTune");
        }
        catch { }

        // 3. Fallback only if machine has only a C: drive
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PureTune");
    }

    private void ApplyInstallDir(string dir)
    {
        _installDir = dir.TrimEnd('\\');
        _targetExe = Path.Combine(_installDir, "PureTune.exe");
        _isUpgrade = File.Exists(_targetExe);

        PathText.Text = _installDir;
        if (_isUpgrade)
        {
            TitleText.Text = "更新 PureTune";
            SubtitleText.Text = "已自动定位到上次安装目录，点击下方按钮将关闭旧程序并原地覆盖更新，登录状态与设置 100% 保留。";
            ActionBtnText.Text = "一键覆盖更新";
        }
        else
        {
            TitleText.Text = "安装 PureTune";
            SubtitleText.Text = "默认安装到非 C 盘目录，可自由更改位置 · 免环境依赖，自动创建桌面快捷方式。";
            ActionBtnText.Text = "立即安装";
        }
    }

    private void BrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择 PureTune 安装目录",
            InitialDirectory = Directory.Exists(_installDir)
                ? _installDir
                : Path.GetDirectoryName(_installDir) ?? "D:\\"
        };

        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            var chosen = dlg.FolderName;
            // Automatically append \PureTune if user picks a root or generic folder
            if (!chosen.EndsWith("PureTune", StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(Path.Combine(chosen, "PureTune.exe")))
            {
                chosen = Path.Combine(chosen, "PureTune");
            }
            ApplyInstallDir(chosen);
        }
    }

    private async void ActionBtn_Click(object sender, RoutedEventArgs e)
    {
        ActionBtn.IsEnabled = false;
        BrowseBtn.IsEnabled = false;
        if (CreateDesktopShortcutCheck != null) CreateDesktopShortcutCheck.IsEnabled = false;
        bool createDesktopShortcut = CreateDesktopShortcutCheck?.IsChecked != false;
        try
        {
            int selfPid = Environment.ProcessId;

            // 1. Close any running installed PureTune or legacy instances
            SetProgress(0.20, "正在关闭运行中的旧版本...");
            await Task.Run(() =>
            {
                foreach (var procName in new[] { "PureTune", "CloudLitePlayer" })
                {
                    foreach (var candidate in Process.GetProcessesByName(procName))
                    {
                        using var proc = candidate;
                        if (proc.Id == selfPid) continue;
                        try
                        {
                            if (proc.MainModule?.FileName is not string path || !string.Equals(
                                    Path.GetFullPath(path), Path.GetFullPath(_targetExe), StringComparison.OrdinalIgnoreCase)) continue;
                            proc.CloseMainWindow();
                            if (!proc.WaitForExit(1500)) { proc.Kill(entireProcessTree: true); proc.WaitForExit(3000); }
                        }
                        catch (InvalidOperationException) { } // already exited
                        catch (System.ComponentModel.Win32Exception) { } // cannot identify/control it; don't touch it
                    }
                }
            });
            await Task.Delay(350);

            // 2. Copy self cleanly to selected install location (atomic replace)
            SetProgress(0.55, _isUpgrade ? "正在原地覆盖更新程序..." : "正在安装程序文件...");
            Directory.CreateDirectory(_installDir);

            await Task.Run(() =>
            {
                if (string.IsNullOrEmpty(_selfExe) || !File.Exists(_selfExe))
                    throw new InvalidOperationException("无法定位当前安装包文件");

                if (!string.Equals(Path.GetFullPath(_selfExe), Path.GetFullPath(_targetExe), StringComparison.OrdinalIgnoreCase))
                {
                    var tempTarget = _targetExe + ".new";
                    File.Copy(_selfExe, tempTarget, overwrite: true);
                    File.Move(tempTarget, _targetExe, overwrite: true);
                }
            });

            // Save install path in HKCU so future updates automatically find and overwrite it
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
                key?.SetValue(RegistryDirValue, _installDir);
            }
            catch { }

            // 3. Create / overwrite Desktop & Start Menu shortcuts (and clean up any legacy shortcut)
            SetProgress(0.85, createDesktopShortcut ? "正在创建/覆盖桌面与开始菜单快捷方式..." : "正在更新开始菜单快捷方式...");
            await Task.Run(() =>
            {
                var desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                var startMenuDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);

                var desktopLnk = Path.Combine(desktopDir, "PureTune.lnk");
                var startMenuLnk = Path.Combine(startMenuDir, "PureTune.lnk");

                if (createDesktopShortcut)
                    CreateShortcut(desktopLnk, _targetExe, _installDir, "PureTune 轻量原生桌面音乐播放器");
                CreateShortcut(startMenuLnk, _targetExe, _installDir, "PureTune 轻量原生桌面音乐播放器");

                try { File.Delete(Path.Combine(desktopDir, "CloudLite Music.lnk")); } catch { }
                try { File.Delete(Path.Combine(startMenuDir, "CloudLite Music.lnk")); } catch { }
                try { SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero); } catch { }
            });

            SetProgress(1.0, _isUpgrade ? "更新完成！正在启动最新版本..." : "安装完成！正在启动 PureTune...");
            await Task.Delay(450);

            Process.Start(new ProcessStartInfo
            {
                FileName = _targetExe,
                WorkingDirectory = _installDir,
                UseShellExecute = true
            });

            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"安装/更新失败：{ex.Message}";
            ActionBtn.IsEnabled = true;
            BrowseBtn.IsEnabled = true;
            if (CreateDesktopShortcutCheck != null) CreateDesktopShortcutCheck.IsEnabled = true;
            ActionBtnText.Text = "重试";
        }
    }

    private void SetProgress(double ratio, string status)
    {
        StatusText.Text = status;
        ProgressFill.Width = Math.Max(0, 364 * Math.Clamp(ratio, 0.0, 1.0));
    }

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

    // 控制中心从开始菜单快捷方式及其 AppUserModel.ID 解析未打包应用的名称与图标。
    internal static void EnsurePlayerShortcut()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)
            || !string.Equals(Path.GetFileName(exe), "PureTune.exe", StringComparison.OrdinalIgnoreCase))
            return;
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (string.IsNullOrWhiteSpace(programs)) return;
        var link = Path.Combine(programs, "PureTune.lnk");
        bool updated = CreateShortcut(link, exe, Path.GetDirectoryName(exe)!, "PureTune 轻量原生桌面音乐播放器", syncPlayer: true);
        if (updated)
        {
            try { SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero); } catch { }
            CloudLitePlayer.Services.DiagnosticLogger.Info("SMTC", $"Updated Start Menu shortcut for Control Center identity: {exe}");
        }
    }

    private static bool CreateShortcut(string shortcutPath, string targetPath, string workingDir, string description, bool syncPlayer = false)
    {
        bool exists = File.Exists(shortcutPath);
        if (syncPlayer && exists)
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

                // 同名但指向其他程序的用户快捷方式保持原样。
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
            CloudLitePlayer.Services.DiagnosticLogger.Warn("SMTC", $"Shortcut sync failed: {ex.Message}");
            return false;
        }
        finally
        {
            if (shellLink != null && Marshal.IsComObject(shellLink))
                Marshal.FinalReleaseComObject(shellLink);
        }
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();
}
