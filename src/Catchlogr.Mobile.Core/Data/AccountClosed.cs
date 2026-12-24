namespace Catchlogr.Mobile.Core.Data;

/// <summary>Invalidates editors bound to this particular SQLite activation.</summary>
internal sealed record AccountClosed(object Scope);
