using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

namespace RevitMCP.Shared.Diagnostics
{
    /// <summary>
    /// Immutable snapshot of a caught non-fatal exception recorded by <see cref="ExceptionTrace"/>.
    /// </summary>
    public sealed class ExceptionTraceEntry
    {
        public ExceptionTraceEntry(DateTime timestampUtc, string context, string exceptionType, string message)
        {
            TimestampUtc = timestampUtc;
            Context = context ?? string.Empty;
            ExceptionType = exceptionType ?? string.Empty;
            Message = message ?? string.Empty;
        }

        public DateTime TimestampUtc { get; }
        public string Context { get; }
        public string ExceptionType { get; }
        public string Message { get; }

        public override string ToString()
        {
            return $"[{TimestampUtc.ToString("O", CultureInfo.InvariantCulture)}] [{Context}] {ExceptionType}: {Message}";
        }
    }

    /// <summary>
    /// Centralized, thread-safe diagnostic service for caught non-fatal exceptions.
    /// Stores the most recent entries in an in-memory ring buffer, writes to <see cref="Trace"/>
    /// listeners (active in both Debug and Release builds when TRACE is defined), and forwards
    /// entries to an optional <see cref="Sink"/>.
    /// </summary>
    public static class ExceptionTrace
    {
        public const int DefaultCapacity = 200;

        private static readonly object BufferLock = new object();
        private static readonly ExceptionTraceEntry[] Buffer = new ExceptionTraceEntry[DefaultCapacity];
        private static int _writeIndex;
        private static int _count;
        private static long _totalCount;
        private static Action<ExceptionTraceEntry>? _sink;

        public static long TotalCount => Interlocked.Read(ref _totalCount);

        /// <summary>
        /// Optional external callback invoked for each recorded exception.
        /// Exceptions thrown by the sink are caught so diagnostics never disrupt callers.
        /// </summary>
        public static Action<ExceptionTraceEntry>? Sink
        {
            get => Volatile.Read(ref _sink);
            set => Volatile.Write(ref _sink, value);
        }

        public static void Log(string context, Exception? ex)
        {
            if (ex == null) return;

            string normalizedContext = string.IsNullOrEmpty(context) ? "General" : context;
            var entry = new ExceptionTraceEntry(
                DateTime.UtcNow,
                normalizedContext,
                ex.GetType().Name,
                ex.Message ?? string.Empty);

            lock (BufferLock)
            {
                Buffer[_writeIndex] = entry;
                _writeIndex = (_writeIndex + 1) % Buffer.Length;
                if (_count < Buffer.Length)
                {
                    _count++;
                }
            }

            Interlocked.Increment(ref _totalCount);

            Trace.WriteLine($"[{entry.Context}] {entry.ExceptionType}: {entry.Message}");

            Action<ExceptionTraceEntry>? sink = Volatile.Read(ref _sink);
            if (sink != null)
            {
                try
                {
                    sink(entry);
                }
                catch (Exception sinkEx)
                {
                    Trace.WriteLine($"[ExceptionTrace.Sink] {sinkEx.GetType().Name}: {sinkEx.Message}");
                }
            }
        }

        /// <summary>
        /// Returns up to <paramref name="maxCount"/> most recent entries, ordered oldest to newest.
        /// </summary>
        public static IReadOnlyList<ExceptionTraceEntry> GetRecent(int maxCount = 50)
        {
            if (maxCount <= 0)
            {
                return Array.Empty<ExceptionTraceEntry>();
            }

            lock (BufferLock)
            {
                int take = Math.Min(maxCount, _count);
                if (take == 0)
                {
                    return Array.Empty<ExceptionTraceEntry>();
                }

                var result = new ExceptionTraceEntry[take];
                int startIndex = (_writeIndex - take + Buffer.Length) % Buffer.Length;
                for (int i = 0; i < take; i++)
                {
                    result[i] = Buffer[(startIndex + i) % Buffer.Length];
                }

                return result;
            }
        }

        /// <summary>
        /// Clears all buffered entries and resets <see cref="TotalCount"/>.
        /// </summary>
        public static void Clear()
        {
            lock (BufferLock)
            {
                Array.Clear(Buffer, 0, Buffer.Length);
                _writeIndex = 0;
                _count = 0;
            }

            Interlocked.Exchange(ref _totalCount, 0);
        }
    }
}
