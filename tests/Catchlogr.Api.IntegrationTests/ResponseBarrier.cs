namespace Catchlogr.Api.IntegrationTests;

/// <summary>Pauses one committed response before Mobile sees it.</summary>
internal sealed class ResponseBarrier
{
    private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _target;

    internal void Arm(string target) => _target = target;
    internal Task WaitForPauseAsync(CancellationToken ct) => _paused.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
    internal void Release() => _release.TrySetResult();

    internal async Task PauseAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (_target is null || !$"{request.Method} {request.RequestUri!.AbsolutePath}".EndsWith(_target, StringComparison.Ordinal))
            return;

        _target = null;
        _paused.TrySetResult();
        await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
    }
}
