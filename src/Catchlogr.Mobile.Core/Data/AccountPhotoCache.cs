namespace Catchlogr.Mobile.Core.Data;

/// <summary>Publishes complete private photos only during the activation that requested them.</summary>
public sealed class AccountPhotoCache
{
    private readonly string _directory;
    private readonly Lock _publication = new();
    private bool _closed;

    internal AccountPhotoCache(string accountDirectory, string databaseFileName)
    {
        _directory = Path.Combine(accountDirectory, "photos", "server", databaseFileName);
    }

    internal void Close()
    {
        lock (_publication)
            _closed = true;
    }

    internal async Task<string> StoreAsync(Guid id, string extension, Stream source, CancellationToken ct)
    {
        var path = Path.Combine(_directory, $"{id:N}{extension}");
        var staging = Path.Combine(_directory, $"{Guid.NewGuid():N}.tmp");
        var destination = CreateStagingFile(staging, ct);
        try
        {
            await using (destination)
                await source.CopyToAsync(destination, ct);
            lock (_publication)
            {
                EnsureActive(ct);
                File.Move(staging, path, overwrite: true);
            }
            return path;
        }
        finally
        {
            File.Delete(staging);
        }
    }

    private FileStream CreateStagingFile(string path, CancellationToken ct)
    {
        lock (_publication)
        {
            EnsureActive(ct);
            Directory.CreateDirectory(_directory);
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        }
    }

    private void EnsureActive(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_closed)
            throw new OperationCanceledException("The photo cache activation ended.");
    }
}
