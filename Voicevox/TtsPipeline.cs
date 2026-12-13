using System.Threading.Channels;

namespace Medoz.Voicevox;

/// <summary>合成対象の1文。<see cref="StyleId"/> は感情タグから解決した VOICEVOX スタイルID。</summary>
public readonly record struct SpeechSegment(string Text, int StyleId);

/// <summary>文 → wav バイト列 の合成抽象 (VOICEVOX 実装をフェイクに差し替え可能にする)。</summary>
public interface ISynthesizer
{
    Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default);
}

/// <summary>wav バイト列 → 再生 の抽象 (AudioPlayer 実装をフェイクに差し替え可能にする)。</summary>
public interface IAudioSink
{
    Task PlayAsync(byte[] wav, CancellationToken ct = default);
}

/// <summary>
/// 再生開始を通知できる <see cref="IAudioSink"/>。<paramref name="onStarted"/> は実際に出力デバイスで
/// 再生を開始した直後に1回だけ呼ぶ (デバイス初期化に失敗した場合は呼ばない)。
/// 字幕・表情は「実際に再生が始まった単位」だけに同期させるために使う (TODO.md 第3段階)。
/// </summary>
public interface IPlaybackStartAwareSink : IAudioSink
{
    Task PlayAsync(byte[] wav, Action onStarted, CancellationToken ct = default);
}

/// <summary>1セグメントの再生状態。</summary>
public enum PlaybackPhase
{
    /// <summary>出力デバイスで再生を開始した。</summary>
    Started,

    /// <summary>最後まで再生した。</summary>
    Completed,

    /// <summary>停止・期限切れで再生途中に中断した。</summary>
    Cancelled,

    /// <summary>再生 (デバイス) が失敗した。Started が来ていない場合もある。</summary>
    Failed,
}

/// <summary>
/// 再生状態の通知。<see cref="Index"/> は <see cref="TtsPipeline.RunAsync(IAsyncEnumerable{SpeechSegment}, Action{SegmentPlayback}?, CancellationToken)"/>
/// に渡したセグメントの 0 始まりの順番。
/// </summary>
public readonly record struct SegmentPlayback(int Index, SpeechSegment Segment, PlaybackPhase Phase, Exception? Error = null);

/// <summary>
/// 2キュー式 TTS パイプライン (Phase H)。
/// 「合成キュー(文→wav)」と「再生キュー(wav→再生)」を <see cref="Channel"/> で分離し、
/// 合成と再生を並行化する。合成は逐次・再生も逐次だが、ある文を再生している間に
/// 次の文の合成を進められるため、文単位ストリーミングと組み合わせて発話遅延を減らせる。
/// 入力順 = 再生順 を保証する。Live / GameCommentary から共用する。
/// </summary>
public sealed class TtsPipeline
{
    private readonly ISynthesizer _synthesizer;
    private readonly IAudioSink _sink;
    private readonly int _capacity;

    /// <param name="capacity">合成済み wav を再生前にバッファできる最大数 (先読み合成の深さ)。</param>
    public TtsPipeline(ISynthesizer synthesizer, IAudioSink sink, int capacity = 4)
    {
        _synthesizer = synthesizer ?? throw new ArgumentNullException(nameof(synthesizer));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _capacity = capacity < 1 ? 1 : capacity;
    }

    /// <summary>
    /// セグメント列を合成しながら順次再生する。全再生の完了まで待機する。
    /// segments の列挙中に例外が出た場合 (フィルタ違反の中断など) は、
    /// 再生キューをその例外で打ち切り、例外を伝播する。
    /// ct のキャンセルで合成・再生の両方を停止する。
    /// </summary>
    public Task RunAsync(IAsyncEnumerable<SpeechSegment> segments, CancellationToken ct = default)
        => RunAsync(segments, observer: null, ct);

    /// <summary>
    /// <see cref="RunAsync(IAsyncEnumerable{SpeechSegment}, CancellationToken)"/> に加え、セグメントごとの
    /// 再生開始・完了・中断・失敗を <paramref name="observer"/> に通知する。
    /// 開始通知はシンクが <see cref="IPlaybackStartAwareSink"/> なら実際の再生開始時、そうでなければ再生呼び出しの直前。
    /// 合成に失敗したセグメントは再生されないため通知しない。observer の例外は無視する (再生を止めない)。
    /// </summary>
    public async Task RunAsync(IAsyncEnumerable<SpeechSegment> segments, Action<SegmentPlayback>? observer,
                               CancellationToken ct = default)
    {
        var channel = Channel.CreateBounded<(int Index, SpeechSegment Segment, byte[] Wav)>(new BoundedChannelOptions(_capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });

        // 再生タスクが失敗したら合成側 (WriteAsync) がブロックし続けないよう、リンクしたトークンで停止させる。
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        Task playTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var item in channel.Reader.ReadAllAsync(linkedCts.Token))
                {
                    await PlayOneAsync(item.Index, item.Segment, item.Wav, observer, linkedCts.Token);
                }
            }
            catch
            {
                linkedCts.Cancel(); // 再生失敗 → 合成側も止める
                throw;
            }
        }, CancellationToken.None);

        try
        {
            int index = 0;
            await foreach (SpeechSegment segment in segments.WithCancellation(linkedCts.Token))
            {
                byte[] wav = await _synthesizer.SynthesizeAsync(segment, linkedCts.Token).WaitAsync(linkedCts.Token);
                await channel.Writer.WriteAsync((index++, segment, wav), linkedCts.Token);
            }
            channel.Writer.TryComplete();
        }
        catch (Exception ex)
        {
            // 合成 or セグメント供給側の例外で再生キューを打ち切る (既に積んだ分の再生も止める)。
            linkedCts.Cancel();
            channel.Writer.TryComplete(ex);
            try
            {
                await playTask;
            }
            catch (Exception playback) when (ex is not OperationCanceledException ||
                playback is OperationCanceledException || ct.IsCancellationRequested)
            {
                // 供給失敗と利用者停止はそのまま返す。再生障害で供給が中止された場合は再生側を伝播する。
            }
            throw;
        }

        await playTask;
    }

    private async Task PlayOneAsync(int index, SpeechSegment segment, byte[] wav,
                                    Action<SegmentPlayback>? observer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (observer is null)
        {
            await _sink.PlayAsync(wav, ct);
            return;
        }
        bool started = false;
        void OnStarted()
        {
            if (started)
            {
                return;
            }
            started = true;
            Notify(observer, new SegmentPlayback(index, segment, PlaybackPhase.Started));
        }
        try
        {
            if (_sink is IPlaybackStartAwareSink aware)
            {
                await aware.PlayAsync(wav, OnStarted, ct);
            }
            else
            {
                OnStarted();
                await _sink.PlayAsync(wav, ct);
            }
        }
        catch (OperationCanceledException ex)
        {
            Notify(observer, new SegmentPlayback(index, segment, PlaybackPhase.Cancelled, ex));
            throw;
        }
        catch (Exception ex)
        {
            Notify(observer, new SegmentPlayback(index, segment, PlaybackPhase.Failed, ex));
            throw;
        }
        Notify(observer, new SegmentPlayback(index, segment, PlaybackPhase.Completed));
    }

    private static void Notify(Action<SegmentPlayback> observer, SegmentPlayback playback)
    {
        try
        {
            observer(playback);
        }
        catch
        {
            // 字幕・表情側の失敗で音声を止めない
        }
    }
}

/// <summary>VOICEVOX 合成の <see cref="ISynthesizer"/> 実装。スタイルIDは各セグメントに従う。</summary>
public sealed class VoicevoxSynthesizer : ISynthesizer
{
    private readonly VoicevoxClient _client;

    public VoicevoxSynthesizer(VoicevoxClient client)
        => _client = client ?? throw new ArgumentNullException(nameof(client));

    public Task<byte[]> SynthesizeAsync(SpeechSegment segment, CancellationToken ct = default)
        => _client.SynthesizeAsync(segment.Text, segment.StyleId, ct);
}

/// <summary><see cref="AudioPlayer"/> を <see cref="IAudioSink"/> として使うアダプタ。</summary>
public sealed class AudioPlayerSink : IPlaybackStartAwareSink
{
    private readonly AudioPlayer _player;

    public AudioPlayerSink(AudioPlayer player)
        => _player = player ?? throw new ArgumentNullException(nameof(player));

    public Task PlayAsync(byte[] wav, CancellationToken ct = default)
        => _player.PlayWavAsync(wav, ct);

    public Task PlayAsync(byte[] wav, Action onStarted, CancellationToken ct = default)
        => _player.PlayWavAsync(wav, onStarted, ct);
}
