using System.Collections.Concurrent;
using PortwayApi.Services.Configuration;
using PortwayApi.Tests.Support;
using Xunit;

namespace PortwayApi.Tests.Services;

/// <summary>
/// The watcher handles a burst of writes once, after the last write
/// </summary>
public sealed class FileWatchPumpTests
{
    private sealed class RecordingPump(string path) : FileWatchPump(path, "Test")
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        protected override TimeSpan DebounceTime => TimeSpan.FromMilliseconds(300);

        protected override Task HandleFileChangeAsync(string filePath, WatcherChangeTypes changeType)
        {
            Seen.Enqueue(File.Exists(filePath) ? File.ReadAllText(filePath) : "");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task BurstOfWrites_HandledOnceWithFinalContent()
    {
        using var temp = new TempDirectory("pump");
        var file = temp.Combine("entity.json");
        File.WriteAllText(file, "{}");
        var pump = new RecordingPump(temp.Path);
        await pump.StartAsync(TestContext.Current.CancellationToken);

        using (var editor = new FileStream(file, FileMode.Truncate, FileAccess.Write))
        {
            editor.Flush(flushToDisk: true);
            editor.Write("{\"v\":2}"u8);
        }
        await Poll.UntilAsync(() => !pump.Seen.IsEmpty, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await pump.StopAsync(TestContext.Current.CancellationToken);
        pump.Dispose();
        Assert.Equal(["{\"v\":2}"], pump.Seen);
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "rename")]
    private static extern int Rename(string oldPath, string newPath);

    private sealed class PathPump(string path) : FileWatchPump(path, "Test")
    {
        public ConcurrentQueue<(string Path, WatcherChangeTypes Type)> Seen { get; } = new();

        protected override TimeSpan DebounceTime => TimeSpan.FromMilliseconds(300);

        protected override Task HandleFileChangeAsync(string filePath, WatcherChangeTypes changeType)
        {
            Seen.Enqueue((filePath, changeType));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ConfigMapSymlinkSwap_ReportsMountedPathsAsChanged()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Kubernetes atomic writer layout is Linux only");
        var ct = TestContext.Current.CancellationToken;
        using var temp = new TempDirectory("configmap");
        void WriteVersion(string version, string content)
        {
            Directory.CreateDirectory(temp.Combine(version, "dev"));
            File.WriteAllText(temp.Combine(version, "settings.json"), content);
            File.WriteAllText(temp.Combine(version, "dev", "settings.json"), content);
        }
        WriteVersion("..2026_12_13_10_00_00.1", "{}");
        File.CreateSymbolicLink(temp.Combine("..data"), "..2026_12_13_10_00_00.1");
        File.CreateSymbolicLink(temp.Combine("settings.json"), Path.Combine("..data", "settings.json"));
        Directory.CreateSymbolicLink(temp.Combine("dev"), Path.Combine("..data", "dev"));
        var pump = new PathPump(temp.Path);
        await pump.StartAsync(ct);

        WriteVersion("..2026_12_13_10_05_00.2", "{\"v\":2}");
        File.CreateSymbolicLink(temp.Combine("..data_tmp"), "..2026_12_13_10_05_00.2");
        Assert.Equal(0, Rename(temp.Combine("..data_tmp"), temp.Combine("..data")));
        Directory.Delete(temp.Combine("..2026_12_13_10_00_00.1"), recursive: true);
        await Poll.UntilAsync(() => pump.Seen.Count >= 2, TimeSpan.FromSeconds(5), ct);

        await pump.StopAsync(ct);
        pump.Dispose();
        Assert.Equal(
            [(temp.Combine("dev", "settings.json"), WatcherChangeTypes.Changed), (temp.Combine("settings.json"), WatcherChangeTypes.Changed)],
            pump.Seen.Distinct().OrderBy(e => e.Path, StringComparer.Ordinal));
    }
}
