using Catchlogr.Mobile.Core.Services;

namespace Catchlogr.Mobile.Services;

/// <summary>Uses the device alarm when available. All hosts retain the foreground prompt.</summary>
public sealed class DeviceTripAlarm : ITripAlarm
{
    /// <inheritdoc/>
    public void Replace(DateTime? dueUtc)
    {
#if ANDROID
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            TripAlarmReceiver.Replace(Android.App.Application.Context, dueUtc);
#endif
    }
}
