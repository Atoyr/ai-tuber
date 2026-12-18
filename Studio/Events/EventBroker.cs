using System.Threading.Channels;

namespace Medoz.Studio.Events;

/// <summary>
/// SSE イベントのハブ (docs/studio-architecture.md)。
/// - イベントはメモリ上のリングバッファ (最大 <see cref="Capacity"/> 件) に蓄積する
/// - 新規購読者には接続直後にリプレイしてから追記配信する (ページをリロードしてもログが消えない)
/// - 複数クライアント同時接続に対応。切断した購読者は綺麗に外れる
/// - 購読者ごとの未送信キューは上限付き (<see cref="SubscriberQueueCapacity"/>)。遅い購読者の分は
///   古いものから破棄して <see cref="DroppedCount"/> に数える (配信ループ・他の購読者を巻き込まない)
/// - 同時購読数にも上限 (<see cref="MaxSubscribers"/>) を設ける
/// リングバッファのロジック自体をユニットテスト対象にする。
/// </summary>
public sealed class EventBroker
{
    /// <summary>リングバッファの最大保持件数。</summary>
    public const int DefaultCapacity = 200;

    /// <summary>購読者1人あたりの未送信イベントの上限。</summary>
    public const int SubscriberQueueCapacity = 500;

    /// <summary>同時購読数の上限。</summary>
    public const int MaxSubscribers = 16;

    private long _dropped;
    private long _levelSequence;
    private (string Id, int Segment)? _speech;

    public void PublishLevel(float level)
    {
        long sequence;
        (string Id, int Segment)? speech;
        Subscriber[] targets;
        lock (_lock)
        {
            sequence = ++_levelSequence;
            speech = _speech;
            targets = _subscribers.ToArray();
        }
        if (targets.Length == 0) return;
        var sseEvent = new SseEvent("audio-level", System.Text.Json.JsonSerializer.Serialize(new
        {
            level, sequence, at = DateTimeOffset.UtcNow,
            utteranceId = speech?.Id, segment = speech?.Segment
        }));
        foreach (var channel in targets)
        {
            Interlocked.Exchange(ref channel.Level, sseEvent);
            channel.Ready.Writer.TryWrite(true);
        }
    }

    private readonly object _lock = new();
    private readonly Queue<SseEvent> _buffer = new();
    private readonly List<Subscriber> _subscribers = new();

    private sealed class Subscriber(Channel<SseEvent> control)
    {
        public Channel<SseEvent> Control { get; } = control;
        public Channel<bool> Ready { get; } = Channel.CreateBounded<bool>(1);
        public SseEvent? Level;
    }

    public int Capacity { get; }

    /// <summary>遅い購読者のキュー上限超過で破棄したイベントの累計。</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>現在の購読者数。</summary>
    public int SubscriberCount
    {
        get { lock (_lock) { return _subscribers.Count; } }
    }

    /// <summary>新しい購読を受け付けられるか (上限未満か)。</summary>
    public bool CanSubscribe => SubscriberCount < MaxSubscribers;

    public EventBroker(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }
        Capacity = capacity;
    }

    /// <summary>リングバッファの現在の内容 (古い順)。テスト・リプレイ用。</summary>
    public IReadOnlyList<SseEvent> Snapshot()
    {
        lock (_lock)
        {
            return _buffer.ToArray();
        }
    }

    /// <summary>イベントを発行する。バッファに積み、全購読者へ配る。</summary>
    public void Publish(SseEvent sseEvent)
    {
        ArgumentNullException.ThrowIfNull(sseEvent);
        Subscriber[] targets;
        lock (_lock)
        {
            if (sseEvent.Name == "subtitle") _speech = sseEvent.Speech;
            if (sseEvent.Name == "subtitle-end" && sseEvent.Speech == _speech) _speech = null;
            _buffer.Enqueue(sseEvent);
            while (_buffer.Count > Capacity)
            {
                _buffer.Dequeue(); // 200件を超えたら古いものから捨てる
            }
            targets = _subscribers.ToArray();
        }
        foreach (var channel in targets)
        {
            // 上限付き (DropOldest) なので TryWrite はブロックしない。溢れた分は itemDropped で数える
            channel.Control.Writer.TryWrite(sseEvent);
            channel.Ready.Writer.TryWrite(true);
        }
    }

    /// <summary>短命の音量イベントは履歴に保存せず、現在の購読者だけに送る。</summary>
    public void PublishTransient(SseEvent sseEvent)
    {
        ArgumentNullException.ThrowIfNull(sseEvent);
        Subscriber[] targets;
        lock (_lock) { targets = _subscribers.ToArray(); }
        foreach (var channel in targets)
        {
            Interlocked.Exchange(ref channel.Level, sseEvent);
            channel.Ready.Writer.TryWrite(true);
        }
    }

    /// <summary>
    /// 購読を開始する。まずバッファ内容をリプレイし、その後の新着を ct キャンセルまで流し続ける。
    /// </summary>
    /// <param name="replay">
    /// false にするとリプレイを行わず、購読開始後の新着だけを流す。
    /// 配信画面 (overlay) のように「過去ログを画面に出したくない」購読者向け。
    /// </param>
    public async IAsyncEnumerable<SseEvent> SubscribeAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct,
        bool replay = true, Func<Task>? onSubscribed = null)
    {
        var channel = Channel.CreateBounded<SseEvent>(
            new BoundedChannelOptions(SubscriberQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
            },
            _ => Interlocked.Increment(ref _dropped));
        var subscriber = new Subscriber(channel);
        SseEvent[] replayed;
        lock (_lock)
        {
            if (_subscribers.Count >= MaxSubscribers)
            {
                throw new InvalidOperationException($"SSE の同時接続数が上限 ({MaxSubscribers}) に達しています。");
            }
            replayed = replay ? _buffer.ToArray() : [];
            _subscribers.Add(subscriber);
        }

        try
        {
            if (onSubscribed is not null) await onSubscribed();
            foreach (var buffered in replayed)
            {
                yield return buffered;
            }
            while (true)
            {
                bool hasMore;
                try
                {
                    hasMore = await subscriber.Ready.Reader.ReadAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    // キャンセル (クライアント切断) は例外にせず列挙を綺麗に終える
                    hasMore = false;
                }
                if (!hasMore)
                {
                    break;
                }
                while (channel.Reader.TryRead(out var sseEvent))
                {
                    yield return sseEvent;
                }
                if (Interlocked.Exchange(ref subscriber.Level, null) is { } latest) yield return latest;
            }
        }
        finally
        {
            lock (_lock)
            {
                _subscribers.Remove(subscriber);
            }
            channel.Writer.TryComplete();
        }
    }
}
