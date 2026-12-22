using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Abstractions;
using System.Net.Http.Json;

namespace Catchlogr.Mobile.Core.Services;

internal sealed class CustomSpeciesApi(HttpClient client) : ICustomSpeciesApi
{
    private const string Path = "api/custom-species";

    /// <inheritdoc/>
    public async Task<List<CustomSpeciesDto>> ListAsync(CancellationToken ct) =>
        await client.GetFromJsonAsync<List<CustomSpeciesDto>>(Path, ct) ?? throw new InvalidDataException();

    /// <inheritdoc/>
    public async Task<CustomSpeciesDto> CreateAsync(CustomSpeciesDto choice, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(Path, choice, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CustomSpeciesDto>(ct) ?? throw new InvalidDataException();
    }
}
