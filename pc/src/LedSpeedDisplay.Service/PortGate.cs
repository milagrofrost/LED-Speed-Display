namespace LedSpeedDisplay.Service;

/// <summary>
/// Only one thing at a time opens serial ports it doesn't already own: the display search,
/// a Display setup scan, or a flash. This keeps them from grabbing the same port at once.
/// </summary>
internal sealed class PortGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        return new Releaser(_gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release(); }
    }
}
