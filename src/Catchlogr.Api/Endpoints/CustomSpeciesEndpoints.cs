using Catchlogr.Application.Services;
using Catchlogr.Contracts.CatchDTOs;

namespace Catchlogr.Api.Endpoints;

/// <summary>Authenticated access to reusable private choices.</summary>
public static class CustomSpeciesEndpoints
{
    /// <summary>Map immutable creation and account-scoped reads.</summary>
    public static void MapCustomSpeciesEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/custom-species").RequireAuthorization();
        group.MapGet("", (CustomSpeciesService service, CancellationToken ct) => service.ListAsync(ct));
        group.MapGet("/{id:guid}", (Guid id, CustomSpeciesService service, CancellationToken ct) => service.GetAsync(id, ct));
        group.MapPost("", async (CustomSpeciesDto request, CustomSpeciesService service, CancellationToken ct) =>
        {
            var saved = await service.CreateAsync(request, ct);
            return Results.Created($"/api/custom-species/{saved.Id}", saved);
        });
    }
}
