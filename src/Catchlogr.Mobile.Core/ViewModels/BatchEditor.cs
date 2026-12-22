using System.Globalization;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Entities;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Inline local-time input for one species. Only submitted additions enter the queue.</summary>
public sealed partial class BatchEditor : ObservableObject
{
    private PendingTap _submission;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand))]
    private partial bool CanOpen { get; set; } = true;

    /// <summary>Whether this row is accepting a group.</summary>
    [ObservableProperty] public partial bool IsOpen { get; private set; }

    /// <summary>Unparsed input so invalid or fractional quantities cannot become rounded counts.</summary>
    [ObservableProperty] public partial string Quantity { get; set; } = "";

    /// <summary>Picker label for a group with two reported bounds.</summary>
    public const string Interval = "Approximate interval";

    /// <summary>Available timing choices, independent of picker position.</summary>
    public string[] TimingChoices { get; } = [QuickBatch.Unknown, Interval];

    /// <summary>The selected timing label.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Approximate))]
    public partial string? Timing { get; set; } = QuickBatch.Unknown;

    /// <summary>Show bounds only for an approximate interval.</summary>
    public bool Approximate => Timing == Interval;

    /// <summary>First local day.</summary>
    [ObservableProperty] public partial DateTime FromDate { get; set; } = DateTime.Today;

    /// <summary>Last local day.</summary>
    [ObservableProperty] public partial DateTime ToDate { get; set; } = DateTime.Today;

    /// <summary>Start in local 24-hour time.</summary>
    [ObservableProperty] public partial string FromTime { get; set; } = "";

    /// <summary>End in local 24-hour time.</summary>
    [ObservableProperty] public partial string ToTime { get; set; } = "";

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private void Open()
    {
        if (!CanOpen || IsOpen) return;
        _submission = default;
        Quantity = FromTime = ToTime = "";
        FromDate = ToDate = DateTime.Today;
        Timing = QuickBatch.Unknown;
        IsOpen = true;
    }

    [RelayCommand]
    internal void Cancel() => IsOpen = false;

    internal PendingTap Submit()
    {
        var batch = Read();
        if (_submission.Batch != batch) _submission = new(Guid.NewGuid(), null, batch);
        CanOpen = false;
        IsOpen = false;
        return _submission;
    }

    internal void Complete(PendingTap operation, bool saved)
    {
        if (_submission != operation) return;
        IsOpen = !saved;
        CanOpen = true;
    }

    internal QuickBatch Read()
    {
        if (!int.TryParse(Quantity, NumberStyles.None, CultureInfo.InvariantCulture, out var quantity) || quantity <= 0)
            throw new TripValidationException("Enter a positive whole number of fish.");
        if (Timing == QuickBatch.Unknown) return new(quantity, QuickBatch.Unknown);
        if (!Approximate) throw new TripValidationException("Choose a timing option.");
        var from = Utc(FromDate, FromTime);
        var to = Utc(ToDate, ToTime);
        if (from >= to) throw new TripValidationException("The interval must end after it starts.");
        return new(quantity, QuickBatch.Approximate, from, to);
    }

    private static DateTime Utc(DateTime day, string text)
    {
        if (!TimeOnly.TryParseExact(text, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            throw new TripValidationException("Enter both local times in 24-hour format (HH:mm).");
        var local = DateOnly.FromDateTime(day).ToDateTime(time);
        if (TimeZoneInfo.Local.IsInvalidTime(local) || TimeZoneInfo.Local.IsAmbiguousTime(local))
            throw new TripValidationException("Choose unambiguous local times outside the clock change.");
        return TimeZoneInfo.ConvertTimeToUtc(local);
    }
}
