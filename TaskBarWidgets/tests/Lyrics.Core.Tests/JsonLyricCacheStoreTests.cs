using System.Text.Json.Serialization;
using TaskbarLyrics.Core.Models;
using TaskbarLyrics.Core.Services;
using Xunit;

namespace TaskbarLyrics.Core.Tests;

public sealed class JsonLyricCacheStoreTests
{
    private sealed record Entry(string Value) : IJsonOnSerializing
    {
        internal Action? DuringFirstWrite;
        public void OnSerializing() => Interlocked.Exchange(ref DuringFirstWrite, null)?.Invoke();
    }

    [Fact]
    public async Task ConcurrentMemoryHitDoesNotWaitForDiskSerialization()
    {
        var directory = Directory.CreateTempSubdirectory("tbw-lyrics-");
        var store = new JsonLyricCacheStore<Entry>(Path.Combine(directory.FullName, "cache.json"));
        using var release = new ManualResetEventSlim();
        var serializing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(5);
        store.Store("key", new("original"));
        var writer = Task.Run(() => store.Store("other", new("pending")
        {
            DuringFirstWrite = () =>
            {
                serializing.SetResult();
                Assert.True(release.Wait(timeout + timeout));
            }
        }));
        try
        {
            await serializing.Task.WaitAsync(timeout);
            await Task.Run(() =>
            {
                Assert.True(store.TryGet("key", out var value, out var source));
                Assert.Equal("original", value!.Value);
                Assert.Equal(LyricAcquisitionKind.MemoryCache, source);
            }).WaitAsync(timeout);
        }
        finally
        {
            release.Set();
            try { await writer.WaitAsync(timeout); }
            finally { directory.Delete(recursive: true); }
        }
    }

    [Theory]
    [InlineData("write", "pending")]
    [InlineData("remove", null)]
    [InlineData("clear", null)]
    public void WaitingMutationCannotPublishBeforeAnEarlierWriteCompletes(string operation, string? expected)
    {
        var directory = Directory.CreateTempSubdirectory("tbw-lyrics-");
        var path = Path.Combine(directory.FullName, "cache.json");
        var store = new JsonLyricCacheStore<Entry>(path);
        var worker = new Thread(() =>
        {
            if (operation == "write") store.Store("Key", new("pending"));
            else if (operation == "remove") store.Remove("KEY");
            else store.Clear();
        }) { IsBackground = true };
        try
        {
            store.Store("key", new("original"));
            string? observed = null;
            var acquisition = LyricAcquisitionKind.Unknown;
            // Hold an actual JSON write open while the second operation queues.
            // Reading the key here must not resurrect an entry being removed.
            store.Store("barrier", new("other")
            {
                DuringFirstWrite = () =>
                {
                    worker.Start();
                    Assert.True(SpinWait.SpinUntil(() => (worker.ThreadState & ThreadState.WaitSleepJoin) != 0,
                        TimeSpan.FromSeconds(5)));
                    store.TryGet("key", out var value, out acquisition);
                    observed = value?.Value;
                }
            });
            Assert.True(worker.Join(TimeSpan.FromSeconds(5)));
            store.TryGet("key", out var live, out _);
            var reopened = new JsonLyricCacheStore<Entry>(path);
            reopened.TryGet("key", out var disk, out _);
            Assert.Equal(expected, disk?.Value);
            Assert.Equal(disk?.Value, live?.Value);
            Assert.Equal("original", observed);
            Assert.Equal(LyricAcquisitionKind.MemoryCache, acquisition);
        }
        finally
        {
            if (worker.IsAlive) worker.Join(TimeSpan.FromSeconds(5));
            directory.Delete(recursive: true);
        }
    }
}
