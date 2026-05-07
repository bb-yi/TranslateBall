using System.Text.Json;
using System.Windows;
using System.ComponentModel;
using System.Windows.Input;
using System.IO;
using DesktopHost.Models;
using DesktopHost.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace DesktopHost;

public partial class PanelWindow : Window
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly TranslatorSidecarClient _sidecarClient;
    private readonly AppSettingsService _settingsService;
    private readonly AppPaths _paths = AppPaths.Detect();
    private readonly SemaphoreSlim _webViewInitLock = new(1, 1);
    private bool _webViewReady;
    private TaskCompletionSource<bool>? _navigationCompletion;
    private TaskCompletionSource<bool>? _bootstrapCompletion;
    private LanguageState? _lastLanguageState;
    private bool _allowClose;
    private string _currentPanelSessionId = string.Empty;
    private int _latestTranslationRevision;
    private const double PanelCornerRadius = 20;

    public event EventHandler? SizePresetChanged;

    public PanelWindow(TranslatorSidecarClient sidecarClient, AppSettingsService settingsService)
    {
        _sidecarClient = sidecarClient;
        _settingsService = settingsService;
        _sidecarClient.SidecarEventReceived += HandleSidecarEventReceived;

        InitializeComponent();

        Loaded += async (_, _) =>
        {
            WritePanelTrace("loaded");
            WindowRegionHelper.ApplyRoundedRegion(this, PanelCornerRadius);
            await EnsureWebViewReadyAsync();
        };
        SourceInitialized += (_, _) => WindowSwitcherVisibilityHelper.HideFromSwitcher(this);
        SizeChanged += (_, _) => WindowRegionHelper.ApplyRoundedRegion(this, PanelCornerRadius);
        Deactivated += HandlePanelDeactivated;
    }

    public bool PanelPinned => _settingsService.Current.PanelPinned;

    public void ApplySettings()
    {
        var preset = AppSettingsService.GetWindowSizePreset(_settingsService.Current.SizePreset);
        Width = preset.PanelWidth;
        Height = preset.PanelHeight;
        MinWidth = preset.PanelMinWidth;
        MinHeight = preset.PanelMinHeight;
        Topmost = _settingsService.Current.PanelPinned;
        PublishSettingsState();
    }

    public void SetPanelPinned(bool pinned)
    {
        _settingsService.SetPanelPinned(pinned);
        Topmost = pinned;
        PublishSettingsState();
    }

    public void SetSizePreset(string preset)
    {
        _settingsService.SetSizePreset(preset);
        ApplySettings();
        SizePresetChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<PanelSelfTestResult> RunSelfTestAsync(CancellationToken cancellationToken = default)
    {
        var startedAt = DateTimeOffset.Now;
        var result = new PanelSelfTestResult
        {
            StartedAt = startedAt,
            ModelsDirectory = _paths.ModelsDirectory,
            PanelDistDirectory = _paths.PanelDistDirectory,
            Steps = []
        };

        try
        {
            SetPanelPinned(false);
            SetSizePreset("compact");
            await EnsureWebViewReadyAsync();
            result.Steps.Add("webview-created");

            await WaitForTaskAsync(_navigationCompletion?.Task ?? Task.CompletedTask, TimeSpan.FromSeconds(20), cancellationToken);
            result.Steps.Add("navigation-completed");

            await WaitForDocumentReadyAsync(cancellationToken);
            result.Steps.Add("document-ready");

            await WaitForTaskAsync(_bootstrapCompletion?.Task ?? Task.CompletedTask, TimeSpan.FromSeconds(20), cancellationToken);
            result.Steps.Add("bootstrap-published");

            result.HiddenFromWindowSwitcher = WindowSwitcherVisibilityHelper.IsHiddenFromSwitcher(this);
            if (!result.HiddenFromWindowSwitcher)
            {
                throw new InvalidOperationException("Panel window still has an app-switcher style.");
            }
            result.Steps.Add("panel-hidden-from-switcher");

            result.ExternalCloseHidesPanel = VerifyExternalCloseHidesPanel();
            if (!result.ExternalCloseHidesPanel)
            {
                throw new InvalidOperationException("External panel close did not hide the panel safely.");
            }
            result.Steps.Add("external-close-hides-panel");

            var languageState = _lastLanguageState ?? await _sidecarClient.ListLanguagesAsync(cancellationToken);
            result.InstalledPairs = languageState.InstalledPairs.ToArray();
            result.DependenciesReady = languageState.DependenciesReady;
            result.DependencyError = languageState.DependencyError;
            if (!languageState.DependenciesReady)
            {
                throw new InvalidOperationException(languageState.DependencyError ?? "Translator dependencies are not ready.");
            }

            var requiredPairs = new[] { "zh-en", "en-zh" };
            var missingPairs = requiredPairs
                .Where(pair => !languageState.InstalledPairs.Contains(pair, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            if (missingPairs.Length > 0)
            {
                throw new InvalidOperationException($"Missing required model pairs: {string.Join(", ", missingPairs)}.");
            }
            result.Steps.Add("models-ready");
            result.PanelPinnedBeforeToggle = PanelPinned;

            SetPanelPinned(true);
            result.PanelPinnedAfterPin = Topmost;
            result.Steps.Add("pin-enabled");

            SetPanelPinned(false);
            result.PanelPinnedAfterUnpin = Topmost;
            result.Steps.Add("pin-disabled");

            SetSizePreset("mini");
            result.SizePresetAfterMini = _settingsService.Current.SizePreset;
            result.PanelWidthAfterMini = Width;
            result.PanelHeightAfterMini = Height;
            result.Steps.Add("mini-size-applied");

            SetSizePreset("compact");
            result.SizePresetAfterCompact = _settingsService.Current.SizePreset;
            result.PanelWidthAfterCompact = Width;
            result.PanelHeightAfterCompact = Height;
            result.Steps.Add("compact-size-applied");

            result.PanelMovedByHostMessage = await VerifyPanelMoveMessageAsync(cancellationToken);
            result.Steps.Add("panel-drag-message-verified");

            result.PanelResizedByHostMessage = await VerifyPanelResizeMessageAsync(cancellationToken);
            result.Steps.Add("panel-resize-message-verified");

            result.SmallResizeAccepted = VerifySmallResizeAccepted();
            result.Steps.Add("small-resize-accepted");

            var leftInput = "你好，世界。";
            await SetEditorTextAsync("left", leftInput);
            result.Steps.Add("left-input-set");
            var rightAfterLeft = await WaitForEditorTextAsync("right", text => IsMeaningfulTranslation(text, leftInput), TimeSpan.FromSeconds(25), cancellationToken);
            result.LeftToRightOutput = rightAfterLeft;
            result.Steps.Add("left-to-right-translated");
            result.ProviderMetadataVerified = await VerifyProviderMetadataAsync("right", cancellationToken);
            if (!result.ProviderMetadataVerified)
            {
                throw new InvalidOperationException("Translation provider metadata was not shown for offline fallback.");
            }
            result.Steps.Add("provider-metadata-verified");

            var rightInput = "Good morning.";
            var leftBeforeRightInput = await GetEditorTextAsync("left");
            await SetEditorTextAsync("right", rightInput);
            result.Steps.Add("right-input-set");
            var leftAfterRight = await WaitForEditorTextAsync(
                "left",
                text => IsMeaningfulTranslation(text, rightInput) &&
                        !string.Equals(text.Trim(), leftBeforeRightInput.Trim(), StringComparison.Ordinal),
                TimeSpan.FromSeconds(25),
                cancellationToken);
            result.RightToLeftOutput = leftAfterRight;
            result.Steps.Add("right-to-left-translated");

            var copiedText = await ClickCopyAndReadClipboardAsync("right", cancellationToken);
            result.CopyOutput = copiedText;
            if (!string.Equals(copiedText, rightInput, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Right copy button copied unexpected text: {copiedText}");
            }
            result.Steps.Add("copy-button-verified");

            var highlightVerified = await VerifySegmentHighlightAsync(cancellationToken);
            result.HighlightVerified = highlightVerified;
            result.Steps.Add("word-highlight-verified");

            result.HiddenAfterExternalClickWhenUnpinned = await VerifyExternalClickHidesWhenUnpinnedAsync(cancellationToken);
            if (!result.HiddenAfterExternalClickWhenUnpinned)
            {
                throw new InvalidOperationException("Unpinned panel stayed visible after an external click.");
            }
            result.Steps.Add("external-click-hides-unpinned");

            result.VisibleAfterExternalClickWhenPinned = await VerifyExternalClickKeepsPinnedPanelAsync(cancellationToken);
            if (!result.VisibleAfterExternalClickWhenPinned)
            {
                throw new InvalidOperationException("Pinned panel hid after an external click.");
            }
            result.Steps.Add("external-click-keeps-pinned");
            Show();
            Activate();

            result.EditorAutoGrowVerified = await VerifyEditorAutoGrowAsync(result, cancellationToken);
            if (!result.EditorAutoGrowVerified)
            {
                throw new InvalidOperationException(
                    $"Editor surface did not fill resized panel. Height={result.EditorExpandedHeight:N1}, BottomGap={result.EditorExpandedBottomGap:N1}.");
            }
            result.Steps.Add("editor-auto-grow-verified");

            result.CaretEditingVerified = await VerifyCaretEditingAsync(cancellationToken);
            if (!result.CaretEditingVerified)
            {
                throw new InvalidOperationException("Textarea caret editing did not insert text at the requested selection index.");
            }
            result.Steps.Add("caret-editing-verified");

            result.LinkedScrollVerified = await VerifyLinkedScrollAsync(result, cancellationToken);
            if (!result.LinkedScrollVerified)
            {
                throw new InvalidOperationException(
                    $"Linked scroll failed. Left={result.LinkedScrollLeftTop:N1}, Right={result.LinkedScrollRightTop:N1}.");
            }
            result.Steps.Add("linked-scroll-verified");

            result.NewlineNormalizationVerified = await VerifyNewlineNormalizationAsync(result, cancellationToken);
            if (!result.NewlineNormalizationVerified)
            {
                throw new InvalidOperationException($"Translation newline normalization failed: {result.NewlineNormalizationOutput}");
            }
            result.Steps.Add("newline-normalization-verified");

            result.UiVisible = IsVisible;
            result.WebViewReady = _webViewReady;
            result.Succeeded = true;
        }
        catch (Exception ex)
        {
            result.Succeeded = false;
            result.Error = ex.ToString();
            WritePanelTrace($"self-test-error:{ex}");
        }
        finally
        {
            try
            {
                SetPanelPinned(false);
                SetSizePreset("compact");
            }
            catch
            {
            }

            result.FinishedAt = DateTimeOffset.Now;
            WriteSelfTestResult(result);
            await CaptureSelfTestPreviewAsync();
        }

        return result;
    }

    public void ShowNear(Window anchor)
    {
        if (Owner is null && anchor != this)
        {
            Owner = anchor;
        }

        var area = SystemParameters.WorkArea;
        var preferredLeft = anchor.Left + anchor.Width + 18;
        if (preferredLeft + Width > area.Right - 12)
        {
            preferredLeft = anchor.Left - Width - 18;
        }

        Left = Math.Clamp(preferredLeft, area.Left + 12, area.Right - Width - 12);
        Top = Math.Clamp(anchor.Top + (anchor.Height / 2) - (Height / 2), area.Top + 12, area.Bottom - Height - 12);

        Show();
        WindowSwitcherVisibilityHelper.HideFromSwitcher(this);
        Activate();
        Focus();

        if (_webViewReady)
        {
            _ = PublishBootstrapStateAsync();
        }
    }

    public void AllowClose()
    {
        _allowClose = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _sidecarClient.SidecarEventReceived -= HandleSidecarEventReceived;
        base.OnClosed(e);
    }

    private void HandlePanelDeactivated(object? sender, EventArgs e)
    {
        if (_settingsService.Current.PanelPinned)
        {
            Topmost = true;
            return;
        }

        Hide();
    }

    private async Task EnsureWebViewReadyAsync()
    {
        if (_webViewReady)
        {
            return;
        }

        await _webViewInitLock.WaitAsync();
        try
        {
            if (_webViewReady)
            {
                return;
            }

            WritePanelTrace("ensure-webview-start");
            var indexPath = Path.Combine(_paths.PanelDistDirectory, "index.html");
            if (!File.Exists(indexPath))
            {
                WritePanelTrace($"missing-assets:{indexPath}");
                System.Windows.MessageBox.Show(
                    $"Panel assets are missing. Expected build output at:\n{indexPath}",
                    "TranslateBall",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            Directory.CreateDirectory(_paths.WebViewUserDataDirectory);

            try
            {
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: _paths.WebViewUserDataDirectory);
            await Browser.EnsureCoreWebView2Async(environment);
            Browser.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            Browser.CoreWebView2.Settings.IsStatusBarEnabled = false;
            Browser.CoreWebView2.Settings.IsZoomControlEnabled = false;
            Browser.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
            Browser.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "app.translateball.local",
                _paths.PanelDistDirectory,
                CoreWebView2HostResourceAccessKind.Allow);
            Browser.CoreWebView2.WebMessageReceived += HandleWebMessageReceived;
            Browser.CoreWebView2.NavigationCompleted += async (_, args) =>
            {
                WritePanelTrace($"navigation-completed:{args.IsSuccess}:{args.WebErrorStatus}");
                _navigationCompletion?.TrySetResult(args.IsSuccess);
                await PublishBootstrapStateAsync();
            };
            _navigationCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bootstrapCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Browser.Source = new Uri("https://app.translateball.local/index.html");

            _webViewReady = true;
            WritePanelTrace("ensure-webview-ready");
            }
            catch (Exception ex)
            {
                WritePanelTrace($"ensure-webview-error:{ex}");
                throw;
            }
        }
        finally
        {
            _webViewInitLock.Release();
        }
    }

    private async void HandleWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        UiMessageEnvelope? message;
        try
        {
            message = JsonSerializer.Deserialize<UiMessageEnvelope>(e.WebMessageAsJson, JsonOptions);
        }
        catch (JsonException)
        {
            return;
        }

        if (message?.Type is null)
        {
            return;
        }

        switch (message.Type)
        {
            case "ready":
                ResetTranslationRevision(message.Payload);
                await PublishBootstrapStateAsync();
                break;
            case "translate":
                if (message.Payload.HasValue)
                {
                    await HandleTranslateAsync(message.Payload.Value);
                }

                break;
            case "installModels":
                if (message.Payload.HasValue)
                {
                    await HandleInstallModelsAsync(message.Payload.Value);
                }

                break;
            case "copyText":
                if (message.Payload.HasValue &&
                    message.Payload.Value.TryGetProperty("text", out var textElement))
                {
                    var copied = await TrySetClipboardTextAsync(textElement.GetString() ?? string.Empty);
                    PostMessageToUi("copyComplete", new { ok = copied });
                }

                break;
            case "setPinned":
                if (message.Payload.HasValue &&
                    message.Payload.Value.TryGetProperty("pinned", out var pinnedElement))
                {
                    SetPanelPinned(pinnedElement.GetBoolean());
                }

                break;
            case "setSizePreset":
                if (message.Payload.HasValue &&
                    message.Payload.Value.TryGetProperty("preset", out var presetElement))
                {
                    SetSizePreset(presetElement.GetString() ?? "compact");
                }

                break;
            case "setTranslationRouting":
                if (message.Payload.HasValue)
                {
                    SetTranslationRouting(message.Payload.Value);
                }

                break;
            case "setProviderCredentials":
                if (message.Payload.HasValue)
                {
                    SetProviderCredentials(message.Payload.Value);
                }

                break;
            case "testProvider":
                if (message.Payload.HasValue)
                {
                    await HandleTestProviderAsync(message.Payload.Value);
                }

                break;
            case "movePanel":
                if (message.Payload.HasValue)
                {
                    MovePanelBy(message.Payload.Value);
                }

                break;
            case "resizePanel":
                if (message.Payload.HasValue)
                {
                    ResizePanelBy(message.Payload.Value);
                }

                break;
            case "hidePanel":
                Hide();
                break;
        }
    }

    private async Task PublishBootstrapStateAsync()
    {
        WritePanelTrace("publish-bootstrap-start");
        var languageState = await _sidecarClient.ListLanguagesAsync();
        _lastLanguageState = languageState;
        var payload = new
            {
                serviceReady = languageState.DependenciesReady,
                dependencyError = languageState.DependencyError,
                languageState.UsingBundledPython,
                languageState.InstalledPairs,
                languages = languageState.Languages.Count > 0
                    ? languageState.Languages
                    : AppLanguageCatalog.DefaultLanguages,
                translationMode = _settingsService.Current.TranslationMode,
                onlineProvider = _settingsService.Current.OnlineProvider,
                providerConfiguration = _settingsService.GetProviderConfigurationState()
            };

        Directory.CreateDirectory(_paths.LocalAppDataDirectory);
        File.WriteAllText(
            Path.Combine(_paths.LocalAppDataDirectory, "bootstrap-state.json"),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));

        PostMessageToUi("bootstrapState", payload);
        PublishSettingsState();
        _bootstrapCompletion?.TrySetResult(true);
        WritePanelTrace("publish-bootstrap-complete");
    }

    private async Task HandleTranslateAsync(JsonElement payload)
    {
        TranslationRequestPayload? request;
        try
        {
            request = payload.Deserialize<TranslationRequestPayload>(JsonOptions);
        }
        catch (JsonException)
        {
            return;
        }

        if (request is null)
        {
            return;
        }

        if (!MarkLatestTranslationRevision(request.PanelSessionId, request.Revision))
        {
            return;
        }

        try
        {
            var response = await _sidecarClient.TranslateSegmentsAsync(
                request.SourceLang,
                request.TargetLang,
                request.Segments,
                AppSettingsService.NormalizeTranslationMode(request.TranslationMode ?? _settingsService.Current.TranslationMode),
                AppSettingsService.NormalizeOnlineProvider(request.OnlineProvider ?? _settingsService.Current.OnlineProvider),
                _settingsService.GetSidecarProviderConfigs());

            if (!IsLatestTranslationRevision(request.PanelSessionId, request.Revision))
            {
                return;
            }

            PostMessageToUi(
                "translationResult",
                new
                {
                    request.Revision,
                    request.SourceSide,
                    response.Segments,
                    response.Provider
                });
        }
        catch (SidecarRequestException ex)
        {
            if (!IsLatestTranslationRevision(request.PanelSessionId, request.Revision))
            {
                return;
            }

            PostMessageToUi(
                "translationError",
                new
                {
                    request.Revision,
                    request.SourceSide,
                    error = ex.Error
            });
        }
    }

    private void ResetTranslationRevision(JsonElement? payload)
    {
        var sessionId = string.Empty;
        if (payload.HasValue &&
            payload.Value.TryGetProperty("panelSessionId", out var sessionElement))
        {
            sessionId = sessionElement.GetString() ?? string.Empty;
        }

        Volatile.Write(ref _latestTranslationRevision, 0);
        Volatile.Write(ref _currentPanelSessionId, sessionId);
    }

    private bool MarkLatestTranslationRevision(string panelSessionId, int revision)
    {
        if (!IsCurrentPanelSession(panelSessionId))
        {
            return false;
        }

        while (true)
        {
            if (!IsCurrentPanelSession(panelSessionId))
            {
                return false;
            }

            var current = Volatile.Read(ref _latestTranslationRevision);
            if (revision < current)
            {
                return false;
            }

            if (revision == current)
            {
                return true;
            }

            if (Interlocked.CompareExchange(ref _latestTranslationRevision, revision, current) == current)
            {
                return true;
            }
        }
    }

    private bool IsLatestTranslationRevision(string panelSessionId, int revision)
    {
        return IsCurrentPanelSession(panelSessionId) &&
               revision == Volatile.Read(ref _latestTranslationRevision);
    }

    private bool IsCurrentPanelSession(string panelSessionId)
    {
        var currentSessionId = Volatile.Read(ref _currentPanelSessionId);
        return !string.IsNullOrEmpty(panelSessionId) &&
               string.Equals(panelSessionId, currentSessionId, StringComparison.Ordinal);
    }

    private async Task HandleInstallModelsAsync(JsonElement payload)
    {
        InstallModelsPayload? request;
        try
        {
            request = payload.Deserialize<InstallModelsPayload>(JsonOptions);
        }
        catch (JsonException)
        {
            return;
        }

        if (request is null)
        {
            return;
        }

        try
        {
            var result = await _sidecarClient.InstallModelsAsync(request.Pairs);
            PostMessageToUi(
                "modelsInstalled",
                new
                {
                    result.InstalledPairs,
                    result.Languages
                });
            await PublishBootstrapStateAsync();
        }
        catch (SidecarRequestException ex)
        {
            PostMessageToUi("installationError", new { error = ex.Error });
        }
    }

    private void HandleSidecarEventReceived(object? sender, SidecarNotification notification)
    {
        if (notification.Event != "installProgress")
        {
            return;
        }

        Dispatcher.Invoke(() => PostMessageToUi("installProgress", notification.Payload));
    }

    private void PostMessageToUi(string type, object payload)
    {
        if (!_webViewReady || Browser.CoreWebView2 is null)
        {
            return;
        }

        var json = JsonSerializer.Serialize(new { type, payload }, JsonOptions);
        Browser.CoreWebView2.PostWebMessageAsJson(json);
    }

    private void PublishSettingsState()
    {
        PostMessageToUi(
            "settingsChanged",
            new
            {
                _settingsService.Current.SizePreset,
                _settingsService.Current.PanelPinned,
                panelWidth = Width,
                panelHeight = Height,
                _settingsService.Current.TranslationMode,
                _settingsService.Current.OnlineProvider,
                providerConfiguration = _settingsService.GetProviderConfigurationState()
            });
    }

    private void SetTranslationRouting(JsonElement payload)
    {
        var mode = payload.TryGetProperty("mode", out var modeElement)
            ? modeElement.GetString() ?? "auto"
            : "auto";
        var provider = payload.TryGetProperty("provider", out var providerElement)
            ? providerElement.GetString() ?? "baidu"
            : "baidu";

        _settingsService.SetTranslationRouting(mode, provider);
        PublishSettingsState();
    }

    private void SetProviderCredentials(JsonElement payload)
    {
        SaveProviderCredentialsFromPayload(payload);
        PublishSettingsState();
    }

    private async Task HandleTestProviderAsync(JsonElement payload)
    {
        var provider = SaveProviderCredentialsFromPayload(payload);
        PublishSettingsState();

        try
        {
            var result = await _sidecarClient.TestProviderAsync(provider, _settingsService.GetSidecarProviderConfigs());
            PostMessageToUi(
                "providerTestResult",
                new
                {
                    requestedProvider = provider,
                    result.Ok,
                    providerMetadata = result.Provider,
                    result.Sample
                });
        }
        catch (SidecarRequestException ex)
        {
            PostMessageToUi("providerTestError", new { provider, error = ex.Error });
        }
    }

    private string SaveProviderCredentialsFromPayload(JsonElement payload)
    {
        var provider = payload.TryGetProperty("provider", out var providerElement)
            ? providerElement.GetString() ?? "baidu"
            : "baidu";
        var appId = payload.TryGetProperty("appId", out var appIdElement)
            ? appIdElement.GetString() ?? string.Empty
            : string.Empty;
        var secret = payload.TryGetProperty("secret", out var secretElement)
            ? secretElement.GetString() ?? string.Empty
            : string.Empty;
        var apiKey = payload.TryGetProperty("apiKey", out var apiKeyElement)
            ? apiKeyElement.GetString() ?? string.Empty
            : string.Empty;

        _settingsService.SetProviderCredentials(provider, appId, secret, apiKey);
        return AppSettingsService.NormalizeOnlineProvider(provider);
    }

    private void HandleDragSurfaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        try
        {
            DragMove();
        }
        catch
        {
        }
    }

    private void MovePanelBy(JsonElement payload)
    {
        var deltaX = ReadDouble(payload, "deltaX");
        var deltaY = ReadDouble(payload, "deltaY");
        if (Math.Abs(deltaX) < 0.1 && Math.Abs(deltaY) < 0.1)
        {
            return;
        }

        var area = SystemParameters.WorkArea;
        Left = Math.Clamp(Left + deltaX, area.Left + 6, area.Right - Width - 6);
        Top = Math.Clamp(Top + deltaY, area.Top + 6, area.Bottom - Height - 6);
    }

    private void ResizePanelBy(JsonElement payload)
    {
        var edge = payload.TryGetProperty("edge", out var edgeElement)
            ? edgeElement.GetString() ?? string.Empty
            : string.Empty;
        var deltaX = ReadDouble(payload, "deltaX");
        var deltaY = ReadDouble(payload, "deltaY");
        if (edge.Length == 0 || (Math.Abs(deltaX) < 0.1 && Math.Abs(deltaY) < 0.1))
        {
            return;
        }

        var area = SystemParameters.WorkArea;
        var left = Left;
        var top = Top;
        var width = Width;
        var height = Height;
        var right = left + width;
        var bottom = top + height;

        if (edge.Contains('e'))
        {
            width = Math.Clamp(width + deltaX, MinWidth, area.Right - left - 6);
        }

        if (edge.Contains('s'))
        {
            height = Math.Clamp(height + deltaY, MinHeight, area.Bottom - top - 6);
        }

        if (edge.Contains('w'))
        {
            var nextLeft = Math.Clamp(left + deltaX, area.Left + 6, right - MinWidth);
            left = nextLeft;
            width = right - nextLeft;
        }

        if (edge.Contains('n'))
        {
            var nextTop = Math.Clamp(top + deltaY, area.Top + 6, bottom - MinHeight);
            top = nextTop;
            height = bottom - nextTop;
        }

        Left = left;
        Top = top;
        Width = width;
        Height = height;
        PublishSettingsState();
    }

    private static double ReadDouble(JsonElement payload, string propertyName)
    {
        if (!payload.TryGetProperty(propertyName, out var element))
        {
            return 0;
        }

        return element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var value)
            ? value
            : 0;
    }

    private sealed record UiMessageEnvelope(string Type, JsonElement? Payload);
    private sealed record SurfaceMetrics(double Height, double BottomGap);
    private sealed record ScrollMetrics(double LeftTop, double RightTop, double LeftRatio, double RightRatio);
    private sealed record CaretScriptResult(bool Ok, string? Error, string? Value, int SelectionStart);

    private sealed record TranslationRequestPayload(
        string PanelSessionId,
        int Revision,
        string SourceSide,
        string SourceLang,
        string TargetLang,
        IReadOnlyList<SegmentDto> Segments,
        string? TranslationMode = null,
        string? OnlineProvider = null);

    private sealed record InstallModelsPayload(IReadOnlyList<LanguagePair> Pairs);

    private void WritePanelTrace(string message)
    {
        try
        {
            Directory.CreateDirectory(_paths.LocalAppDataDirectory);
            File.AppendAllText(
                Path.Combine(_paths.LocalAppDataDirectory, "panel-trace.log"),
                $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private async Task WaitForDocumentReadyAsync(CancellationToken cancellationToken)
    {
        await WaitForConditionAsync(
            async () =>
            {
                var readyStateJson = await Browser.CoreWebView2.ExecuteScriptAsync("document.readyState");
                var readyState = JsonSerializer.Deserialize<string>(readyStateJson);
                return readyState is "interactive" or "complete";
            },
            TimeSpan.FromSeconds(20),
            cancellationToken);
    }

    private async Task SetEditorTextAsync(string side, string value)
    {
        var script = $$"""
            (() => {
              const editor = document.querySelector('[data-testid="{{side}}-editor"]');
              if (!editor) {
                return { ok: false, error: 'editor-not-found' };
              }
              editor.focus();
              const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set;
              setter.call(editor, {{JsonSerializer.Serialize(value)}});
              editor.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: '' }));
              return { ok: true, value: editor.value };
            })();
            """;

        var response = await Browser.CoreWebView2.ExecuteScriptAsync(script);
        var payload = JsonSerializer.Deserialize<ScriptResult>(response, JsonOptions);
        if (payload?.Ok != true)
        {
            throw new InvalidOperationException($"Unable to set {side} editor text: {payload?.Error ?? response}");
        }
    }

    private async Task<string> GetEditorTextAsync(string side)
    {
        var script = $$"""
            (() => {
              const editor = document.querySelector('[data-testid="{{side}}-editor"]');
              return editor ? editor.value : null;
            })();
            """;
        var response = await Browser.CoreWebView2.ExecuteScriptAsync(script);
        return JsonSerializer.Deserialize<string?>(response, JsonOptions) ?? string.Empty;
    }

    private async Task<string> WaitForEditorTextAsync(
        string side,
        Func<string, bool> predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        string lastValue = string.Empty;
        await WaitForConditionAsync(
            async () =>
            {
                lastValue = await GetEditorTextAsync(side);
                return predicate(lastValue);
            },
            timeout,
            cancellationToken);
        return lastValue;
    }

    private async Task<string> ClickCopyAndReadClipboardAsync(string side, CancellationToken cancellationToken)
    {
        var script = $$"""
            (() => {
              const button = document.querySelector('[data-testid="{{side}}-copy"]');
              if (!button) {
                return { ok: false, error: 'copy-button-not-found' };
              }
              button.click();
              return { ok: true };
            })();
            """;
        var response = await Browser.CoreWebView2.ExecuteScriptAsync(script);
        var payload = JsonSerializer.Deserialize<ScriptResult>(response, JsonOptions);
        if (payload?.Ok != true)
        {
            throw new InvalidOperationException($"Unable to click {side} copy button: {payload?.Error ?? response}");
        }

        string clipboardText = string.Empty;
        await WaitForConditionAsync(
            () =>
            {
                clipboardText = TryGetClipboardText();
                return Task.FromResult(!string.IsNullOrEmpty(clipboardText));
            },
            TimeSpan.FromSeconds(5),
            cancellationToken);
        return clipboardText;
    }

    private async Task<bool> VerifySegmentHighlightAsync(CancellationToken cancellationToken)
    {
        var script = """
            (() => {
              const token = document.querySelector('[data-testid="right-token"][data-word="true"]');
              if (!token) {
                return { ok: false, error: 'word-token-not-found' };
              }
              const rect = token.getBoundingClientRect();
              const clientX = rect.left + rect.width / 2;
              const clientY = rect.top + rect.height / 2;
              const hit = document.elementFromPoint(clientX, clientY);
              if (hit !== token) {
                return { ok: false, error: `visible-token-not-hit:${hit?.className ?? 'none'}` };
              }

              for (const eventName of ['pointerover', 'pointerenter', 'pointermove']) {
                token.dispatchEvent(new PointerEvent(eventName, {
                  bubbles: eventName !== 'pointerenter',
                  clientX,
                  clientY,
                  pointerType: 'mouse'
                }));
              }
              token.dispatchEvent(new MouseEvent('mouseover', { bubbles: true, clientX, clientY }));
              return { ok: true, value: token.dataset.highlightKey || '' };
            })();
            """;
        var response = await Browser.CoreWebView2.ExecuteScriptAsync(script);
        var payload = JsonSerializer.Deserialize<ScriptResult>(response, JsonOptions);
        if (payload?.Ok != true || string.IsNullOrWhiteSpace(payload.Value))
        {
            throw new InvalidOperationException($"Unable to hover segment chip: {payload?.Error ?? response}");
        }

        var highlightKey = payload.Value;
        await WaitForConditionAsync(
            async () =>
            {
                var activeScript = $$"""
                    (() => {
                      const leftActive = document.querySelectorAll('[data-testid="left-token"].active').length;
                      const rightActive = document.querySelectorAll('[data-testid="right-token"].active').length;
                      const leftSegment = document.querySelectorAll('[data-testid="left-token"].segmentActive').length;
                      return rightActive >= 1 && (leftActive >= 1 || leftSegment >= 1);
                    })();
                    """;
                var activeJson = await Browser.CoreWebView2.ExecuteScriptAsync(activeScript);
                return JsonSerializer.Deserialize<bool>(activeJson, JsonOptions);
            },
            TimeSpan.FromSeconds(5),
            cancellationToken);
        return true;
    }

    private async Task<bool> VerifyExternalClickHidesWhenUnpinnedAsync(CancellationToken cancellationToken)
    {
        SetPanelPinned(false);
        Show();
        Activate();
        await ActivateExternalProbeAsync(cancellationToken);
        return !IsVisible;
    }

    private async Task<bool> VerifyExternalClickKeepsPinnedPanelAsync(CancellationToken cancellationToken)
    {
        SetPanelPinned(true);
        Show();
        Activate();
        await ActivateExternalProbeAsync(cancellationToken);
        var visibleAndTopmost = IsVisible && Topmost;
        SetPanelPinned(false);
        Activate();
        return visibleAndTopmost;
    }

    private bool VerifyExternalCloseHidesPanel()
    {
        Show();
        Close();
        var hiddenWithoutDisposal = !IsVisible && Browser is not null;
        Show();
        WindowSwitcherVisibilityHelper.HideFromSwitcher(this);
        Activate();
        return hiddenWithoutDisposal;
    }

    private async Task ActivateExternalProbeAsync(CancellationToken cancellationToken)
    {
        Window? probe = null;
        try
        {
            probe = new Window
            {
                Width = 160,
                Height = 90,
                Left = SystemParameters.WorkArea.Left + 24,
                Top = SystemParameters.WorkArea.Top + 24,
                WindowStyle = WindowStyle.ToolWindow,
                ShowInTaskbar = false,
                Topmost = true,
                Title = "TranslateBall Self Test Probe"
            };
            probe.Show();
            probe.Activate();
            await Task.Delay(250, cancellationToken);
        }
        finally
        {
            probe?.Close();
        }
    }

    private async Task<bool> VerifyPanelMoveMessageAsync(CancellationToken cancellationToken)
    {
        var area = SystemParameters.WorkArea;
        Left = area.Left + Math.Min(260, Math.Max(24, area.Width - Width - 80));
        Top = area.Top + Math.Min(180, Math.Max(24, area.Height - Height - 80));
        var initialLeft = Left;
        var initialTop = Top;

        await Browser.CoreWebView2.ExecuteScriptAsync("""
            (() => {
              window.chrome.webview.postMessage({ type: 'movePanel', payload: { deltaX: 36, deltaY: 24 } });
              return true;
            })();
            """);

        await WaitForConditionAsync(
            () => Task.FromResult(Math.Abs(Left - (initialLeft + 36)) < 2 && Math.Abs(Top - (initialTop + 24)) < 2),
            TimeSpan.FromSeconds(5),
            cancellationToken);
        return true;
    }

    private async Task<bool> VerifyPanelResizeMessageAsync(CancellationToken cancellationToken)
    {
        SetSizePreset("compact");
        var area = SystemParameters.WorkArea;
        Left = Math.Clamp(area.Left + 160, area.Left + 6, area.Right - Width - 100);
        Top = Math.Clamp(area.Top + 140, area.Top + 6, area.Bottom - Height - 100);
        var initialWidth = Width;
        var initialHeight = Height;

        await Browser.CoreWebView2.ExecuteScriptAsync("""
            (() => {
              window.chrome.webview.postMessage({ type: 'resizePanel', payload: { edge: 'se', deltaX: 42, deltaY: 32 } });
              return true;
            })();
            """);

        await WaitForConditionAsync(
            () => Task.FromResult(Width >= initialWidth + 40 && Height >= initialHeight + 30),
            TimeSpan.FromSeconds(5),
            cancellationToken);
        return true;
    }

    private bool VerifySmallResizeAccepted()
    {
        Width = 480;
        Height = 300;
        return Width <= 481 && Height <= 301 && MinWidth <= 420 && MinHeight <= 260;
    }

    private async Task<bool> VerifyEditorAutoGrowAsync(PanelSelfTestResult result, CancellationToken cancellationToken)
    {
        SetSizePreset("compact");
        Height = 380;
        await SetEditorTextAsync("left", "Short");
        var compactMetrics = await GetEditorSurfaceMetricsAsync("left");
        result.EditorCompactHeight = compactMetrics.Height;
        result.EditorCompactBottomGap = compactMetrics.BottomGap;
        var multiLineText = string.Join('\n', Enumerable.Range(1, 10).Select(index => $"Line {index} with enough text to make the editor grow."));
        await SetEditorTextAsync("left", multiLineText);

        Height = 640;
        SurfaceMetrics expandedMetrics = new(0, 0);
        await WaitForConditionAsync(
            async () =>
            {
                expandedMetrics = await GetEditorSurfaceMetricsAsync("left");
                return expandedMetrics.Height > compactMetrics.Height + 120;
            },
            TimeSpan.FromSeconds(5),
            cancellationToken);
        result.EditorExpandedHeight = expandedMetrics.Height;
        result.EditorExpandedBottomGap = expandedMetrics.BottomGap;
        return expandedMetrics.Height >= 500 && expandedMetrics.BottomGap <= 26;
    }

    private async Task<SurfaceMetrics> GetEditorSurfaceMetricsAsync(string side)
    {
        var script = $$"""
            (() => {
              const editor = document.querySelector('[data-testid="{{side}}-editor"]');
              const surface = editor?.closest('.editorSurface');
              if (!surface) {
                return { height: 0, bottomGap: 9999 };
              }

              const rect = surface.getBoundingClientRect();
              return {
                height: rect.height,
                bottomGap: Math.max(0, window.innerHeight - rect.bottom)
              };
            })();
            """;
        var response = await Browser.CoreWebView2.ExecuteScriptAsync(script);
        return JsonSerializer.Deserialize<SurfaceMetrics>(response, JsonOptions) ?? new SurfaceMetrics(0, 9999);
    }

    private async Task<bool> VerifyCaretEditingAsync(CancellationToken cancellationToken)
    {
        var original = "第一行文字。\n第二行需要在中间插入。\n第三行文字。";
        await SetEditorTextAsync("left", original);

        var insertionIndex = original.IndexOf("中间", StringComparison.Ordinal);
        if (insertionIndex < 0)
        {
            throw new InvalidOperationException("Caret self-test fixture is invalid.");
        }

        var script = $$"""
            (() => {
              const editor = document.querySelector('[data-testid="left-editor"]');
              if (!editor) {
                return { ok: false, error: 'editor-not-found' };
              }

              editor.focus();
              editor.setSelectionRange({{insertionIndex}}, {{insertionIndex}});
              const inserted = document.execCommand('insertText', false, 'X');
              if (!inserted) {
                const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value').set;
                const nextValue = editor.value.slice(0, editor.selectionStart) + 'X' + editor.value.slice(editor.selectionEnd);
                setter.call(editor, nextValue);
                editor.setSelectionRange({{insertionIndex + 1}}, {{insertionIndex + 1}});
                editor.dispatchEvent(new InputEvent('input', { bubbles: true, inputType: 'insertText', data: 'X' }));
              }

              return {
                ok: true,
                value: editor.value,
                selectionStart: editor.selectionStart
              };
            })();
            """;

        var response = await Browser.CoreWebView2.ExecuteScriptAsync(script);
        var payload = JsonSerializer.Deserialize<CaretScriptResult>(response, JsonOptions);
        if (payload?.Ok != true)
        {
            throw new InvalidOperationException($"Unable to run caret editing self-test: {payload?.Error ?? response}");
        }

        await WaitForConditionAsync(
            async () =>
            {
                var current = await GetEditorTextAsync("left");
                return current == original.Insert(insertionIndex, "X");
            },
            TimeSpan.FromSeconds(5),
            cancellationToken);
        return payload.SelectionStart == insertionIndex + 1;
    }

    private async Task<bool> VerifyLinkedScrollAsync(PanelSelfTestResult result, CancellationToken cancellationToken)
    {
        Height = 380;
        await SetEditorTextAsync("left", "短文本。\n第二行。");

        var longRightText = string.Join(
            '\n',
            Enumerable.Range(1, 18).Select(index => $"Line {index}: this translation side is intentionally longer for linked scrolling."));
        await SetEditorTextAsync("right", longRightText);

        var script = """
            (() => {
              const right = document.querySelector('[data-testid="right-editor"]');
              if (!right) {
                return { ok: false, error: 'right-editor-not-found' };
              }

              right.scrollTop = Math.max(1, (right.scrollHeight - right.clientHeight) * 0.55);
              right.dispatchEvent(new Event('scroll', { bubbles: true }));
              return { ok: true };
            })();
            """;
        var response = await Browser.CoreWebView2.ExecuteScriptAsync(script);
        var payload = JsonSerializer.Deserialize<ScriptResult>(response, JsonOptions);
        if (payload?.Ok != true)
        {
            throw new InvalidOperationException($"Unable to run linked scroll self-test: {payload?.Error ?? response}");
        }

        ScrollMetrics metrics = new(0, 0, 0, 0);
        await WaitForConditionAsync(
            async () =>
            {
                metrics = await GetScrollMetricsAsync();
                return metrics.RightTop > 20 && metrics.LeftTop > 20;
            },
            TimeSpan.FromSeconds(5),
            cancellationToken);

        result.LinkedScrollLeftTop = metrics.LeftTop;
        result.LinkedScrollRightTop = metrics.RightTop;
        return Math.Abs(metrics.LeftRatio - metrics.RightRatio) <= 0.12;
    }

    private async Task<ScrollMetrics> GetScrollMetricsAsync()
    {
        var script = """
            (() => {
              const left = document.querySelector('[data-testid="left-editor"]');
              const right = document.querySelector('[data-testid="right-editor"]');
              const range = (editor) => Math.max(1, editor.scrollHeight - editor.clientHeight);
              return {
                leftTop: left ? left.scrollTop : 0,
                rightTop: right ? right.scrollTop : 0,
                leftRatio: left ? left.scrollTop / range(left) : 0,
                rightRatio: right ? right.scrollTop / range(right) : 0
              };
            })();
            """;
        var response = await Browser.CoreWebView2.ExecuteScriptAsync(script);
        var metrics = JsonSerializer.Deserialize<ScrollMetrics>(response, JsonOptions) ?? new ScrollMetrics(0, 0, 0, 0);
        return metrics;
    }

    private async Task<bool> VerifyNewlineNormalizationAsync(PanelSelfTestResult result, CancellationToken cancellationToken)
    {
        var source = "第一段文字。\n第二段文字。\n第三段文字。";
        await SetEditorTextAsync("right", string.Empty);
        await SetEditorTextAsync("left", source);
        var translated = await WaitForEditorTextAsync(
            "right",
            text => IsMeaningfulTranslation(text, source) && text.Contains('\n', StringComparison.Ordinal),
            TimeSpan.FromSeconds(25),
            cancellationToken);

        result.NewlineNormalizationOutput = translated;
        var normalized = translated.Replace("\r\n", "\n");
        var newlineCount = normalized.Count(character => character == '\n');
        var hasLargeGap = normalized.Contains("\n\n", StringComparison.Ordinal);
        result.NewlineNormalizationNewlineCount = newlineCount;
        return !hasLargeGap;
    }

    private async Task<bool> VerifyProviderMetadataAsync(string side, CancellationToken cancellationToken)
    {
        await WaitForConditionAsync(
            async () =>
            {
                var script = $$"""
                    (() => {
                      const badge = document.querySelector('[data-testid="{{side}}-provider-badge"]');
                      return {
                        provider: badge?.dataset.provider || '',
                        text: badge?.textContent || ''
                      };
                    })();
                    """;
                var response = await Browser.CoreWebView2.ExecuteScriptAsync(script);
                var payload = JsonSerializer.Deserialize<ProviderBadgeScriptResult>(response, JsonOptions);
                return !string.Equals(payload?.Provider, "input", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(payload?.Provider, "pending", StringComparison.OrdinalIgnoreCase) &&
                       !string.IsNullOrWhiteSpace(payload?.Text);
            },
            TimeSpan.FromSeconds(5),
            cancellationToken);
        return true;
    }

    private async Task<bool> TrySetClipboardTextAsync(string text)
    {
        Exception? lastException = null;
        for (var attempt = 0; attempt < 10; attempt += 1)
        {
            try
            {
                System.Windows.Clipboard.SetText(text);
                return true;
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                lastException = ex;
                await Task.Delay(50);
            }
        }

        WritePanelTrace($"clipboard-set-failed:{lastException?.Message}");
        return false;
    }

    private string TryGetClipboardText()
    {
        Exception? lastException = null;
        for (var attempt = 0; attempt < 10; attempt += 1)
        {
            try
            {
                return System.Windows.Clipboard.ContainsText()
                    ? System.Windows.Clipboard.GetText()
                    : string.Empty;
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                lastException = ex;
                Thread.Sleep(50);
            }
        }

        WritePanelTrace($"clipboard-get-failed:{lastException?.Message}");
        return string.Empty;
    }

    private static bool IsMeaningfulTranslation(string translatedText, string sourceText)
    {
        var value = translatedText.Trim();
        return value.Length > 0 && !string.Equals(value, sourceText, StringComparison.Ordinal);
    }

    private static async Task WaitForConditionAsync(
        Func<Task<bool>> predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.Now + timeout;
        Exception? lastException = null;
        while (DateTimeOffset.Now < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await predicate())
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                lastException = ex;
            }

            await Task.Delay(150, cancellationToken);
        }

        throw new TimeoutException(lastException is null
            ? $"Timed out after {timeout.TotalSeconds:N0} seconds."
            : $"Timed out after {timeout.TotalSeconds:N0} seconds. Last error: {lastException.Message}");
    }

    private static async Task WaitForTaskAsync(Task task, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeout, cancellationToken));
        if (completed != task)
        {
            throw new TimeoutException($"Timed out after {timeout.TotalSeconds:N0} seconds.");
        }

        await task;
    }

    private void WriteSelfTestResult(PanelSelfTestResult result)
    {
        try
        {
            Directory.CreateDirectory(_paths.LocalAppDataDirectory);
            File.WriteAllText(
                Path.Combine(_paths.LocalAppDataDirectory, "self-test-result.json"),
                JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        }
        catch
        {
        }
    }

    private async Task CaptureSelfTestPreviewAsync()
    {
        if (Browser.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_paths.LocalAppDataDirectory);
            await using var stream = File.Create(Path.Combine(_paths.LocalAppDataDirectory, "self-test-panel.png"));
            await Browser.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        }
        catch
        {
        }
    }

    private sealed record ScriptResult(bool Ok, string? Error, string? Value);
    private sealed record ProviderBadgeScriptResult(string Provider, string Text);
}

public sealed class PanelSelfTestResult
{
    public bool Succeeded { get; set; }
    public bool UiVisible { get; set; }
    public bool WebViewReady { get; set; }
    public bool DependenciesReady { get; set; }
    public string? DependencyError { get; set; }
    public bool HiddenFromWindowSwitcher { get; set; }
    public bool ExternalCloseHidesPanel { get; set; }
    public string ModelsDirectory { get; set; } = string.Empty;
    public string PanelDistDirectory { get; set; } = string.Empty;
    public string[] InstalledPairs { get; set; } = [];
    public string? LeftToRightOutput { get; set; }
    public string? RightToLeftOutput { get; set; }
    public string? CopyOutput { get; set; }
    public bool HighlightVerified { get; set; }
    public bool ProviderMetadataVerified { get; set; }
    public bool PanelPinnedBeforeToggle { get; set; }
    public bool PanelPinnedAfterPin { get; set; }
    public bool PanelPinnedAfterUnpin { get; set; }
    public string? SizePresetAfterMini { get; set; }
    public double PanelWidthAfterMini { get; set; }
    public double PanelHeightAfterMini { get; set; }
    public string? SizePresetAfterCompact { get; set; }
    public double PanelWidthAfterCompact { get; set; }
    public double PanelHeightAfterCompact { get; set; }
    public bool VisibleAfterExternalClick { get; set; }
    public bool HiddenAfterExternalClickWhenUnpinned { get; set; }
    public bool VisibleAfterExternalClickWhenPinned { get; set; }
    public bool PanelMovedByHostMessage { get; set; }
    public bool PanelResizedByHostMessage { get; set; }
    public bool SmallResizeAccepted { get; set; }
    public bool EditorAutoGrowVerified { get; set; }
    public double EditorCompactHeight { get; set; }
    public double EditorCompactBottomGap { get; set; }
    public double EditorExpandedHeight { get; set; }
    public double EditorExpandedBottomGap { get; set; }
    public bool CaretEditingVerified { get; set; }
    public bool LinkedScrollVerified { get; set; }
    public double LinkedScrollLeftTop { get; set; }
    public double LinkedScrollRightTop { get; set; }
    public bool NewlineNormalizationVerified { get; set; }
    public string? NewlineNormalizationOutput { get; set; }
    public int NewlineNormalizationNewlineCount { get; set; }
    public string? Error { get; set; }
    public List<string> Steps { get; set; } = [];
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
}
