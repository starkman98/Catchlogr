using Android.App;
using Android.Content;
using System.Runtime.Versioning;

namespace Catchlogr.Mobile;

/// <summary>Delivers one private, inexact reminder without opening account storage.</summary>
[BroadcastReceiver(Exported = false)]
[SupportedOSPlatform("android26.0")]
public sealed class TripAlarmReceiver : BroadcastReceiver
{
    private const int AlarmId = 1901;
    private const string Channel = "planned-end";
    private const string Ticket = "trip-alarm-generation";
    private static readonly object Gate = new();

    internal static void Replace(Context context, DateTime? dueUtc)
    {
        lock (Gate)
        {
            // An old broadcast may already be queued when its PendingIntent is cancelled.
            Preferences.Default.Remove(Ticket);
            var alarms = (AlarmManager)context.GetSystemService(Context.AlarmService)!;
            var notifications = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
            notifications.Cancel(AlarmId);
            using var intent = new Intent(context, typeof(TripAlarmReceiver));
            using var previous = PendingIntent.GetBroadcast(context, AlarmId, intent,
                PendingIntentFlags.NoCreate | PendingIntentFlags.Immutable);
            if (previous is not null)
            {
                alarms.Cancel(previous);
                previous.Cancel();
            }
            if (dueUtc is not DateTime due) return;

            var ticket = Guid.NewGuid().ToString("N");
            intent.PutExtra(Ticket, ticket);
            using var next = PendingIntent.GetBroadcast(context, AlarmId, intent, PendingIntentFlags.Immutable);
            Preferences.Default.Set(Ticket, ticket);
            alarms.SetAndAllowWhileIdle(AlarmType.RtcWakeup, new DateTimeOffset(due).ToUnixTimeMilliseconds(), next!);
        }
    }

    /// <inheritdoc/>
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.GetStringExtra(Ticket) is not string ticket) return;
        lock (Gate)
        {
            if (Preferences.Default.Get(Ticket, string.Empty) != ticket) return;
            Preferences.Default.Remove(Ticket);
            try
            {
                Show(context);
            }
            catch (Java.Lang.SecurityException)
            {
                // Permission may have changed since scheduling. Resume checks SQLite independently.
            }
        }
    }

    private static void Show(Context context)
    {
        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        if (!manager.AreNotificationsEnabled()) return;
        using var channel = new NotificationChannel(Channel, "Trip reminders", NotificationImportance.Default);
        manager.CreateNotificationChannel(channel);
        using var launch = new Intent(context, typeof(MainActivity));
        launch.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        using var open = PendingIntent.GetActivity(context, AlarmId, launch, PendingIntentFlags.Immutable);
        using var builder = new Notification.Builder(context, Channel);
        builder.SetSmallIcon(context.ApplicationInfo!.Icon);
        builder.SetContentTitle("Catchlogr");
        builder.SetContentText("Planned end reached. Keep fishing or end your trip.");
        builder.SetContentIntent(open);
        builder.SetAutoCancel(true);
        using var notification = builder.Build();
        manager.Notify(AlarmId, notification);
    }
}
