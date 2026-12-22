using SQLite;

namespace Catchlogr.Mobile.Core.Data;

internal sealed class CustomSpeciesLocalEntity
{
    [PrimaryKey]
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsDirty { get; set; }
}
