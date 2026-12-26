namespace PeakCut.Core.Tools;

/// <summary>Well-known folders. Everything lives under %LOCALAPPDATA%\PeakCut unless overridden.</summary>
public static class AppPaths
{
    public static string Root { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PeakCut");

    public static string Tools => Ensure(Path.Combine(Root, "tools"));
    public static string Models => Ensure(Path.Combine(Root, "models"));
    public static string Jobs => Ensure(Path.Combine(Root, "jobs"));
    public static string SettingsFile => Path.Combine(Ensure(Root), "settings.json");

    /// <summary>Bundled assets (fonts) shipped next to the executable.</summary>
    public static string Assets => Path.Combine(AppContext.BaseDirectory, "assets");

    public static string Ensure(string dir)
    {
        Directory.CreateDirectory(dir);
        return dir;
    }
}
