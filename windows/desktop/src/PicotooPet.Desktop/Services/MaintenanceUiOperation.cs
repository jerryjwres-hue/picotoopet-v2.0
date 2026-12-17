namespace PicotooPet.Desktop.Services;

// Includes async event operations after their initiating page has been detached.
internal sealed class MaintenanceUiOperation : IDisposable
{
    private static int _count;
    private bool _disposed;
    private MaintenanceUiOperation() => Interlocked.Increment(ref _count);
    internal static bool InProgress => Volatile.Read(ref _count) != 0;
    internal static MaintenanceUiOperation Begin() => new();
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Decrement(ref _count);
    }
}
