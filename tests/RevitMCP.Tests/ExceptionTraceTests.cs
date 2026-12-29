using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using RevitMCP.Shared.Diagnostics;
using Xunit;

namespace RevitMCP.Tests
{
    [CollectionDefinition("ExceptionTraceTests", DisableParallelization = true)]
    public class ExceptionTraceCollection
    {
    }

    [Collection("ExceptionTraceTests")]
    public class ExceptionTraceTests : IDisposable
    {
        public ExceptionTraceTests()
        {
            ExceptionTrace.Sink = null;
            ExceptionTrace.Clear();
        }

        public void Dispose()
        {
            ExceptionTrace.Sink = null;
            ExceptionTrace.Clear();
            GC.SuppressFinalize(this);
        }

        [Fact]
        public void Log_IgnoresNullException()
        {
            ExceptionTrace.Log("Ctx", null);

            Assert.Equal(0, ExceptionTrace.TotalCount);
            Assert.Empty(ExceptionTrace.GetRecent());
        }

        [Fact]
        public void Log_RecordsEntryAndIncrementsTotalCount()
        {
            var ex = new InvalidOperationException("Boom");
            ExceptionTrace.Log("TestContext", ex);

            Assert.Equal(1, ExceptionTrace.TotalCount);
            IReadOnlyList<ExceptionTraceEntry> recent = ExceptionTrace.GetRecent();
            Assert.Single(recent);
            Assert.Equal("TestContext", recent[0].Context);
            Assert.Equal(nameof(InvalidOperationException), recent[0].ExceptionType);
            Assert.Equal("Boom", recent[0].Message);
            Assert.NotEqual(default, recent[0].TimestampUtc);
        }

        [Fact]
        public void Log_UsesGeneralContextWhenNullOrEmpty()
        {
            ExceptionTrace.Log(string.Empty, new ArgumentException("empty"));
            ExceptionTrace.Log(null!, new ArgumentException("null"));

            IReadOnlyList<ExceptionTraceEntry> recent = ExceptionTrace.GetRecent();
            Assert.Equal(2, recent.Count);
            Assert.Equal("General", recent[0].Context);
            Assert.Equal("General", recent[1].Context);
        }

        [Fact]
        public void RingBuffer_OverwritesOldestEntriesBeyondCapacity()
        {
            int totalToLog = ExceptionTrace.DefaultCapacity + 25;
            for (int i = 0; i < totalToLog; i++)
            {
                ExceptionTrace.Log($"Ctx{i}", new InvalidOperationException($"Msg{i}"));
            }

            Assert.Equal(totalToLog, ExceptionTrace.TotalCount);

            IReadOnlyList<ExceptionTraceEntry> allBuffered = ExceptionTrace.GetRecent(ExceptionTrace.DefaultCapacity + 100);
            Assert.Equal(ExceptionTrace.DefaultCapacity, allBuffered.Count);
            Assert.Equal("Ctx25", allBuffered[0].Context);
            Assert.Equal($"Ctx{totalToLog - 1}", allBuffered[allBuffered.Count - 1].Context);

            IReadOnlyList<ExceptionTraceEntry> lastFive = ExceptionTrace.GetRecent(5);
            Assert.Equal(5, lastFive.Count);
            Assert.Equal($"Ctx{totalToLog - 5}", lastFive[0].Context);
            Assert.Equal($"Ctx{totalToLog - 1}", lastFive[4].Context);
        }

        [Fact]
        public void GetRecent_NonPositiveMaxCount_ReturnsEmpty()
        {
            ExceptionTrace.Log("Ctx", new InvalidOperationException("err"));

            Assert.Empty(ExceptionTrace.GetRecent(0));
            Assert.Empty(ExceptionTrace.GetRecent(-10));
        }

        [Fact]
        public void Clear_EmptiesBufferAndResetsTotalCount()
        {
            ExceptionTrace.Log("Ctx", new InvalidOperationException("err"));
            Assert.Equal(1, ExceptionTrace.TotalCount);
            Assert.Single(ExceptionTrace.GetRecent());

            ExceptionTrace.Clear();

            Assert.Equal(0, ExceptionTrace.TotalCount);
            Assert.Empty(ExceptionTrace.GetRecent());
        }

        [Fact]
        public void Sink_ReceivesEntry_AndSwallowsSinkException()
        {
            var received = new List<ExceptionTraceEntry>();
            ExceptionTrace.Sink = entry =>
            {
                received.Add(entry);
                throw new InvalidOperationException("Sink failure");
            };

            ExceptionTrace.Log("Caller", new FormatException("bad input"));

            Assert.Single(received);
            Assert.Equal("Caller", received[0].Context);
            Assert.Equal(nameof(FormatException), received[0].ExceptionType);
            Assert.Equal(1, ExceptionTrace.TotalCount);
            Assert.Single(ExceptionTrace.GetRecent());
        }

        [Fact]
        public void Log_IsThreadSafe()
        {
            const int threads = 8;
            const int perThread = 100;

            Parallel.For(0, threads, t =>
            {
                for (int i = 0; i < perThread; i++)
                {
                    ExceptionTrace.Log($"T{t}", new InvalidOperationException($"E{i}"));
                    if (i % 20 == 0)
                    {
                        _ = ExceptionTrace.GetRecent(10);
                    }
                }
            });

            Assert.Equal(threads * perThread, ExceptionTrace.TotalCount);
            Assert.Equal(ExceptionTrace.DefaultCapacity, ExceptionTrace.GetRecent(ExceptionTrace.DefaultCapacity).Count);
        }
    }
}
