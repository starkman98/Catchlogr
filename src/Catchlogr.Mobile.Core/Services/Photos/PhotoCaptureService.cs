using Catchlogr.Mobile.Core.Data;

namespace Catchlogr.Mobile.Core.Services.Photos;

/// <summary>
/// Uses the host camera picker to capture photos into private app storage.
/// </summary>
public sealed class PhotoCaptureService : IPhotoCaptureService
{
    private readonly IPhotoPicker _mediaPicker;
    private readonly IAccountStorageContext _accountStorage;

    /// <summary>Initializes a photo capture service with the platform media picker.</summary>
    public PhotoCaptureService(
        IPhotoPicker mediaPicker,
        IAccountStorageContext accountStorage)
    {
        _mediaPicker = mediaPicker;
        _accountStorage = accountStorage;
    }

    /// <inheritdoc/>
    public async Task<string?> CaptureAsync(CancellationToken ct = default)
    {
        if (!_mediaPicker.IsCaptureSupported)
            throw new NotSupportedException("Photo capture is not supported on this device.");

        var owner = _accountStorage.PhotoCache;
        var photo = await _mediaPicker.CapturePhotoAsync();

        if (photo is null || owner.IsClosed)
            return null;

        ct.ThrowIfCancellationRequested();

        var extension = NormalizeExtension(Path.GetExtension(photo.FileName));
        await using var source = await photo.OpenReadAsync();
        try
        {
            return await owner.CaptureAsync(extension, source, ct);
        }
        catch (OperationCanceledException) when (owner.IsClosed && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public Task DeleteAsync(string? localFilePath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(localFilePath))
            return Task.CompletedTask;

        var photoDirectory = Path.GetFullPath(
            GetPhotoDirectory())
            .TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(localFilePath);
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!fullPath.StartsWith(
                photoDirectory,
                pathComparison))
        {
            throw new InvalidOperationException(
                "The photo does not belong to the active account.");
        }

        if (File.Exists(fullPath))
            File.Delete(fullPath);

        return Task.CompletedTask;
    }

    private string GetPhotoDirectory()
        => Path.Combine(
            _accountStorage.ActiveAccountDirectory,
            "photos");

    private static string NormalizeExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".jpeg" or ".jpg" => ".jpg",
        ".png" => ".png",
        ".heic" => ".heic",
        ".heif" => ".heif",
        _ => ".jpg"
    };
}
