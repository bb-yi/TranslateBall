using DesktopHost.Models;

namespace DesktopHost.Services;

public static class AppLanguageCatalog
{
    public static IReadOnlyList<LanguageDescriptor> DefaultLanguages { get; } =
    [
        new("zh", "Chinese"),
        new("en", "English")
    ];
}
