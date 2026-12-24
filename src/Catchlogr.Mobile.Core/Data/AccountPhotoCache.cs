namespace Catchlogr.Mobile.Core.Data;

/// <summary>Publishes complete private photos only during the activation that requested them.</summary>
public sealed class AccountPhotoCache
{
    private readonly string _directory;
    private readonly string _captures;
    private readonly Lock _publication = new();
    private volatile bool _closed;

    internal bool IsClosed => _closed;

    internal AccountPhotoCache(string accountDirectory, string databaseFileName)
    {
        _captures = Path.Combine(accountDirectory, "photos");
        _directory = Path.Combine(_captures, "server", databaseFileName);
    }

    internal void Close()
    {
        lock (_publication)
            _closed = true;
    }

    internal Task<string> StoreAsync(Guid id, string extension, Stream source, CancellationToken ct) =>
        PublishAsync(Path.Combine(_directory, $"{id:N}{extension}"), source, true, ct);

    internal Task<string> CaptureAsync(string extension, Stream source, CancellationToken ct) =>
        PublishAsync(Path.Combine(_captures, $"{Guid.NewGuid():N}{extension}"), source, false, ct);

    private async Task<string> PublishAsync(string path, Stream source, bool overwrite, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(path)!;
        var staging = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        var destination = CreateStagingFile(staging, ct);
        try
        {
            await using (destination)
                await source.CopyToAsync(destination, ct);
            lock (_publication)
            {
                EnsureActive(ct);
                File.Move(staging, path, overwrite);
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
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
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
