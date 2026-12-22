using Microsoft.Extensions.Logging;

namespace Catchlogr.Mobile.Core.Services;

/// <summary>Protects trip editing from unavailable device notification services.</summary>
public sealed class TripAlertPermission(INotificationPermission device, ILogger<TripAlertPermission> logger)
{
    /// <summary>Hide the optional button if the platform cannot check or request permission.</summary>
    public async Task<bool> CanRequestAsync(bool request)
    {
        try
        {
            return await device.CanRequestAsync(request);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Notification permission unavailable ({ErrorType}).", ex.GetType().Name);
            return false;
        }
    }
}
