namespace Scribe.App.Speech;

/// <summary>
/// Finds the models folder. Only places the user controls are searched:
/// %SCRIBE_MODELS% (development), then %LOCALAPPDATA%\Scribe\models (installed app),
/// and in Debug builds the repo's ./models, found by walking up to the folder holding
/// Scribe.slnx and no further. Never C:\models or other shared folders: anyone on the
/// machine can create those, and a planted model would decide what text gets typed.
/// </summary>
internal static class ModelLocator
{
    /// <summary>Path of the model folder, or null when it is not on this machine.</summary>
    public static string? TryFind(string modelFolderName)
    {
        foreach (string root in Candidates())
        {
            string path = Path.Combine(root, modelFolderName);
            if (File.Exists(Path.Combine(path, "tokens.txt")))
                return path;
        }
        return null;
    }

    /// <summary>Path of a single model file in one of the models folders, or null.</summary>
    public static string? TryFindFile(string fileName)
    {
        foreach (string root in Candidates())
        {
            string path = Path.Combine(root, fileName);
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    private static IEnumerable<string> Candidates()
    {
        string? fromEnv = Environment.GetEnvironmentVariable("SCRIBE_MODELS");
        if (!string.IsNullOrWhiteSpace(fromEnv))
            yield return fromEnv;

        yield return AppPaths.Models;

#if DEBUG
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Scribe.slnx")))
            {
                yield return Path.Combine(dir.FullName, "models");
                break;
            }
        }
#endif
    }
}
