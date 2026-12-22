using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Entities;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>Keep the same button targets while the counts change under rapid taps.</summary>
public sealed partial class TallyRow : ObservableObject
{
    /// <summary>Available sources, newest first.</summary>
    [ObservableProperty] public partial DetailSource[] Sources { get; internal set; } = [];

    /// <summary>Remaining additions displayed together on closed trips.</summary>
    public string TimingSummary => string.Join(Environment.NewLine, Sources.Select(source => source.Label));

    /// <summary>Explicit timing choice for detailing one fish.</summary>
    [ObservableProperty] public partial DetailSource? Selected { get; set; }

    /// <summary>Group entry stays within this species row.</summary>
    public BatchEditor Editor { get; } = new();

    /// <summary>Catalogue identity when selected.</summary>
    public string? SpeciesId { get; init; }

    /// <summary>Private identity when selected.</summary>
    public Guid? CustomSpeciesId { get; init; }

    /// <summary>Display name including identification context.</summary>
    public required string Label { get; init; }

    /// <summary>All remaining quick fish and matching live details.</summary>
    [ObservableProperty] public partial long Total { get; internal set; }

    /// <summary>Only these fish can be undone.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRemove))]
    [NotifyPropertyChangedFor(nameof(CanUndo))]
    public partial long Quick { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRemove))]
    [NotifyPropertyChangedFor(nameof(CanUndo))]
    internal partial bool AdditionPending { get; set; }

    /// <summary>Details never block membership removal.</summary>
    public bool CanRemove => !AdditionPending && QuickFish.CanRemove(Quick);

    /// <summary>Do not offer minus when only detailed fish remain.</summary>
    public bool CanUndo => Quick > 0 || AdditionPending;

    internal static TallyRow[] Project(List<TallyLocalEntity> rows, List<CustomSpeciesDto> choices,
        List<CatchLocalEntity> catches)
    {
        var counts = catches.Where(c => !c.IsDeleted).CountBy(c => (c.SpeciesId, c.CustomSpeciesId)).ToDictionary();
        var names = choices.ToDictionary(c => c.Id, c => new PrivateChoice(c).Description);
        return rows.Select(row =>
        {
            var live = QuickFish.Remaining(QuickTap.Read(row.TapHistory));
            var quick = QuickFish.Count(live);
            return new TallyRow
            {
                Sources = live.Select((tap, i) => DetailSource.For(row.ClientCreateId!.Value, tap, i)).ToArray(),
                SpeciesId = row.SpeciesId,
                CustomSpeciesId = row.CustomSpeciesId,
                Label = row.CustomSpeciesId is Guid custom ? names[custom] : FishCatalogue.Find(row.SpeciesId!)?.Description ?? row.SpeciesId!,
                Quick = quick,
                Total = quick + counts.GetValueOrDefault((row.SpeciesId, row.CustomSpeciesId))
            };
        }).ToArray();
    }
}
