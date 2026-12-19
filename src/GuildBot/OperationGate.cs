namespace GuildBot;

public sealed class OperationGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public async Task RunAsync(Func<Task> action, CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try { await action(); }
        finally { _semaphore.Release(); }
    }
}
