using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Entities;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>A prepared membership counts only live details with the exact selected identity.</summary>
public sealed record TallyRow(string? SpeciesId, Guid? CustomSpeciesId, string Label, int Total)
{
    internal static TallyRow[] Project(List<TallyLocalEntity> rows, List<CustomSpeciesDto> choices,
        List<CatchLocalEntity> catches)
    {
        var counts = catches.Where(c => !c.IsDeleted).CountBy(c => (c.SpeciesId, c.CustomSpeciesId)).ToDictionary();
        var names = choices.ToDictionary(c => c.Id, c => new PrivateChoice(c).Description);
        return rows.Select(row => new TallyRow(row.SpeciesId, row.CustomSpeciesId,
            row.CustomSpeciesId is Guid custom ? names[custom] : FishCatalogue.Find(row.SpeciesId!)?.Description ?? row.SpeciesId!,
            counts.GetValueOrDefault((row.SpeciesId, row.CustomSpeciesId)))).ToArray();
    }
}
