using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Mobile.Core.ViewModels;

/// <summary>A private result with a stable reference to distinguish repeated names.</summary>
public sealed record PrivateChoice(CustomSpeciesDto Entry)
{
    /// <summary>Show the same reference on selection and after restart.</summary>
    public string Description => $"{Entry.Name} · Private {Entry.Id:N}";
}
