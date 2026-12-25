using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace CleanSuite.App;

/// <summary>Shows a file or folder in Windows Explorer; the one place that starts it.</summary>
internal static class ShellOpen
{
    /// <summary>Selects a file in its folder, opens a folder, or opens the parent folder of something that is gone. False when nothing could be shown.</summary>
    public static bool Reveal(string? path)
    {
        if (Arguments(path) is not { } args) return false;
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            using var p = Process.Start(new ProcessStartInfo(explorer, args) { UseShellExecute = false });
            return true;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException) { UiErrors.Log(e, "open in Explorer"); return false; }
    }

    internal static string? Arguments(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('"')) return null;
        if (File.Exists(path)) return $"/select,\"{path}\"";
        if (Directory.Exists(path)) return $"\"{path}\"";
        return Path.GetDirectoryName(path) is { Length: > 0 } parent && Directory.Exists(parent) ? $"\"{parent}\"" : null;
    }
}
