namespace Catchlogr.Api.IntegrationTests;

/// <summary>Interrupts the connection only after a successful create has committed.</summary>
internal sealed class LostCreateReplyHandler(HttpMessageHandler inner, Func<HttpRequestMessage, bool> interrupt, ResponseBarrier? barrier = null)
    : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await base.SendAsync(request, ct);
        if (barrier is not null) await barrier.PauseAsync(request);
        if (!response.IsSuccessStatusCode || !interrupt(request))
            return response;

        response.Dispose();
        throw new HttpRequestException("Simulated lost reply.");
    }
}
