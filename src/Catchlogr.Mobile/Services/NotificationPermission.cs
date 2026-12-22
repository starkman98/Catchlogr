using Catchlogr.Mobile.Core.Services;

namespace Catchlogr.Mobile.Services;

/// <summary>Requests Android notification permission only on explicit user action.</summary>
public sealed class NotificationPermission : INotificationPermission
{
    /// <inheritdoc/>
    public async Task<bool> CanRequestAsync(bool request)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return false;
        var status = request
            ? await Permissions.RequestAsync<Permissions.PostNotifications>()
            : await Permissions.CheckStatusAsync<Permissions.PostNotifications>();
        return status != PermissionStatus.Granted;
    }
}
