namespace Catchlogr.Mobile.Core.Data;

/// <summary>Coordinates authentication and synchronization for one configured backend.</summary>
public sealed class AccountSession
{
    private readonly AsyncLocal<AccountActivation?> _owner = new();
    private volatile AccountActivation? _active;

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
        set => _active = value;
    }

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
