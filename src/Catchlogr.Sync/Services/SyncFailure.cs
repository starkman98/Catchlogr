using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using Microsoft.Extensions.Logging;
using System.Net;

namespace Catchlogr.Sync.Services;

internal static class SyncFailure
{
    internal static void RecordUpload(IUploadPolicy? policy, ILogger logger, ILocalSyncRow row, Exception error)
    {
        policy?.RecordFailure(row, error);
        logger.LogWarning("Upload failed for LocalId={Id} ({ErrorType}).", row.Id, error.GetType().Name);
    }

    // Do not issue further requests after an account switch or authentication failure.
    internal static bool CanContinue(Exception error, CancellationToken ct)
        => !ct.IsCancellationRequested &&
           error is not HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } &&
           error is not (OperationCanceledException and not TaskCanceledException);
}
