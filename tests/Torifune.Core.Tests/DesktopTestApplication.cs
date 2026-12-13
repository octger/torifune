using Avalonia;
using Avalonia.Threading;
using Torifune.Desktop;

namespace Torifune.Core.Tests;

[CollectionDefinition("Torifune desktop")]
public sealed class DesktopTestCollection : ICollectionFixture<DesktopTestApplication>;

public sealed class DesktopTestApplication : IAsyncLifetime
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _thread;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task RunAsync(Func<Task> test)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException();
        }
        if (_thread is null)
        {
            _thread = new Thread(() =>
            {
                try
                {
                    AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().SetupWithoutStarting();
                    _ready.SetResult();
                    Dispatcher.UIThread.MainLoop(_shutdown.Token);
                }
                catch (Exception ex)
                {
                    _ready.TrySetException(ex);
                }
            });
            _thread.IsBackground = true;
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }
        await _ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Dispatcher.UIThread.InvokeAsync(test).WaitAsync(TimeSpan.FromSeconds(30));
    }

    public async Task DisposeAsync()
    {
        if (_ready.Task.IsCompletedSuccessfully)
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (Application.Current is App { Services: IAsyncDisposable disposable })
                {
                    await disposable.DisposeAsync();
                }
            });
        }
        _shutdown.Cancel();
        if (_thread is not null)
        {
            Assert.True(_thread.Join(TimeSpan.FromSeconds(5)));
        }
        _shutdown.Dispose();
    }
}
