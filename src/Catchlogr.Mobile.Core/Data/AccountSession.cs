namespace Catchlogr.Mobile.Core.Data;

/// <summary>Coordinates authentication and synchronization for one configured backend.</summary>
public sealed class AccountSession
{
    private readonly AsyncLocal<AccountActivation?> _owner = new();
    private volatile AccountActivation? _active;

    // A page must not acquire sync ownership or bypass the sync lock.
    internal AsyncLocal<AccountActivation?> LocalOwner { get; } = new();

    internal AccountActivation? LocalAccount
    {
        get
        {
            var active = Active;
            if (LocalOwner.Value is { } owner && owner != active)
                throw new OperationCanceledException("The page account changed.");
            return active;
        }
    }

    internal SemaphoreSlim Credentials { get; } = new(1, 1);

    internal AccountActivation? Active
    {
        get
        {
            var active = _active;
            if (_owner.Value is { } owner && owner != active)
                throw new OperationCanceledException("The sync account changed.");
            return active;
        }
        set
        {
            _active = value;
            ActivationChanged?.Invoke();
        }
    }

    internal event Action? ActivationChanged;
    internal event Action<AccountActivation>? Edited;
    internal event Func<AccountActivation, Task>? TripsCommitted;
    internal event Action<AccountActivation, bool, string>? Checked;

    internal Task NotifyTripsCommittedAsync(AccountActivation owner)
        => TripsCommitted?.Invoke(owner) ?? Task.CompletedTask;

    internal void NotifyEdit(AccountActivation owner) => Edited?.Invoke(owner);

    internal void NotifyChecked(AccountActivation owner, bool retry, string problem)
        => Checked?.Invoke(owner, retry, problem);

    // Dispatchers may carry a prior sync's ExecutionContext. Compare without acquiring its owner.
    internal bool IsCurrent(AccountActivation? owner) => _active == owner;

    internal Guid? SyncUser => _owner.Value is null ? null : Active?.UserId;

    internal async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        var account = Active ?? throw new OperationCanceledException("No sync account is active.");
        // Logout preparation already owns the gate when it requests a full sync.
        if (_owner.Value == account)
            return await action(ct);

        await account.SyncLock.WaitAsync(ct);
        try
        {
            _owner.Value = account;
            _ = Active;
            var result = await action(ct);
            _ = Active;
            return result;
        }
        finally
        {
            _owner.Value = null;
            account.SyncLock.Release();
        }
    }
}
