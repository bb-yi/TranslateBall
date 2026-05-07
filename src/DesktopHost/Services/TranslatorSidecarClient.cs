using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using DesktopHost.Models;

namespace DesktopHost.Services;

public sealed class TranslatorSidecarClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<SidecarResponseEnvelope>> _pendingRequests = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly AppPaths _paths = AppPaths.Detect();
    private Process? _process;
    private StreamWriter? _writer;
    private Task? _stdoutTask;
    private Task? _stderrTask;
    private bool _started;

    public event EventHandler<SidecarNotification>? SidecarEventReceived;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_started)
        {
            return;
        }

        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (_started)
            {
                return;
            }

        var usingBundledPython = File.Exists(_paths.BundledPythonPath);
        var pythonPath = usingBundledPython
            ? _paths.BundledPythonPath
            : File.Exists(_paths.DevelopmentPythonPath)
                ? _paths.DevelopmentPythonPath
                : "python";

        var startInfo = new ProcessStartInfo
        {
            FileName = pythonPath,
            Arguments = $"\"{_paths.TranslatorScriptPath}\"",
            WorkingDirectory = _paths.TranslatorSidecarDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["TRANSLATEBALL_APPDATA_ROOT"] = _paths.LocalAppDataDirectory;
        startInfo.Environment["TRANSLATEBALL_MODELS_DIR"] = _paths.ModelsDirectory;
        startInfo.Environment["TRANSLATEBALL_USING_BUNDLED_PYTHON"] = usingBundledPython ? "1" : "0";

        Directory.CreateDirectory(_paths.LocalAppDataDirectory);
        Directory.CreateDirectory(_paths.ModelsDirectory);
        File.WriteAllText(
            Path.Combine(_paths.LocalAppDataDirectory, "sidecar-launch.json"),
            JsonSerializer.Serialize(
                new
                {
                    pythonPath,
                    _paths.TranslatorSidecarDirectory,
                    _paths.TranslatorScriptPath,
                    _paths.ModelsDirectory,
                    usingBundledPython
                },
                new JsonSerializerOptions { WriteIndented = true }));

        _process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };
        _process.Exited += (_, _) => FailPendingRequests("The translation sidecar exited unexpectedly.");
        _process.Start();

        _writer = _process.StandardInput;
        _stdoutTask = Task.Run(ReadStdoutLoopAsync, cancellationToken);
        _stderrTask = Task.Run(ReadStderrLoopAsync, cancellationToken);
        _started = true;

        await Task.CompletedTask;
        }
        finally
        {
            _startLock.Release();
        }
    }

    public Task<LanguageState> ListLanguagesAsync(CancellationToken cancellationToken = default)
    {
        return SendRequestAsync<LanguageState>("listLanguages", payload: null, cancellationToken);
    }

    public Task<TranslationResponse> TranslateSegmentsAsync(
        string sourceLang,
        string targetLang,
        IReadOnlyList<SegmentDto> segments,
        string translationMode,
        string onlineProvider,
        object providerConfigs,
        CancellationToken cancellationToken = default)
    {
        return SendRequestAsync<TranslationResponse>(
            "translateSegments",
            new { sourceLang, targetLang, segments, translationMode, onlineProvider, providerConfigs },
            cancellationToken);
    }

    public Task<InstallModelsResult> InstallModelsAsync(
        IReadOnlyList<LanguagePair> pairs,
        CancellationToken cancellationToken = default)
    {
        return SendRequestAsync<InstallModelsResult>("installModels", new { pairs }, cancellationToken);
    }

    public Task<ProviderTestResult> TestProviderAsync(
        string onlineProvider,
        object providerConfigs,
        CancellationToken cancellationToken = default)
    {
        return SendRequestAsync<ProviderTestResult>(
            "testProvider",
            new { onlineProvider, providerConfigs },
            cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_started)
        {
            return;
        }

        try
        {
            await SendRequestAsync<object>("shutdown", payload: null);
        }
        catch
        {
        }

        if (_process is { HasExited: false })
        {
            _process.Kill(true);
        }

        _process?.Dispose();
        _writeLock.Dispose();
        _startLock.Dispose();
    }

    private async Task<T> SendRequestAsync<T>(string command, object? payload, CancellationToken cancellationToken = default)
    {
        await StartAsync(cancellationToken);

        if (_writer is null)
        {
            throw new InvalidOperationException("The translation sidecar input stream is not available.");
        }

        var id = Guid.NewGuid().ToString("N");
        var requestJson = JsonSerializer.Serialize(new { type = "request", id, command, payload }, JsonOptions);
        var completionSource = new TaskCompletionSource<SidecarResponseEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[id] = completionSource;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await _writer.WriteLineAsync(requestJson);
            await _writer.FlushAsync();
        }
        finally
        {
            _writeLock.Release();
        }

        using var registration = cancellationToken.Register(() => completionSource.TrySetCanceled(cancellationToken));
        var envelope = await completionSource.Task;

        if (!envelope.Success)
        {
            throw new SidecarRequestException(envelope.Error ?? new SidecarError("unknown_error", "Unknown sidecar error.", true));
        }

        if (typeof(T) == typeof(object) || envelope.Payload is null)
        {
            return default!;
        }

        return envelope.Payload.Value.Deserialize<T>(JsonOptions)
               ?? throw new InvalidOperationException($"Unable to deserialize {command} response.");
    }

    private async Task ReadStdoutLoopAsync()
    {
        if (_process is null)
        {
            return;
        }

        while (await _process.StandardOutput.ReadLineAsync() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var messageType = root.GetProperty("type").GetString();
            switch (messageType)
            {
                case "response":
                {
                    var id = root.GetProperty("id").GetString();
                    if (id is null || !_pendingRequests.TryRemove(id, out var completion))
                    {
                        break;
                    }

                    SidecarError? error = null;
                    if (root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind != JsonValueKind.Null)
                    {
                        error = errorElement.Deserialize<SidecarError>(JsonOptions);
                    }

                    JsonElement? payload = null;
                    if (root.TryGetProperty("payload", out var payloadElement) && payloadElement.ValueKind != JsonValueKind.Null)
                    {
                        payload = payloadElement.Clone();
                    }

                    completion.TrySetResult(new SidecarResponseEnvelope(root.GetProperty("success").GetBoolean(), payload, error));
                    break;
                }
                case "event":
                {
                    var eventName = root.GetProperty("event").GetString();
                    if (eventName is null)
                    {
                        break;
                    }

                    object payload = root.TryGetProperty("payload", out var payloadElement)
                        ? payloadElement.Clone()
                        : new object();
                    SidecarEventReceived?.Invoke(this, new SidecarNotification(eventName, payload));
                    break;
                }
            }
        }
    }

    private async Task ReadStderrLoopAsync()
    {
        if (_process is null)
        {
            return;
        }

        while (await _process.StandardError.ReadLineAsync() is not null)
        {
        }
    }

    private void FailPendingRequests(string message)
    {
        foreach (var (id, completion) in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(id, out _))
            {
                completion.TrySetException(new InvalidOperationException(message));
            }
        }
    }

    private sealed record SidecarResponseEnvelope(bool Success, JsonElement? Payload, SidecarError? Error);
}

public sealed class SidecarRequestException : Exception
{
    public SidecarRequestException(SidecarError error)
        : base(error.Message)
    {
        Error = error;
    }

    public SidecarError Error { get; }
}
