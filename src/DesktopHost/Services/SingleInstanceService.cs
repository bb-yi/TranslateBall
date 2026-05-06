using System.IO;
using System.IO.Pipes;
using System.Text;

namespace DesktopHost.Services;

public sealed class SingleInstanceService : IAsyncDisposable
{
    private const string MutexName = @"Local\TranslateBall.DesktopHost.SingleInstance";
    private const string PipeName = "TranslateBall.DesktopHost.SingleInstance";
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _listenCancellation = new();
    private Task? _listenTask;
    private bool _ownsMutex;

    public SingleInstanceService()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out _ownsMutex);
    }

    public event EventHandler? ActivationRequested;

    public bool IsPrimary => _ownsMutex;

    public void StartListening()
    {
        if (!_ownsMutex)
        {
            return;
        }

        _listenTask = Task.Run(ListenLoopAsync);
    }

    public async Task NotifyExistingInstanceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(800, cancellationToken);
            var bytes = Encoding.UTF8.GetBytes("activate");
            await pipe.WriteAsync(bytes, cancellationToken);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _listenCancellation.Cancel();

        if (_listenTask is not null)
        {
            try
            {
                await _listenTask;
            }
            catch
            {
            }
        }

        if (_ownsMutex)
        {
            _mutex.ReleaseMutex();
            _ownsMutex = false;
        }

        _mutex.Dispose();
        _listenCancellation.Dispose();
    }

    private async Task ListenLoopAsync()
    {
        while (!_listenCancellation.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(_listenCancellation.Token);
                using var reader = new StreamReader(server, Encoding.UTF8);
                var message = await reader.ReadToEndAsync(_listenCancellation.Token);
                if (string.Equals(message, "activate", StringComparison.OrdinalIgnoreCase))
                {
                    ActivationRequested?.Invoke(this, EventArgs.Empty);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(250, _listenCancellation.Token).ContinueWith(_ => { });
            }
        }
    }
}
