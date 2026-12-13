namespace Scribe.App;

/// <summary>
/// Where Scribe keeps things. %LOCALAPPDATA%\Scribe is also the Velopack install root
/// (the app itself lives in its "current" subfolder), so uninstalling removes the model and
/// the log with the app. Settings are small and roam with the profile.
/// </summary>
internal static class AppPaths
{
    public static string LocalRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Scribe");

    public static string Models { get; } = Path.Combine(LocalRoot, "models");

    public static string Settings { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Scribe", "settings.json");
}
