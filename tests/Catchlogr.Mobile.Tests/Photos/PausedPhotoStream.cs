namespace Catchlogr.Mobile.Tests.Photos;

/// <summary>Holds the transfer after writing bytes but before the cache can publish them.</summary>
internal sealed class PausedPhotoStream(Func<CancellationToken, Task> pause) : MemoryStream([1])
{
    public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
    {
        await base.CopyToAsync(destination, bufferSize, cancellationToken);
        await pause(cancellationToken);
    }
}
