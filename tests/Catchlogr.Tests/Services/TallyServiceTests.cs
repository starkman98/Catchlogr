using Catchlogr.Application.Exceptions;
using Catchlogr.Application.Interfaces;
using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Domain.Entities;
using Catchlogr.Domain.Interfaces;
using NSubstitute;

namespace Catchlogr.Tests.Services;

/// <summary>Validate explicit identities and revision semantics before writing.</summary>
public sealed class TallyServiceTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly ITallyRepository _repository = Substitute.For<ITallyRepository>();
    private readonly TallyDto _request = new(Guid.NewGuid(), Guid.NewGuid(), "urn:lsid:dyntaxa.se:Taxon:206139", null, 2, true);
    private readonly TallyService _service;

    /// <summary>The trip ended offline after the membership was removed.</summary>
    public TallyServiceTests()
    {
        var user = Substitute.For<ICurrentUserContext>();
        user.UserId.Returns(Guid.NewGuid());
        var trips = Substitute.For<IFishingTripRepository>();
        trips.GetByIdAsync(_request.TripId, user.UserId, _ct).Returns(new FishingTrip { IsActive = false });
        _service = new(_repository, trips, new(Substitute.For<ICustomSpeciesRepository>(), user), user);
    }

    /// <summary>Reject missing, ambiguous or malformed references without changing storage.</summary>
    [Fact]
    public async Task Tally_RequiresOneIdentityAndMatchingKey()
    {
        TallyDto[] invalid = [
            _request with { Id = Guid.NewGuid() },
            _request with { Revision = 0 },
            _request with { SpeciesId = null },
            _request with { CustomSpeciesId = Guid.NewGuid() }
        ];
        foreach (var request in invalid)
            await Assert.ThrowsAsync<BusinessRuleException>(() => _service.SaveAsync(_request.Id, request, _ct));
        await _repository.DidNotReceiveWithAnyArgs().SaveAsync(null!, null, _ct);
    }

    /// <summary>An exact retry succeeds after closure. A conflicting operation at that revision fails.</summary>
    [Fact]
    public async Task Tally_ReplayDoesNotWriteTwice()
    {
        var saved = new SpeciesTally(_request.Id, _request.TripId, _request.SpeciesId, null, 2, true);
        _repository.FindAsync(Arg.Any<Guid>(), saved, _ct).Returns(saved);
        await _service.SaveAsync(_request.Id, _request, _ct);
        _repository.FindAsync(Arg.Any<Guid>(), saved with { Removed = false }, _ct).Returns(saved);
        await Assert.ThrowsAsync<ResourceConflictException>(() =>
            _service.SaveAsync(_request.Id, _request with { Removed = false }, _ct));
        await _repository.DidNotReceiveWithAnyArgs().SaveAsync(null!, null, _ct);
    }
}
