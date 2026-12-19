using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace CloudLitePlayer.Views;

public partial class InstallerWindow : Window
{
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

    // 控制中心从开始菜单解析未打包应用的名称和图标。便携版换目录后同步旧入口。
    internal static void EnsurePlayerShortcut()
    {
        var exe = Environment.ProcessPath;
        if (!string.Equals(Path.GetFileName(exe), "PureTune.exe", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(exe) || !AppContext.BaseDirectory.Equals(
                Path.GetDirectoryName(exe) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return;
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (string.IsNullOrWhiteSpace(programs)) return;
        var link = Path.Combine(programs, "PureTune.lnk");
        CreateShortcut(link, exe, Path.GetDirectoryName(exe)!, "PureTune 轻量原生桌面音乐播放器", syncPlayer: true);
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string description, bool syncPlayer = false)
    {
        object? shell = null;
        object? link = null;
        try
        {
            bool exists = File.Exists(shortcutPath);
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            shell = Activator.CreateInstance(shellType);
            if (shell == null) return;
            if (exists && !syncPlayer)
            {
                try { File.SetAttributes(shortcutPath, FileAttributes.Normal); } catch { }
                try { File.Delete(shortcutPath); } catch { }
            }
            link = ((dynamic)shell).CreateShortcut(shortcutPath);
            dynamic shortcut = link;
            if (syncPlayer && exists)
            {
                string current = shortcut.TargetPath;
                if (string.Equals(current, targetPath, StringComparison.OrdinalIgnoreCase)) return;
                // 同名但指向其他程序的用户快捷方式保持原样。
                if (!string.Equals(Path.GetFileName(current), "PureTune.exe", StringComparison.OrdinalIgnoreCase)) return;
            }
            shortcut.TargetPath = targetPath;
            shortcut.WorkingDirectory = workingDir;
            if (!syncPlayer || !exists) shortcut.Description = description;
            shortcut.IconLocation = $"{targetPath},0";
            shortcut.Save();
        }
        catch { }
        finally
        {
            if (link != null && Marshal.IsComObject(link)) Marshal.FinalReleaseComObject(link);
            if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
        }
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();
}
