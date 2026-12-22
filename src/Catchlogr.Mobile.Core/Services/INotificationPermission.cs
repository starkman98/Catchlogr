namespace Catchlogr.Mobile.Core.Services;

/// <summary>Exposes the device's optional notification permission prompt.</summary>
public interface INotificationPermission
{
    /// <summary>Returns whether the editor should offer permission after a check or explicit request.</summary>
    Task<bool> CanRequestAsync(bool request);
}
