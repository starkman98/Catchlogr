namespace Catchlogr.Sync.Services;

/// <summary>Replay the boundary of the API's strict greater-than timestamp filter.</summary>
internal static class DownloadWindow
{
    internal static readonly DateTime Start = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    internal static DateTime Since(DateTime? cursor)
        => cursor > Start
            ? DateTime.SpecifyKind(cursor.Value, DateTimeKind.Utc).AddMicroseconds(-1)
            : Start;
}
