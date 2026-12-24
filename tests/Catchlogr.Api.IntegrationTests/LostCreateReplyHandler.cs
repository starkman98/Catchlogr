namespace Catchlogr.Api.IntegrationTests;

/// <summary>Interrupts the connection only after a successful create has committed.</summary>
internal sealed class LostCreateReplyHandler(HttpMessageHandler inner, Func<HttpRequestMessage, bool> interrupt, ResponseBarrier? barrier = null)
    : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await base.SendAsync(request, ct);
        try
        {
            if (barrier is not null)
                await barrier.PauseAsync(request, ct);
            if (response.IsSuccessStatusCode && interrupt(request))
                throw new HttpRequestException("Simulated lost reply.");
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
