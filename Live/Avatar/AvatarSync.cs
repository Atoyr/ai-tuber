using System.Threading.Channels;

namespace Medoz.Live;

/// <summary>アバター側が受け付ける表情操作の範囲。</summary>
public sealed record AvatarCapabilities(bool SupportsExpressions, IReadOnlyCollection<string> Expressions)
{
    /// <summary>表情操作を持たない (neutral 固定)。</summary>
    public static readonly AvatarCapabilities None = new(false, Array.Empty<string>());
}

/// <summary>
/// 外部アバター (PuruPuru 等) の表情を操作するアダプタ (design.md「アバター、字幕、音声の同期」)。
/// 具体的な外部 API を前提にせず、接続・表情設定・解除の3操作に限定する。
/// 実装は例外を投げてよい (<see cref="AvatarSync"/> が捕捉し、音声・字幕は続行する)。
/// </summary>
public interface IAvatarAdapter : IAsyncDisposable
{
    /// <summary>表示名 (Studio の状態表示用)。</summary>
    string Name { get; }

    /// <summary>接続・疎通確認。結果として対応範囲を返す。</summary>
    Task<AvatarCapabilities> ConnectAsync(CancellationToken ct);

    /// <summary>表情を設定する (<see cref="AvatarCapabilities.Expressions"/> に含まれる値のみ渡される)。</summary>
    Task SetExpressionAsync(string expression, CancellationToken ct);

    /// <summary>表情を解除して neutral に戻す。</summary>
    Task ResetAsync(CancellationToken ct);
}

/// <summary>アバター連携の状態。</summary>
public enum AvatarLinkState
{
    /// <summary>配信者が無効化した。</summary>
    Disabled,

    /// <summary>接続確認中。</summary>
    Connecting,

    /// <summary>表情連携が動作している。</summary>
    Active,

    /// <summary>接続できたが表情操作に対応していない (neutral 固定)。</summary>
    Unsupported,

    /// <summary>接続・操作に失敗した (音声・字幕は続行)。</summary>
    Error,
}

/// <summary>アバター連携の状態通知 (Studio 表示用)。</summary>
public sealed record AvatarStatus(AvatarLinkState State, string Adapter, string Detail, string Expression);

/// <summary>
/// 再生状態に合わせてアバターの表情を切り替える調停役。
/// - 再生開始 (<see cref="OnPlaybackStarted"/>) で表情を設定し、終了・中断・失敗 (<see cref="OnPlaybackEnded"/>) で neutral に戻す
/// - 表情は許可値に正規化し、未知値・アダプタ非対応の値は neutral
/// - アダプタ呼び出しは専用の1本のワーカーで順番に実行し (順序の逆転を防ぐ)、期限を設ける。
///   呼び出し側 (音声経路) は待たない = アダプタの遅延・切断・例外で音声と字幕を止めない
/// - 終了通知が来なくても <c>maxHold</c> 経過で neutral に戻す (古い表情を残さない)
/// - 無効化時・非対応時は一切アダプタを呼ばない
/// </summary>
public sealed class AvatarSync : IAsyncDisposable
{
    /// <summary>neutral (表情なし) を表す値。</summary>
    public const string Neutral = "neutral";

    private readonly IAvatarAdapter? _adapter;
    private readonly bool _enabled;
    private readonly TimeSpan _maxHold;
    private readonly TimeSpan _callTimeout;
    private readonly Action<AvatarStatus>? _onStatus;
    private readonly Channel<string> _requests = Channel.CreateBounded<string>(
        new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private Task? _worker;
    private Timer? _holdTimer;
    private long _holdGeneration;
    private AvatarCapabilities _capabilities = AvatarCapabilities.None;
    private AvatarStatus _status;
    private string _desired = Neutral;
    private Task? _disposeTask;

    /// <param name="adapter">アバターアダプタ。null なら無効 (neutral 固定・何も呼ばない)。</param>
    /// <param name="enabled">配信者による有効/無効。false ならアダプタを呼ばない。</param>
    /// <param name="maxHold">1回の表情を保持する上限。終了通知が来なくてもこの時間で neutral に戻す。</param>
    /// <param name="callTimeout">アダプタ1呼び出しの期限。</param>
    public AvatarSync(IAvatarAdapter? adapter, bool enabled = true, TimeSpan? maxHold = null,
                      TimeSpan? callTimeout = null, Action<AvatarStatus>? onStatus = null)
    {
        _adapter = adapter;
        _enabled = enabled && adapter is not null;
        _maxHold = maxHold ?? TimeSpan.FromSeconds(20);
        _callTimeout = callTimeout ?? TimeSpan.FromSeconds(2);
        _onStatus = onStatus;
        _status = new AvatarStatus(_enabled ? AvatarLinkState.Connecting : AvatarLinkState.Disabled,
                                   adapter?.Name ?? "なし",
                                   _enabled ? "接続確認中" : "表情連携は無効です (neutral 固定)", Neutral);
    }

    /// <summary>現在の状態。</summary>
    public AvatarStatus Status
    {
        get { lock (_lock) { return _status; } }
    }

    /// <summary>現在アダプタに要求している表情 (テスト・表示用)。</summary>
    public string DesiredExpression
    {
        get { lock (_lock) { return _desired; } }
    }

    /// <summary>
    /// 接続確認してワーカーを起動する。接続失敗は例外にせず Error 状態にする (音声は続行)。
    /// </summary>
    public async Task StartAsync(CancellationToken ct)
    {
        if (!_enabled)
        {
            Publish(_status);
            return;
        }
        Publish(_status);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_callTimeout);
            AvatarCapabilities caps = await _adapter!.ConnectAsync(timeout.Token).WaitAsync(timeout.Token);
            lock (_lock)
            {
                _capabilities = caps ?? AvatarCapabilities.None;
            }
            if (_capabilities.SupportsExpressions)
            {
                SetStatus(AvatarLinkState.Active, $"表情連携中 ({string.Join(", ", _capabilities.Expressions)})");
                _worker = Task.Run(WorkerAsync);
            }
            else
            {
                SetStatus(AvatarLinkState.Unsupported, "接続済み。表情の外部操作に未対応のため neutral 固定 (音声・字幕は通常どおり)");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            SetStatus(AvatarLinkState.Error, $"接続できません ({Describe(ex)})。neutral 固定で音声・字幕を続行します");
        }
    }

    /// <summary>許可された表情値に正規化する。未知値・空・アダプタ非対応は neutral。</summary>
    public string Normalize(string? emotion)
    {
        if (string.IsNullOrWhiteSpace(emotion))
        {
            return Neutral;
        }
        string e = emotion.Trim().ToLowerInvariant();
        AvatarCapabilities caps;
        lock (_lock)
        {
            caps = _capabilities;
        }
        return caps.SupportsExpressions && caps.Expressions.Contains(e, StringComparer.OrdinalIgnoreCase) ? e : Neutral;
    }

    /// <summary>セグメントの再生開始。表情を設定し、保持上限のタイマーを掛け直す。待たない。</summary>
    public void OnPlaybackStarted(string? emotion)
    {
        string expression = Normalize(emotion);
        long generation;
        lock (_lock)
        {
            if (_disposeTask is not null) return;
            _desired = expression;
            generation = ++_holdGeneration;
            _holdTimer?.Dispose();
            _holdTimer = expression == Neutral ? null
                : new Timer(_ => OnHoldExpired(generation), null, _maxHold, Timeout.InfiniteTimeSpan);
        }
        Request(expression);
    }

    /// <summary>セグメントの再生終了 (完了・中断・失敗のいずれも)。neutral に戻す。待たない。</summary>
    public void OnPlaybackEnded()
    {
        lock (_lock)
        {
            _holdGeneration++;
            _holdTimer?.Dispose();
            _holdTimer = null;
            if (_desired == Neutral)
            {
                return;
            }
            _desired = Neutral;
        }
        Request(Neutral);
    }

    private void OnHoldExpired(long generation)
    {
        lock (_lock)
        {
            if (generation != _holdGeneration || _desired == Neutral)
            {
                return;
            }
            _desired = Neutral;
        }
        Request(Neutral);
    }

    private void Request(string expression)
    {
        if (!IsActiveOrRecovering())
        {
            return; // 無効・非対応・未接続ならアダプタを呼ばない
        }
        _requests.Writer.TryWrite(expression);
    }

    private bool IsActiveOrRecovering()
    {
        lock (_lock)
        {
            return _enabled && _capabilities.SupportsExpressions && _worker is not null;
        }
    }

    // アダプタ呼び出しを1本で直列実行する。失敗しても次の要求で再試行し、成功したら Active に戻す。
    private async Task WorkerAsync()
    {
        try
        {
            await foreach (string expression in _requests.Reader.ReadAllAsync(_cts.Token))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(_callTimeout);
                Task? operation = null;
                try
                {
                    if (expression == Neutral)
                    {
                        operation = _adapter!.ResetAsync(timeout.Token);
                    }
                    else
                    {
                        operation = _adapter!.SetExpressionAsync(expression, timeout.Token);
                    }
                    await operation.WaitAsync(timeout.Token);
                    lock (_lock)
                    {
                        _status = _status with { Expression = expression };
                    }
                    if (Status.State != AvatarLinkState.Active)
                    {
                        SetStatus(AvatarLinkState.Active, "表情連携が復旧しました");
                    }
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    SetStatus(AvatarLinkState.Error,
                        $"表情の切り替えに失敗しました ({Describe(ex)})。音声・字幕は続行します");
                    if (operation is { IsCompleted: false })
                    {
                        // A non-cooperative adapter could apply a stale expression later. Do not overlap
                        // further commands with it; fallback remains neutral in the local UI.
                        lock (_lock) { _capabilities = AvatarCapabilities.None; _desired = Neutral; }
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 停止
        }
    }

    private static string Describe(Exception ex)
        => ex is OperationCanceledException ? "応答がありません" : ex.GetType().Name;

    private void SetStatus(AvatarLinkState state, string detail)
    {
        AvatarStatus status;
        lock (_lock)
        {
            if (_status.State == state && _status.Detail == detail)
            {
                return;
            }
            _status = _status with { State = state, Detail = detail };
            status = _status;
        }
        Publish(status);
    }

    private void Publish(AvatarStatus status)
    {
        try { _onStatus?.Invoke(status); }
        catch { /* 表示側の例外で音声を止めない */ }
    }

    /// <summary>neutral に戻してからワーカーとアダプタを破棄する (期限付き)。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_lock) { return new ValueTask(_disposeTask ??= DisposeCoreAsync()); }
    }

    private async Task DisposeCoreAsync()
    {
        Timer? timer;
        lock (_lock)
        {
            timer = _holdTimer;
            _holdTimer = null;
            _holdGeneration++;
        }
        timer?.Dispose();
        if (IsActiveOrRecovering())
        {
            _requests.Writer.TryWrite(Neutral);
        }
        _requests.Writer.TryComplete();
        if (_worker is not null)
        {
            try
            {
                await _worker.WaitAsync(_callTimeout + _callTimeout);
            }
            catch
            {
                // 期限内に終わらなければ打ち切る
            }
        }
        _cts.Cancel();
        if (_adapter is not null)
        {
            try
            {
                await _adapter.DisposeAsync().AsTask().WaitAsync(_callTimeout);
            }
            catch
            {
                // 破棄の失敗で停止を妨げない
            }
        }
        _cts.Dispose();
    }
}
