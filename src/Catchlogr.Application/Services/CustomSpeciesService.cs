using Catchlogr.Application.Exceptions;
using Catchlogr.Application.Interfaces;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Domain.Entities;
using Catchlogr.Domain.Interfaces;

namespace Catchlogr.Application.Services;

/// <summary>Resolve private identities only for the authenticated account.</summary>
public sealed class CustomSpeciesService(ICustomSpeciesRepository repository, ICurrentUserContext user)
{
    /// <summary>List this account's private choices.</summary>
    public async Task<IEnumerable<CustomSpeciesDto>> ListAsync(CancellationToken ct) =>
        (await repository.ListAsync(user.UserId, ct)).Select(Map);

    /// <summary>Require an accessible private choice.</summary>
    public async Task<CustomSpeciesDto> GetAsync(Guid id, CancellationToken ct) =>
        Map(await repository.FindAsync(user.UserId, id, ct) ?? throw Missing());

    /// <summary>Replay by immutable GUID, never by name.</summary>
    public async Task<CustomSpeciesDto> CreateAsync(CustomSpeciesDto request, CancellationToken ct)
    {
        if (request.Id == Guid.Empty) throw new BusinessRuleException("A private species ID is required.");
        var name = PrivateSpeciesName.Normalize(request.Name)
            ?? throw new BusinessRuleException("Enter a name with a letter, up to 100 characters.");
        var saved = await repository.AddAsync(new(request.Id, user.UserId, name), ct) ?? throw Missing();
        if (saved.Name != name) throw new ResourceConflictException("This private ID already has a different name.");
        return Map(saved);
    }

    private static NotFoundException Missing() => new("Private species not found.");
    private static CustomSpeciesDto Map(CustomSpecies entry) => new(entry.Id, entry.Name);
}
