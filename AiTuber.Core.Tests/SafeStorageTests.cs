using Medoz.AiTuber.Core;

namespace Medoz.AiTuber.Core.Tests;

/// <summary>SharedMemory の同時更新・破損・原子的保存と、プロセス間ロックのテスト。</summary>
public class SafeStorageTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _memoryPath;

    public SafeStorageTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "aituber-safe-" + Guid.NewGuid().ToString("N"));
        _memoryPath = Path.Combine(_tempDir, "potofu", "memory.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task 複数インスタンスから同時に追記しても更新を失わない()
    {
        // 別プロセス相当: インスタンスを分け、ロックファイル (OS のファイル共有制御) だけで直列化されること
        const int writers = 4, perWriter = 20;
        var instances = Enumerable.Range(0, writers)
            .Select(_ => new SharedMemory(_memoryPath, recentTweetsKeep: 1000)).ToArray();
        // 各回で全員を競合させる。遅いディスクでも、同じ書き手が次の回のロックを先取りし続けないようにする。
        for (int i = 0; i < perWriter; i++)
        {
            int round = i;
            await Task.WhenAll(instances.Select((memory, w) =>
                Task.Run(() => memory.AddTweet($"w{w}-{round}"))));
        }

        var data = new SharedMemory(_memoryPath).Load();
        Assert.Equal(writers * perWriter, data.RecentTweets.Count);
        Assert.Equal(writers * perWriter, data.RecentTweets.Distinct().Count());
    }

    [Fact]
    public void 壊れたJSONは退避して例外にし上書きしない()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_memoryPath)!);
        File.WriteAllText(_memoryPath, "{ \"stream_notes\": [ 壊れて");
        var memory = new SharedMemory(_memoryPath);

        var ex = Assert.Throws<MemoryCorruptedException>(() => memory.AddStreamNote("新しいメモ"));

        Assert.Contains("壊れています", ex.Message);
        // 原本は書き換えられていない
        Assert.Equal("{ \"stream_notes\": [ 壊れて", File.ReadAllText(_memoryPath));
        // 退避ファイルが作られている
        var backups = Directory.GetFiles(Path.GetDirectoryName(_memoryPath)!, "memory.json.corrupt-*");
        Assert.Single(backups);
        Assert.Equal("{ \"stream_notes\": [ 壊れて", File.ReadAllText(backups[0]));
    }

    [Fact]
    public void 保存はSQLiteを使いJSONスナップショットを増やさない()
    {
        var memory = new SharedMemory(_memoryPath);
        memory.AddStreamNote("1回目");
        memory.AddStreamNote("2回目");

        string dir = Path.GetDirectoryName(_memoryPath)!;
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        string bak = _memoryPath + ".bak";
        Assert.False(File.Exists(bak));
        Assert.False(File.Exists(_memoryPath));
        Assert.True(File.Exists(memory.Store.DatabasePath));
        Assert.Equal(2, memory.Load().StreamNotes.Count);
    }

    [Fact]
    public void null配列を含む手編集のJSONも読める()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_memoryPath)!);
        File.WriteAllText(_memoryPath, "{ \"stream_notes\": null, \"recent_tweets\": [\"a\"] }");

        new SharedMemory(_memoryPath).AddStreamNote("メモ");

        var data = new SharedMemory(_memoryPath).Load();
        Assert.Single(data.StreamNotes);
        Assert.Equal(new[] { "a" }, data.RecentTweets);
    }

    [Fact]
    public void ロック保持中は別のロック取得が失敗し解放後は取得できる()
    {
        string lockPath = Path.Combine(_tempDir, "locks", "speech.lock");

        using (var first = SpeechResourceLock.TryAcquire(lockPath, "test-a", out _))
        {
            Assert.NotNull(first);
            var second = SpeechResourceLock.TryAcquire(lockPath, "test-b", out string? holder);
            Assert.Null(second);
            Assert.NotNull(holder);
        }

        using var third = SpeechResourceLock.TryAcquire(lockPath, "test-c", out _);
        Assert.NotNull(third);
    }

    [Fact]
    public void AcquireLockは期限内に取れなければTimeoutException()
    {
        string lockPath = Path.Combine(_tempDir, "x.lock");
        using var held = SafeFile.AcquireLock(lockPath, TimeSpan.FromSeconds(1));

        Assert.Throws<TimeoutException>(() => SafeFile.AcquireLock(lockPath, TimeSpan.FromMilliseconds(100)));
    }
}
