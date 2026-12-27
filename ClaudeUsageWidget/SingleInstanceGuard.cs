namespace ClaudeUsageWidgetProvider;

internal sealed class SingleInstanceGuard : IDisposable
{
    private Mutex? _mutex;
    private readonly EventWaitHandle? _activateEvent;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Thread? _listenerThread;

    private SingleInstanceGuard(Mutex mutex, EventWaitHandle activateEvent, Action? onActivated)
    {
        _mutex = mutex;
        _activateEvent = activateEvent;
        if (onActivated != null)
        {
            _listenerThread = new Thread(() => ListenLoop(onActivated))
            {
                IsBackground = true,
                Name = "InstanceActivationListener"
            };
            _listenerThread.Start();
        }
    }

    private void ListenLoop(Action onActivated)
    {
        try
        {
            var handles = new WaitHandle[] { _activateEvent!, _disposeCts.Token.WaitHandle };
            while (!_disposeCts.IsCancellationRequested && WaitHandle.WaitAny(handles) == 0)
            {
                try
                {
                    onActivated();
                }
                catch
                {
                    // Aktivace nesmí shodit listener.
                }
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal static SingleInstanceGuard? TryAcquire(string name, Action? onActivated = null)
    {
        var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Activate");
        var mutex = new Mutex(initiallyOwned: true, name, out var createdNew);
        if (createdNew)
            return new SingleInstanceGuard(mutex, activateEvent, onActivated);

        // Druhá instance: probudit první, aby si znovu ukázala/umístila okno.
        activateEvent.Set();
        activateEvent.Dispose();
        mutex.Dispose();
        return null;
    }

    public void Dispose()
    {
        _disposeCts.Cancel();
        var mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex == null)
            return;

        mutex.ReleaseMutex();
        mutex.Dispose();
        _activateEvent?.Dispose();
        _disposeCts.Dispose();
    }
}
