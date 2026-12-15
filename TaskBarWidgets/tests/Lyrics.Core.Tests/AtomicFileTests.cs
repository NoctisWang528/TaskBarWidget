using TaskbarLyrics.Core.Utilities;
using Xunit;

namespace TaskbarLyrics.Core.Tests;

[Collection("Product data root")]
public sealed class AtomicFileTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("tbw-atomic-");
    private string Target => Path.Combine(_root.FullName, "cache.json");

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void CreatesParentsAndWritesBesideTheDestination()
    {
        var path = Path.Combine(_root.FullName, "folder", "nested", "cache.json");
        AtomicFile.Write(path, stream =>
        {
            var actual = Assert.IsType<FileStream>(stream);
            Assert.Equal(Path.GetDirectoryName(path), Path.GetDirectoryName(actual.Name));
            stream.Write("complete"u8);
        });
        Assert.Equal("complete", File.ReadAllText(path));
        Assert.Empty(_root.EnumerateFiles("*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void CreateCollisionLeavesOtherWritersFileUntouched()
    {
        var existing = Target + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(existing, "other writer");

        Assert.ThrowsAny<IOException>(() =>
            AtomicFile.WriteCore(Target, existing, stream => stream.WriteByte(1)));

        Assert.Equal("other writer", File.ReadAllText(existing));
        Assert.False(File.Exists(Target));
    }

    [Fact]
    public void WriterFailurePreservesOriginalExceptionAndPreviousContents()
    {
        File.WriteAllText(Target, "previous");
        var failure = new InvalidOperationException("serialization failed");

        var actual = Assert.Throws<InvalidOperationException>(() => AtomicFile.Write(Target, stream =>
        {
            stream.Write("partial"u8);
            stream.Flush();
            throw failure;
        }));

        Assert.Same(failure, actual);
        Assert.Equal("previous", File.ReadAllText(Target));
        Assert.Empty(_root.EnumerateFiles("*.tmp"));
    }

    [Fact]
    public void CleanupFailureDoesNotMaskWriterFailure()
    {
        if (!OperatingSystem.IsWindows()) return;

        var failure = new InvalidOperationException("serialization failed");
        FileStream? reader = null;
        try
        {
            var actual = Assert.Throws<InvalidOperationException>(() => AtomicFile.Write(Target, stream =>
            {
                // Simulate another reader denying delete access after the writer closes.
                stream.Dispose();
                reader = File.OpenRead(Assert.Single(_root.EnumerateFiles("*.tmp")).FullName);
                throw failure;
            }));

            Assert.Same(failure, actual);
            Assert.False(File.Exists(Target));
            Assert.Single(_root.EnumerateFiles("*.tmp"));
        }
        finally
        {
            reader?.Dispose();
        }
    }

    [Fact]
    public void DeniedReplacementNeverReplaysTheWriterOrRemovesTheDestination()
    {
        if (!OperatingSystem.IsWindows()) return;
        File.WriteAllText(Target, "previous");
        var writes = 0;
        using (File.OpenRead(Target))
        {
            var failure = Record.Exception(() => AtomicFile.Write(Target, stream =>
            {
                writes++;
                stream.Write("replacement"u8);
            }));
            Assert.True(failure is IOException or UnauthorizedAccessException);
            Assert.Equal(1, writes);
            Assert.Equal("previous", File.ReadAllText(Target));
            Assert.Empty(_root.EnumerateFiles("*.tmp"));
        }
        AtomicFile.Write(Target, stream => stream.Write("recovered"u8));
        Assert.Equal("recovered", File.ReadAllText(Target));
    }

    [Fact]
    public void FailedMoveCleansUpOnlyTheNewFile()
    {
        Directory.CreateDirectory(Target);
        var prefix = Path.Combine(_root.FullName, ".cache.json");
        var existing = prefix + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(existing, "other writer");

        var error = Record.Exception(() => AtomicFile.Write(Target, stream =>
        {
            stream.Write("new"u8);
            Assert.Equal(2, _root.GetFiles(".cache.json.*.tmp").Length);
        }));

        Assert.True(error is IOException or UnauthorizedAccessException);
        Assert.True(Directory.Exists(Target));
        Assert.Equal("other writer", File.ReadAllText(existing));
        Assert.Single(_root.EnumerateFiles("*.tmp"));
    }

    [Fact]
    public async Task ConcurrentWritersPublishOnlyCompletedFilesInMoveOrder()
    {
        File.WriteAllText(Target, "previous");
        var timeout = TimeSpan.FromSeconds(10);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var first = Task.Run(() => AtomicFile.Write(Target, stream =>
        {
            stream.Write("first"u8);
            stream.Flush();
            started.SetResult();
            Assert.True(release.Wait(timeout + timeout));
            stream.Write(" complete"u8);
        }));
        try
        {
            await started.Task.WaitAsync(timeout);
            Assert.Equal("previous", File.ReadAllText(Target));
            AtomicFile.Write(Target, stream =>
            {
                Assert.Equal(2, _root.GetFiles(".cache.json.*.tmp").Length);
                stream.Write("second"u8);
            });
            Assert.Equal("second", File.ReadAllText(Target));
            Assert.Single(_root.EnumerateFiles("*.tmp"));
        }
        finally
        {
            release.Set();
            await first.WaitAsync(timeout);
        }

        Assert.Equal("first complete", File.ReadAllText(Target));
        Assert.Empty(_root.EnumerateFiles("*.tmp"));
    }
}
