namespace ModificationsKnown.App.Services;

/// <summary>One game-facing save path is shared by every installation. Hold this lease across
/// group mutations, instance removal, or from launch preparation through process detection.</summary>
public sealed class SaveOperationGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    public IDisposable? TryEnter() => _semaphore.Wait(0) ? new Lease(_semaphore) : null;

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? _held = semaphore;
        public void Dispose() => Interlocked.Exchange(ref _held, null)?.Release();
    }
}
