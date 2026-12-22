using Catchlogr.Mobile.Core.Data;
using Catchlogr.Sync.Abstractions;
using Catchlogr.Sync.Entities;
using System.Net;

namespace Catchlogr.Mobile.Core.Services;

internal sealed class AccountUploadPolicy(AccountSession session) : IUploadPolicy
{
    /// <inheritdoc/>
    public bool IsRejected(ILocalSyncRow row) => session.Active?.Saves.IsRejected(row) == true;

    /// <inheritdoc/>
    public void RecordFailure(ILocalSyncRow row, Exception error)
    {
        // A trip may be waiting for another closure or for pending child edits to reach the API.
        if (row is FishingTripLocalEntity && error is HttpRequestException { StatusCode: HttpStatusCode.Conflict })
            return;
        if (error is HttpRequestException { StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
            and not HttpStatusCode.RequestTimeout and not HttpStatusCode.TooManyRequests })
            session.Active?.Saves.Reject(row);
    }
}
