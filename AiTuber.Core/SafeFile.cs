using System.Text;

namespace Medoz.AiTuber.Core;

/// <summary>
/// 安全な保存の基盤 (design.md「記憶と反省」)。
/// - <see cref="WriteAllTextAtomic"/>: 一時ファイルに書いてから置換するので、書き込み中の異常終了で本体が壊れない
/// - <see cref="AcquireLock"/>: ロックファイル (FileShare.None) による複数プロセス間の排他。スレッドに依存しない
/// - <see cref="BackupCorrupt"/>: 壊れたファイルを上書きせず退避する
/// </summary>
public static class SafeFile
{
    /// <summary>テキストを原子的に書き込む。keepBackup なら直前の内容を "&lt;path&gt;.bak" に残す。</summary>
    public static void WriteAllTextAtomic(string path, string content, bool keepBackup = false)
    {
        string fullPath = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            if (keepBackup && File.Exists(fullPath))
            {
                File.Copy(fullPath, fullPath + ".bak", overwrite: true);
            }
            File.Move(temp, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// ロックファイルで排他を取る。timeout 内に取れなければ <see cref="TimeoutException"/>。
    /// 返り値を Dispose すると解放される (プロセスが落ちた場合も OS がハンドルを閉じるので残留しない)。
    /// </summary>
    public static IDisposable AcquireLock(string lockPath, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            IDisposable? handle = TryAcquireLock(lockPath);
            if (handle is not null)
            {
                return handle;
            }
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"ロックを取得できませんでした: {Path.GetFullPath(lockPath)}");
            }
            Thread.Sleep(15);
        }
    }

    /// <summary>ロックファイルで排他を取る。取れなければ null (待たない)。</summary>
    public static IDisposable? TryAcquireLock(string lockPath, string? ownerInfo = null)
    {
        string fullPath = Path.GetFullPath(lockPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        try
        {
            var stream = new FileStream(fullPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (ownerInfo is not null)
            {
                stream.SetLength(0);
                byte[] bytes = Encoding.UTF8.GetBytes(ownerInfo);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
            return stream;
        }
        catch (IOException)
        {
            return null; // 他プロセス (または同一プロセスの別ハンドル) が保持中
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>壊れたファイルを "&lt;path&gt;.corrupt-yyyyMMddHHmmss" にコピーして退避し、退避先を返す。</summary>
    public static string BackupCorrupt(string path)
    {
        string backup = $"{path}.corrupt-{DateTime.Now:yyyyMMddHHmmssfff}";
        File.Copy(path, backup, overwrite: false);
        return backup;
    }
}

/// <summary>
/// 音声出力など、同時に1つのセッションしか使ってはいけない資源のプロセス間ロック
/// (Live CLI / GameCommentary CLI / Studio が同じ CABLE Input に同時に喋らないようにする)。
/// </summary>
public static class SpeechResourceLock
{
    /// <summary>既定のロックファイルパス (data/locks/speech.lock)。</summary>
    public static string DefaultPath(string dataDir) => Path.Combine(dataDir, "locks", "speech.lock");

    /// <summary>
    /// ロックを取得する。他で使用中なら null を返し、<paramref name="holder"/> に保持者の情報を入れる (読めれば)。
    /// </summary>
    public static IDisposable? TryAcquire(string lockPath, string owner, out string? holder)
    {
        holder = null;
        IDisposable? handle = SafeFile.TryAcquireLock(lockPath,
            $"{owner} (pid {Environment.ProcessId}, {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss})");
        if (handle is null)
        {
            holder = "別のセッション";
        }
        return handle;
    }
}
