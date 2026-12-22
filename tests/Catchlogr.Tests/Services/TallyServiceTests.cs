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

    /// <summary>A legacy tap stays exact while corrections consume newer groups one unit at a time.</summary>
    [Fact]
    public void MixedHistoryPreservesTapAndCountsRemainingUnits()
    {
        const string legacy = """[{"Id":"00000000-0000-0000-0000-000000000001","CaughtAt":"2026-07-14T14:00:00.1234567Z","UndoOf":null}]""";
        Assert.Equal(legacy, QuickTap.Write(QuickTap.Read(legacy)));
        const string groups = """
            {"Id":"00000000-0000-0000-0000-000000000002","Batch":{"Quantity":3,"Precision":"Approximate","FromUtc":"2026-07-14T10:00:00Z","ToUtc":"2026-07-14T12:00:00Z"}},
            {"Id":"00000000-0000-0000-0000-000000000003","Batch":{"Quantity":2,"Precision":"Unknown"}},
            {"Id":"00000000-0000-0000-0000-000000000004","UndoOf":"00000000-0000-0000-0000-000000000003"}
            """;
        Assert.Equal(5, QuickFish.Count(legacy[..^1] + "," + groups + "]"));
    }

    /// <summary>Malformed batches cannot be persisted, combined with exact times or disguised as undo.</summary>
    [Fact]
    public async Task RejectMalformedGroups()
    {
        var time = DateTime.UtcNow;
        var batch = new QuickBatch(2, QuickBatch.Approximate, time, time.AddHours(1));
        var tap = new QuickTap(Guid.NewGuid(), null) { Batch = batch };
        QuickTap[] invalid = [
            tap with { Batch = batch with { Quantity = 0 } },
            tap with { Batch = batch with { Quantity = -1 } },
            tap with { Batch = batch with { Precision = "Exact" } },
            tap with { Batch = batch with { Precision = QuickBatch.Unknown } },
            tap with { Batch = batch with { FromUtc = null } },
            tap with { Batch = batch with { ToUtc = null } },
            tap with { Batch = batch with { ToUtc = time } },
            tap with { Batch = batch with { ToUtc = time.AddTicks(-1) } },
            tap with { Batch = batch with { FromUtc = time.ToLocalTime() } },
            tap with { CaughtAt = time },
            tap with { UndoOf = Guid.NewGuid() }
        ];
        foreach (var bad in invalid)
        {
            var request = _request with { Removed = false, Taps = [bad] };
            await Assert.ThrowsAsync<BusinessRuleException>(() => _service.SaveAsync(request.Id, request, _ct));
        }
        await _repository.DidNotReceiveWithAnyArgs().SaveAsync(null!, null, _ct);
    }

    /// <summary>Replay keeps the original addition immutable, even for large quantities.</summary>
    [Fact]
    public void PartialUndoPreservesIntervalAndIdentity()
    {
        var time = DateTime.UtcNow;
        var batch = new QuickBatch(int.MaxValue, QuickBatch.Approximate, time.AddMinutes(-20), time);
        var tap = new QuickTap(Guid.NewGuid(), null) { Batch = batch };
        QuickTap[] history = [new(Guid.NewGuid(), time), tap, new(Guid.NewGuid(), null, tap.Id)];
        Assert.Equal(tap with { Batch = batch with { Quantity = int.MaxValue - 1 } }, QuickFish.Remaining(history).Peek());
        Assert.Equal((long)int.MaxValue + 1, QuickFish.Count(QuickTap.Write(history[..2])));
        Assert.Equal(tap, history[1]);
    }

    /// <summary>A selected older unit leaves the newest addition available for minus.</summary>
    [Fact]
    public void DetailConsumesSelectedUnitOnly()
    {
        var group = new QuickTap(Guid.NewGuid(), null) { Batch = new(2, QuickBatch.Unknown) };
        var latest = new QuickTap(Guid.NewGuid(), DateTime.UtcNow);
        QuickTap Detail() => System.Text.Json.JsonSerializer.Deserialize<QuickTap>(
            $$"""{"Id":"{{Guid.NewGuid()}}","DetailOf":"{{group.Id}}"}""");
        QuickTap[] history = [group, latest, Detail(), new(Guid.NewGuid(), null, latest.Id)];
        Assert.Equal(1, Assert.Single(QuickFish.Remaining(history)).Batch!.Quantity);
        Assert.Throws<BusinessRuleException>(() => QuickFish.Remaining([.. history, Detail(), Detail()]));
    }
}
