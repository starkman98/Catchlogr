namespace Catchlogr.Mobile.Core.Services;

/// <summary>One best-effort device alarm for the signed-in account.</summary>
public interface ITripAlarm
{
    /// <summary>Withdraw any pending or displayed reminder and optionally arm its replacement.</summary>
    void Replace(DateTime? dueUtc);
}
