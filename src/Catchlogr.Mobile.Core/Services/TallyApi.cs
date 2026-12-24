using Catchlogr.Contracts.CatchDTOs;
using Catchlogr.Sync.Abstractions;
using System.Net.Http.Json;

namespace Catchlogr.Mobile.Core.Services;

internal sealed class TallyApi(HttpClient client) : ITallyApi
{
    private const string Path = "api/tallies";

    /// <inheritdoc/>
    public async Task<List<TallyDto>> ListAsync(CancellationToken ct) =>
        await client.GetFromJsonAsync<List<TallyDto>>(Path, ct) ?? throw new InvalidDataException();

    /// <inheritdoc/>
    public async Task<TallyDto> SaveAsync(TallyDto choice, CancellationToken ct)
    {
        using var response = await client.PutAsJsonAsync($"{Path}/{choice.Id}", choice, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TallyDto>(ct) ?? throw new InvalidDataException();
    }
}
