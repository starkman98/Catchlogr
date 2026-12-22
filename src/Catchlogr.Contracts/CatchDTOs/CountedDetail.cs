namespace Catchlogr.Contracts.CatchDTOs;

/// <summary>A pending conversion. A subsequent offline deletion cancels its insert but keeps the consumption.</summary>
public sealed record CountedDetail(CreateCatchRequest Fish, bool Deleted = false);
