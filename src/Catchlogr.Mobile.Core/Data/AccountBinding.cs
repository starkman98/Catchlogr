namespace Catchlogr.Mobile.Core.Data;

/// <summary>Bind a transient page to the activation that opened it, including delayed repository calls.</summary>
internal sealed class AccountBinding(AccountSession? session)
{
    internal AccountActivation? Owner { get; } = session?.Active;
    internal bool IsCurrent => session is null || (Owner is not null && session.IsCurrent(Owner));

    internal async Task RunAsync(Func<Task> action)
    {
        if (!IsCurrent) return;
        try
        {
            if (session is not null) session.LocalOwner.Value = Owner;
            await action();
        }
        catch (OperationCanceledException) when (!IsCurrent)
        {
            // The account closed while a local operation was pending.
        }
    }
}
