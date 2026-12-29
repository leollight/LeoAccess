namespace LeoAccess.Controller.Services;

/// <summary>
/// Non-blocking re-entrancy guard for async UI commands. The first caller gets a
/// disposable lease; concurrent callers get null and should return without changing
/// UI state. The lease always releases the guard, including on exceptions.
/// </summary>
public sealed class AsyncOperationGuard
{
    private int _inUse;

    public IDisposable? TryEnter()
    {
        if (Interlocked.CompareExchange(ref _inUse, 1, 0) != 0)
            return null;

        return new Lease(this);
    }

    private sealed class Lease(AsyncOperationGuard owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Volatile.Write(ref owner._inUse, 0);
        }
    }
}
