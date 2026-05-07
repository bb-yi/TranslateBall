namespace DesktopHost.Models;

public sealed record LanguageDescriptor(string Code, string Name);

public sealed record LanguagePair(string SourceLang, string TargetLang);

public sealed record SegmentDto(string Id, string Text);

public sealed record TranslationProviderMetadata(
    string Id,
    string Label,
    string Kind,
    bool FallbackUsed,
    string? FallbackReason);

public sealed record TranslationResponse(
    IReadOnlyList<SegmentDto> Segments,
    TranslationProviderMetadata? Provider);

public sealed record ProviderTestResult(
    bool Ok,
    TranslationProviderMetadata? Provider,
    string? Sample);

public sealed record LanguageState(
    IReadOnlyList<LanguageDescriptor> Languages,
    IReadOnlyList<string> InstalledPairs,
    bool DependenciesReady,
    string? DependencyError,
    bool UsingBundledPython);

public sealed record InstallModelsResult(
    IReadOnlyList<string> InstalledPairs,
    IReadOnlyList<LanguageDescriptor> Languages);

public sealed record SidecarError(string Code, string Message, bool Recoverable);

public sealed record SidecarNotification(string Event, object Payload);
