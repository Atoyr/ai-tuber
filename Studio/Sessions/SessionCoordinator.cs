using Medoz.AiTuber.Core;
using Medoz.Studio.LiveHosting;

namespace Medoz.Studio.Sessions;

/// <summary>
/// 発話セッション (配信 / ゲーム実況) の調停役 (design.md「セッションと音声」)。
/// - 音声出力は同時に1セッションだけが使う。開始時に <see cref="Acquire"/> でリースを原子的に取り、
///   取れなければ 409 (同時開始の競合も1つだけが勝つ)
/// - プロセス間でも、Live CLI / GameCommentary CLI / 別の Studio と同じロックファイルで排他する
/// - リースは開始失敗・停止・故障後の停止のいずれでも <see cref="SessionLease.Dispose"/> で解放され、二重解放は無害
/// </summary>
public sealed class SessionCoordinator
{
    private readonly object _lock = new();
    private readonly Func<string, IDisposable?> _acquireProcessLock;
    private SessionLease? _current;

    /// <param name="acquireProcessLock">
    /// プロセス間ロックの取得 (owner を受け取り、取れなければ null)。null ならプロセス間ロックなし (テスト用)。
    /// </param>
    public SessionCoordinator(Func<string, IDisposable?>? acquireProcessLock = null)
    {
        _acquireProcessLock = acquireProcessLock ?? (_ => NoopDisposable.Instance);
    }

    /// <summary>既定: data/locks/speech.lock でプロセス間排他する調停役。</summary>
    public static SessionCoordinator WithSpeechLock(string dataDir)
    {
        string path = SpeechResourceLock.DefaultPath(dataDir);
        return new SessionCoordinator(owner => SpeechResourceLock.TryAcquire(path, $"Studio:{owner}", out _));
    }

    /// <summary>現在リースを持っているセッション名 (無ければ null)。</summary>
    public string? CurrentOwner
    {
        get { lock (_lock) { return _current?.Owner; } }
    }

    public ActivityRuntime? ActiveRuntime
    {
        get { lock (_lock) { return _current?.Runtime; } }
    }

    /// <summary>リースを取得する。他のセッションが使用中なら 409。</summary>
    public SessionLease Acquire(string owner)
    {
        lock (_lock)
        {
            if (_current is not null)
            {
                throw new LiveSessionHostException(409, _current.Owner == owner
                    ? $"{Label(owner)}は既に開始されています。先に停止してください。"
                    : $"{Label(_current.Owner)}の実行中は{Label(owner)}を開始できません (発話が重なるため)。先に停止してください。");
            }
            IDisposable? processLock = _acquireProcessLock(owner);
            if (processLock is null)
            {
                throw new LiveSessionHostException(409,
                    "別のプロセス (Live / GameCommentary の CLI や別の Studio) が音声出力を使用中です。そちらを停止してから開始してください。");
            }
            _current = new SessionLease(this, owner, processLock);
            return _current;
        }
    }

    internal void Release(SessionLease lease)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_current, lease))
            {
                _current = null;
            }
        }
    }

    private static string Label(string owner) => owner switch
    {
        "live" => "配信セッション",
        "commentary" => "ゲーム実況",
        "unified" => "統合セッション",
        "farm" => "牧場の実況",
        _ => owner,
    };

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}

/// <summary>発話資源のリース。Dispose で解放 (何度呼んでもよい)。</summary>
public sealed class SessionLease : IDisposable
{
    private readonly SessionCoordinator _owner;
    private IDisposable? _processLock;

    internal SessionLease(SessionCoordinator owner, string name, IDisposable processLock)
    {
        _owner = owner;
        Owner = name;
        _processLock = processLock;
    }

    public string Owner { get; }
    internal volatile ActivityRuntime? Runtime;

    public void Dispose()
    {
        IDisposable? processLock = Interlocked.Exchange(ref _processLock, null);
        if (processLock is null)
        {
            return;
        }
        try
        {
            processLock.Dispose();
        }
        finally
        {
            _owner.Release(this);
        }
    }
}
