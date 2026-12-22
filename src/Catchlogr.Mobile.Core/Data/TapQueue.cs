namespace Catchlogr.Mobile.Core.Data;

/// <summary>One UI-thread queue per activation, shared by every page showing its trips.</summary>
internal sealed class TapQueue
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<int, Task> _tails = [];

    internal Task Pending(int trip) => _tails.GetValueOrDefault(trip, Task.CompletedTask);

    internal Task All => Task.WhenAll(_tails.Values);

    internal void Close() => _lifetime.Cancel();

    internal async Task WriteAsync(int trip, Func<CancellationToken, Task> write)
    {
        var previous = Pending(trip);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tails[trip] = done.Task;
        try
        {
            await previous;
            if (!_lifetime.IsCancellationRequested) await write(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        finally
        {
            if (Pending(trip) == done.Task) _tails.Remove(trip);
            done.SetResult();
        }
    }
}
