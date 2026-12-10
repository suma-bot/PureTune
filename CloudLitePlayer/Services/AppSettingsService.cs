using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public class AppSettings
{
    // RosePaper (默认绯红浅白), Porcelain, WarmSand, Carbon, PureBlack, Dynamic
    public string ThemePreset { get; set; } = "RosePaper";
    public bool EnableAmbientMotion { get; set; } = true;
    public bool EnableLyricBlur { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool UltraLowMemoryMode { get; set; } = false;
    public int TargetFps { get; set; } = 144;
    public int PauseFadeMs { get; set; } = 650;
    public AudioQuality Quality { get; set; } = AudioQuality.ExHigh;
    public AudioQuality QQQuality { get; set; } = AudioQuality.ExHigh;
    public bool ShowLyricsTranslation { get; set; } = true;

    // 桌面顶层歌词设置（特调版默认最小化自动开启；标准版默认关闭）
    public bool? DesktopLyricsOnMinimize { get; set; }
    // 鼠标穿透模式（开启后悬停不显示任何按钮/背板，鼠标直接穿透点击底层应用）
    public bool DesktopLyricsClickThrough { get; set; } = false;
    // "Immersive"（歌词页滚动多行模式）或 "Classic"（传统单行模式）
    public string DesktopLyricsStyle { get; set; } = "Immersive";
    public double DesktopLyricsFontSize { get; set; } = 26.0;
    public double DesktopLyricsImmersiveFontSize { get; set; } = 22.0;
    public double DesktopLyricsOpacity { get; set; } = 0.92;
    public double DesktopLyricsWidth { get; set; } = 740.0;
    public double DesktopLyricsHeight { get; set; } = 152.0;
    public double DesktopLyricsImmersiveWidth { get; set; } = 460.0;
    public double DesktopLyricsImmersiveHeight { get; set; } = 360.0;
    public double? DesktopLyricsLeft { get; set; }
    public double? DesktopLyricsTop { get; set; }
}

public static class AppSettingsService
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "CloudLitePlayer",
        "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch { }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            var dir = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings));
        }
        catch { }
    }
}
