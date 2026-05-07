using System.IO;

namespace DesktopHost.Services;

public sealed class AppPaths
{
    public required string BaseDirectory { get; init; }
    public required string PanelDistDirectory { get; init; }
    public required string TranslatorSidecarDirectory { get; init; }
    public required string TranslatorScriptPath { get; init; }
    public required string BundledPythonPath { get; init; }
    public required string DevelopmentPythonPath { get; init; }
    public required string ModelsDirectory { get; init; }
    public required string LocalAppDataDirectory { get; init; }
    public required string WebViewUserDataDirectory { get; init; }

    public static AppPaths Detect()
    {
        var baseDirectory = AppContext.BaseDirectory;
        var repoRoot = FindRepositoryRoot(baseDirectory);

        var sourceTranslatorDirectory = Path.Combine(repoRoot, "src", "TranslatorSidecar");
        var outputTranslatorDirectory = Path.Combine(baseDirectory, "TranslatorSidecar");
        var translatorDirectory = ResolveFirstExistingPath(outputTranslatorDirectory, sourceTranslatorDirectory);

        var panelDistDirectory = ResolveFirstExistingPath(
            Path.Combine(baseDirectory, "PanelApp", "dist"),
            Path.Combine(repoRoot, "src", "PanelApp", "dist"));

        var localAppDataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TranslateBall");
        var isDevelopmentRun = IsDevelopmentBaseDirectory(baseDirectory, repoRoot);
        var developmentPythonPath = isDevelopmentRun
            ? Path.Combine(sourceTranslatorDirectory, ".venv", "Scripts", "python.exe")
            : Path.Combine(outputTranslatorDirectory, ".venv", "Scripts", "python.exe");

        return new AppPaths
        {
            BaseDirectory = baseDirectory,
            PanelDistDirectory = panelDistDirectory,
            TranslatorSidecarDirectory = translatorDirectory,
            TranslatorScriptPath = Path.Combine(translatorDirectory, "translator_sidecar.py"),
            BundledPythonPath = Path.Combine(translatorDirectory, "runtime", "python", "python.exe"),
            DevelopmentPythonPath = developmentPythonPath,
            ModelsDirectory = Path.Combine(localAppDataDirectory, "models"),
            LocalAppDataDirectory = localAppDataDirectory,
            WebViewUserDataDirectory = Path.Combine(localAppDataDirectory, "webview")
        };
    }

    private static string ResolveFirstExistingPath(params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (Directory.Exists(candidate) || File.Exists(candidate))
            {
                return candidate;
            }
        }

        return candidates[^1];
    }

    private static string FindRepositoryRoot(string startDirectory)
    {
        var current = new DirectoryInfo(startDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "TranslateBall.sln")) ||
                Directory.Exists(Path.Combine(current.FullName, "src", "TranslatorSidecar")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return Path.GetFullPath(Path.Combine(startDirectory, "..", "..", "..", "..", ".."));
    }

    private static bool IsDevelopmentBaseDirectory(string baseDirectory, string repoRoot)
    {
        var desktopHostBin = Path.GetFullPath(Path.Combine(repoRoot, "src", "DesktopHost", "bin"));
        var normalizedBase = Path.GetFullPath(baseDirectory);
        return normalizedBase.StartsWith(desktopHostBin, StringComparison.OrdinalIgnoreCase);
    }
}
