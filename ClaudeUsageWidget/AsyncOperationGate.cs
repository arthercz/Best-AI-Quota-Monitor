namespace ClaudeUsageWidgetProvider;

internal sealed class AsyncOperationGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public async Task<bool> TryRunAsync(Func<Task> action)
    {
        if (!await _semaphore.WaitAsync(0).ConfigureAwait(false))
            return false;

        try
        {
            await action().ConfigureAwait(false);
            return true;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public async Task RunAsync(Func<Task> action)
    {
        await _semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            _semaphore.Release();
        }
    }
}
