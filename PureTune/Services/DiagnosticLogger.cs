using System.IO;
using System.Text;

namespace CloudLitePlayer.Services;

/// <summary>
/// 轻量诊断日志（%APPDATA%\CloudLitePlayer\logs\app.log），自动 512KB 滚动轮转，
/// 不记录 Cookie / Token 等敏感信息，配合根目录「收集诊断日志.bat」一键打包排查问题。
/// </summary>
public static class DiagnosticLogger
{
    private static readonly object Sync = new();
    private static readonly string LogDir = Path.Combine(AppPaths.DataDirectory, "logs");
    private static readonly string LogFile = Path.Combine(LogDir, "app.log");
    private static readonly string PrevLogFile = Path.Combine(LogDir, "app.prev.log");
    private const long MaxBytes = 512 * 1024;

    public static void Info(string category, string message) => Write("INFO", category, message);
    public static void Warn(string category, string message) => Write("WARN", category, message);
    public static void Error(string category, string message, Exception? ex = null)
    {
        string detail = ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERR ", category, detail);
    }

    private static void Write(string level, string category, string message)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(LogDir);
                if (File.Exists(LogFile) && new FileInfo(LogFile).Length > MaxBytes)
                {
                    if (File.Exists(PrevLogFile))
                        File.Delete(PrevLogFile);
                    File.Move(LogFile, PrevLogFile);
                }

                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{category}] {message}{Environment.NewLine}";
                File.AppendAllText(LogFile, line, Encoding.UTF8);
            }
        }
        catch { }
    }
}
