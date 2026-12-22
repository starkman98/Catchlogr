namespace Catchlogr.Mobile.Core.Data;

/// <summary>One UI-thread queue per activation, shared by every page showing its trips.</summary>
internal sealed class TapQueue
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<int, Task> _tails = [];

    private readonly HashSet<int> _stopped = [];

    internal event Action<int>? InputChanged;

    internal bool AcceptsInput(int trip) => !_stopped.Contains(trip);

    // Stop admission before taking the tail snapshot. Already queued writes
    // still run. A committed end remains final for this account activation.
    internal bool TryStopInput(int trip)
    {
        if (!_stopped.Add(trip)) return false;
        InputChanged?.Invoke(trip);
        return true;
    }

    internal void ResumeInput(int trip)
    {
        if (_stopped.Remove(trip)) InputChanged?.Invoke(trip);
    }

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
