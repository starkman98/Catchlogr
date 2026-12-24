using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Api.Endpoints;

/// <summary>Authenticated membership snapshots and idempotent writes.</summary>
public static class TallyEndpoints
{
    /// <summary>Map the tally routes.</summary>
    public static void MapTallyEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/tallies").RequireAuthorization();
        group.MapGet("", (TallyService service, CancellationToken ct) => service.ListAsync(ct));
        group.MapPut("/{id:guid}", async (Guid id, TallyDto request, TallyService service, CancellationToken ct) =>
        {
            var (tally, created) = await service.SaveAsync(id, request, ct);
            return created ? Results.Created($"/api/tallies/{id}", tally) : Results.Ok(tally);
        });
    }
}
