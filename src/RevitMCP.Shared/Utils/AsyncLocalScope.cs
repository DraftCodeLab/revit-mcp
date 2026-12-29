using System;
using System.Threading;

namespace RevitMCP.Shared.Utils
{
    public sealed class AsyncLocalScope<T> : IDisposable
    {
        private readonly AsyncLocal<T> _slot;
        private readonly T _previous;
        private bool _disposed;

        public AsyncLocalScope(AsyncLocal<T> slot, T value)
        {
            _slot = slot ?? throw new ArgumentNullException(nameof(slot));
            _previous = slot.Value;
            slot.Value = value;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _slot.Value = _previous;
        }
    }
}
