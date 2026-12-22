using System.Net;

namespace Catchlogr.Sync.Services;

internal static class UploadFailure
{
    // Do not issue further requests after an account switch or authentication failure.
    internal static bool CanContinue(Exception error, CancellationToken ct)
        => !ct.IsCancellationRequested &&
           error is not HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } &&
           error is not (OperationCanceledException and not TaskCanceledException);
}
