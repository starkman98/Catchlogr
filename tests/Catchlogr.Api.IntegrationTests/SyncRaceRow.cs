using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Abstractions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Catchlogr.Api.IntegrationTests;

/// <summary>Drives the same user operations against either side of the trip and catch relationship.</summary>
internal sealed class SyncRaceRow(IServiceProvider services, bool trip, CancellationToken ct)
{
    private readonly IFishingTripLocalRepository _trips = services.GetRequiredService<IFishingTripLocalRepository>();
    private readonly ICatchLocalRepository _catches = services.GetRequiredService<ICatchLocalRepository>();
    private readonly ILocalDatabase _database = services.GetRequiredService<ILocalDatabase>();
    private readonly DateTime _start = new(2025, 6, 1, 10, 0, 0, DateTimeKind.Utc);
    private int _id;

    internal async Task AddAsync()
    {
        var parent = await _trips.AddAsync(new() { Name = "Lake", StartTime = _start }, ct);
        _id = trip ? parent : await _catches.AddAsync(new()
        {
            FishingTripLocalId = parent, Species = "Pike", CaughtAt = _start.AddHours(1)
        }, ct);
    }

    internal async Task EditAsync(string note)
    {
        if (trip)
        {
            var item = await _trips.GetByIdAsync(_id, ct);
            item!.Note = note;
            await _trips.UpdateAsync(item, ct);
        }
        else
        {
            var fish = await _catches.GetByIdAsync(_id, ct);
            fish!.Note = note;
            await _catches.UpdateAsync(fish, ct);
        }
    }

    internal async Task ChangeAsync(bool delete)
    {
        if (delete) await (trip ? _trips.DeleteAsync(_id, ct) : _catches.DeleteAsync(_id, ct));
        else await EditAsync("Latest");
        // Simulate a device clock behind the server.
        var table = trip ? "FishingTripLocalEntity" : "CatchLocalEntity";
        await _database.Connection.ExecuteAsync($"UPDATE {table} SET LastModifiedUtc = ? WHERE Id = ?", _start, _id);
    }

    internal async Task<string> TargetAsync(string method)
    {
        var path = trip ? "fishing-trips" : "catches";
        var serverId = trip ? (await _trips.GetByIdAsync(_id, ct))!.ServerId : (await _catches.GetByIdAsync(_id, ct))!.ServerId;
        return method switch
        {
            "POST" => $"/{path}",
            "PUT" => $"PUT /api/{path}/{serverId}",
            _ => $"GET /api/{path}"
        };
    }

    internal async Task AssertPendingAsync(bool delete)
    {
        string? note;
        if (trip)
        {
            var pending = (await _trips.GetDirtyAsync(ct)).Should().ContainSingle().Subject;
            pending.ServerId.Should().NotBeNull();
            pending.IsDeleted.Should().Be(delete);
            note = pending.Note;
        }
        else
        {
            var pending = (await _catches.GetDirtyAsync(ct)).Should().ContainSingle().Subject;
            pending.ServerId.Should().NotBeNull();
            pending.IsDeleted.Should().Be(delete);
            note = pending.Note;
        }
        if (!delete) note.Should().Be("Latest");
    }

    internal async Task AssertReconciledAsync(bool delete)
    {
        var notes = trip
            ? (await services.GetRequiredService<IFishingTripApiClient>().GetAllAsync(ct)).Select(t => t.Note)
            : (await services.GetRequiredService<ICatchApiClient>().GetAllAsync(ct)).Select(c => c.Note);
        var local = trip ? (await _trips.GetAllAsync(ct)).Select(t => t.Note) : (await _catches.GetAllAsync(ct)).Select(c => c.Note);
        if (delete) notes.Should().BeEmpty();
        else notes.Should().ContainSingle().Which.Should().Be("Latest");
        local.Should().Equal(notes);
        (await _trips.GetDirtyAsync(ct)).Should().BeEmpty();
        (await _catches.GetDirtyAsync(ct)).Should().BeEmpty();
    }
}
