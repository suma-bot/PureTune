using System.IO;

namespace CloudLitePlayer.Services;

internal static class AppPaths
{
    // An explicit, absolute profile path is useful for portable installs and isolated UI tests.
    public static readonly string DataDirectory = Environment.GetEnvironmentVariable("PURETUNE_DATA_DIR") is { Length: > 0 } path
        && Path.IsPathFullyQualified(path) ? Path.GetFullPath(path)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CloudLitePlayer");
}
