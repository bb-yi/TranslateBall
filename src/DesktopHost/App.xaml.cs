using System.Windows;
using System.Drawing;
using System.IO;
using System.Text.Json;
using DesktopHost.Services;
using Forms = System.Windows.Forms;

namespace DesktopHost;

public partial class App : System.Windows.Application
{
    private TranslatorSidecarClient? _sidecarClient;
    private AppSettingsService? _settingsService;
    private SingleInstanceService? _singleInstanceService;
    private MainWindow? _ballWindow;
    private PanelWindow? _panelWindow;
    private Forms.NotifyIcon? _trayIcon;
    private bool _isShuttingDown;
    private bool _selfTestMode;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _selfTestMode = e.Args.Contains("--self-test", StringComparer.OrdinalIgnoreCase);

        _singleInstanceService = new SingleInstanceService();
        if (!_selfTestMode && !_singleInstanceService.IsPrimary)
        {
            await _singleInstanceService.NotifyExistingInstanceAsync();
            Shutdown(0);
            return;
        }

        _settingsService = new AppSettingsService(AppPaths.Detect());
        _sidecarClient = new TranslatorSidecarClient();
        await _sidecarClient.StartAsync();

        _panelWindow = new PanelWindow(_sidecarClient, _settingsService);
        _ballWindow = new MainWindow();
        _ballWindow.TogglePanelRequested += (_, _) => TogglePanel();
        _panelWindow.IsVisibleChanged += (_, _) => _ballWindow.SetPanelOpen(_panelWindow.IsVisible);
        _panelWindow.SizePresetChanged += (_, _) => ApplyWindowSettings();
        _singleInstanceService.ActivationRequested += (_, _) => Dispatcher.Invoke(() => TogglePanel(forceVisible: true));
        _singleInstanceService.StartListening();

        if (!_selfTestMode)
        {
            ConfigureTrayIcon();
        }

        MainWindow = _ballWindow;
        ApplyWindowSettings();
        _ballWindow.Show();
        _ballWindow.KeepAboveOtherWindows();

        if (_selfTestMode)
        {
            _ = Dispatcher.BeginInvoke(async () => await RunSelfTestAndShutdownAsync());
        }
        else if (e.Args.Contains("--open-panel", StringComparer.OrdinalIgnoreCase))
        {
            _ = Dispatcher.BeginInvoke(() => TogglePanel(forceVisible: true));
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();

        if (_sidecarClient is not null)
        {
            await _sidecarClient.DisposeAsync();
        }

        if (_singleInstanceService is not null)
        {
            await _singleInstanceService.DisposeAsync();
        }

        base.OnExit(e);
    }

    private void ConfigureTrayIcon()
    {
        var contextMenu = new Forms.ContextMenuStrip();
        contextMenu.Items.Add("Open Translator", null, (_, _) => Dispatcher.Invoke(() => TogglePanel(forceVisible: true)));
        contextMenu.Items.Add("Compact Size", null, (_, _) => Dispatcher.Invoke(() => SetSizePreset("compact")));
        contextMenu.Items.Add("Mini Size", null, (_, _) => Dispatcher.Invoke(() => SetSizePreset("mini")));
        contextMenu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(() => ShutdownApplication()));

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = LoadApplicationIcon(),
            Text = "TranslateBall",
            Visible = true,
            ContextMenuStrip = contextMenu
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() => TogglePanel(forceVisible: true));
    }

    private void TogglePanel(bool forceVisible = false)
    {
        if (_panelWindow is null || _ballWindow is null)
        {
            return;
        }

        if (_panelWindow.IsVisible && !forceVisible)
        {
            _panelWindow.Hide();
            _ballWindow.KeepAboveOtherWindows();
            return;
        }

        _panelWindow.ShowNear(_ballWindow);
        _ballWindow.KeepAboveOtherWindows();
        _ballWindow.SetPanelOpen(true);
    }

    private void SetSizePreset(string preset)
    {
        if (_settingsService is null)
        {
            return;
        }

        _settingsService.SetSizePreset(preset);
        ApplyWindowSettings();
    }

    private void ApplyWindowSettings()
    {
        if (_settingsService is null)
        {
            return;
        }

        var preset = AppSettingsService.GetWindowSizePreset(_settingsService.Current.SizePreset);
        _panelWindow?.ApplySettings();
        _ballWindow?.ApplyBallSize(preset.BallSize);
        _ballWindow?.KeepAboveOtherWindows();
    }

    private static Icon LoadApplicationIcon()
    {
        try
        {
            var resource = GetResourceStream(new Uri("Assets/TranslateBall.ico", UriKind.Relative));
            if (resource is not null)
            {
                using var icon = new Icon(resource.Stream);
                return (Icon)icon.Clone();
            }
        }
        catch
        {
        }

        return SystemIcons.Application;
    }

    private async Task RunSelfTestAndShutdownAsync()
    {
        if (_panelWindow is null || _ballWindow is null)
        {
            Current.Shutdown(2);
            return;
        }

        var exitCode = 1;
        try
        {
            _panelWindow.ShowNear(_ballWindow);
            _ballWindow.SetPanelOpen(true);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var result = await _panelWindow.RunSelfTestAsync(timeout.Token);
            exitCode = result.Succeeded ? 0 : 1;
        }
        catch (Exception ex)
        {
            try
            {
                var paths = AppPaths.Detect();
                Directory.CreateDirectory(paths.LocalAppDataDirectory);
                File.WriteAllText(
                    Path.Combine(paths.LocalAppDataDirectory, "self-test-result.json"),
                    JsonSerializer.Serialize(
                        new
                        {
                            succeeded = false,
                            error = ex.ToString(),
                            finishedAt = DateTimeOffset.Now
                        },
                        new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
            }
            catch
            {
            }
        }
        finally
        {
            ShutdownApplication(exitCode);
        }
    }

    private void ShutdownApplication(int exitCode = 0)
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;
        _trayIcon?.Dispose();
        _panelWindow?.AllowClose();
        _ballWindow?.AllowClose();
        _panelWindow?.Close();
        _ballWindow?.Close();
        Shutdown(exitCode);
    }
}
