using System;
using System.IO;

namespace RevitMCP.Tests.TestHelpers
{
    public abstract class TempDirectoryTestBase : IDisposable
    {
        protected string TempRoot { get; }

        protected TempDirectoryTestBase(string prefix = "RevitMCP_Tests_")
        {
            TempRoot = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(TempRoot);
        }

        public virtual void Dispose()
        {
            try
            {
                if (Directory.Exists(TempRoot))
                {
                    Directory.Delete(TempRoot, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best-effort temp directory cleanup.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort temp directory cleanup.
            }

            GC.SuppressFinalize(this);
        }
    }
}
