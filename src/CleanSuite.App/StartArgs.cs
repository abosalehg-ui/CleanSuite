using System.IO;

namespace CleanSuite.App;

/// <summary>Developer aids on the command line that the pages share, read once (see docs/DEVELOPMENT.md).</summary>
internal static class StartArgs
{
    private static readonly string[] Args = Environment.GetCommandLineArgs().Skip(1).ToArray();

    /// <summary>"--auto-scan": the page shown first starts its (read-only) scan by itself, for --snapshot checks.</summary>
    public static bool AutoScan { get; } = Args.Contains("--auto-scan");

    /// <summary>"--scan &lt;folder&gt;" (repeatable): the existing folders given.</summary>
    public static IReadOnlyList<string> ScanFolders { get; } = Enumerable.Range(0, Math.Max(0, Args.Length - 1))
        .Where(i => Args[i] == "--scan" && Directory.Exists(Args[i + 1])).Select(i => Path.GetFullPath(Args[i + 1])).ToList();
}
