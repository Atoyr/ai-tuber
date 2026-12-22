using Medoz.AiTuber.Core;
using Medoz.Live;
using Medoz.Live.Evaluation;
using Medoz.Studio.Observability;
using Medoz.MultiLLMClient;
using Medoz.Studio.Sessions;
using Medoz.Studio.Settings;
using Medoz.Voicevox;

namespace Medoz.Studio.LiveHosting;

/// <summary>start 失敗など、HTTP でそのままメッセージを返すべきエラー。</summary>
public sealed class LiveSessionHostException : Exception
{
    /// <summary>HTTP ステータスコード (400: 設定不備、409: 状態競合)。</summary>
    public int StatusCode { get; }

    public LiveSessionHostException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }
}

/// <summary>GET /api/status の live セクションに使う情報。</summary>
public sealed record LiveStatus(string State, string? Source, string? PersonaName, DateTimeOffset? StartedAt,
                                string? SpeechMode = null, long DroppedComments = 0);

/// <summary>
/// Studio 内で配信セッション (LiveSession) を管理するサービス (docs/studio-architecture.md)。
/// - start: 実効設定 → PersonaPackage / LLM / VOICEVOX / AudioPlayer を構築し、
///   「選択ソース + ManualCommentSource」の合成でバックグラウンド実行
/// - stop: キャンセル → RunAsync 完了待ち (配信メモ保存まで) → 後始末
/// - comment: ManualCommentSource へ注入
/// - 即時反映系の設定変更は LiveSession.UpdateOptions へ
/// 起動失敗 (ペルソナ不足・APIキー未設定・デバイス無し等) は例外メッセージをそのまま返す (fail fast の UX)。
/// </summary>
public sealed class LiveSessionHost : IAsyncDisposable
{
    /// <summary>停止 (配信メモ保存を含む) を待つ上限。超えたら Stopping を返し、終了後に資源を解放する。</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(45);

    private readonly StudioSettingsStore _settings;
    private readonly Action<LiveEvent> _onLiveEvent;
    private readonly SessionCoordinator _coordinator;
    private readonly object _lock = new();
    private SessionLease? _lease;
    private Task<LiveStatus>? _stopTask;

    private LiveSession? _session;
    private ManualCommentSource? _manualSource;
    private IAudioSink? _audioSink;
    private readonly SessionDependencies _dependencies;
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private string? _source;
    private DateTimeOffset? _startedAt;
    private bool _faulted;

    // 最後にロードできたペルソナ名 (セッション停止中も /api/status で表示する)
    private string? _personaName;

    // 直近のセッションの観測 (停止後も最後の値を表示する。次の開始で置き換える)
    private volatile SessionObservation? _observation;
    private volatile LlmUsageMeter? _usage;
    private volatile string? _speechMode;

    /// <summary>再生開始同期の字幕 (subtitle / subtitle-end) を発行する安全発話モードで稼働中か。</summary>
    public bool IsSyncedSpeech => _speechMode == "safe";

    /// <summary>直近 (実行中または最後) のセッションのトークン使用量 (プロバイダ報告値)。未開始なら null。</summary>
    public LlmUsageTotals? LlmUsage => _usage?.Snapshot();

    private void AttachUsage(IChatClient client, string provider, string model, Action<string> notify)
    {
        // 運用者が設定した単価・上限 (LLM_PRICE_* / LLM_BUDGET_*) があれば推定料金と上限アラートを付ける。
        // アラートはログに出すだけで、配信・実況は止めない (docs/llm-budget.md)。設定誤りは開始時エラー。
        LlmBudgetSettings budget;
        try { budget = LlmBudgetSettings.FromEnvironment(provider, model); }
        catch (ArgumentException ex) { throw new LiveSessionHostException(400, $"LLM の単価・予算設定が不正です: {ex.Message}"); }
        var meter = LlmUsageMeter.Attach(client, budget);
        meter.BudgetAlert += alert => notify(alert.Describe());
        var previous = Interlocked.Exchange(ref _usage, meter);
        previous?.Dispose();
    }


    /// <summary>直近 (実行中または最後) のセッションの観測。</summary>
    public SessionObservation? Observation => _observation;

    public LiveSessionHost(StudioSettingsStore settings, Action<LiveEvent> onLiveEvent, SessionCoordinator coordinator,
                           SessionDependencies? dependencies = null)
    {
        _dependencies = dependencies ?? new SessionDependencies();
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _onLiveEvent = onLiveEvent ?? throw new ArgumentNullException(nameof(onLiveEvent));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    }

    /// <summary>現在の実効設定 (エンジンデフォルト &lt; persona.json &lt; 環境変数 &lt; studio.json)。</summary>
    public EffectiveSettings EffectiveSettings()
    {
        var config = _dependencies.LoadConfig();
        var studio = _settings.Current();
        var merged = SettingsMerger.Merge(config, studio);
        // PersonaDir は studio.json が勝つので、その値でペルソナを適用し直す
        try
        {
            var package = PersonaPackage.Load(merged.PersonaDir, onWarning: _ => { });
            lock (_lock)
            {
                if (_session is null) { _personaName = package.Manifest.Name; }
            }
            config = (config with { PersonaDir = merged.PersonaDir }).ApplyPersona(package.Manifest);
            merged = SettingsMerger.Merge(config, studio);
        }
        catch (PersonaLoadException)
        {
            // ペルソナがロードできなくても設定表示は返す (persona 由来の項目はエンジンデフォルト)
        }
        return merged;
    }

    /// <summary>現在のセッション状態。</summary>
    public LiveStatus Status()
    {
        lock (_lock)
        {
            string state = _stopTask is not null ? nameof(SessionState.Stopping)
                : _session?.State.ToString() ?? (_faulted ? nameof(SessionState.Faulted) : nameof(SessionState.Stopped));
            return new LiveStatus(state, _source, PersonaNameOrNull(), _startedAt,
                                  _session?.SpeechMode, _session?.DroppedComments ?? 0);
        }
    }

    private string? PersonaNameOrNull()
    {
        if (_session is not null)
        {
            return _personaName;
        }
        // 停止中は次回の選択を表示する。実行中の人格名は開始時のスナップショット。
        try
        {
            var merged = SettingsMerger.Merge(_dependencies.LoadConfig(), _settings.Current());
            _personaName = PersonaPackage.Load(merged.PersonaDir, onWarning: _ => { }).Manifest.Name;
        }
        catch (PersonaLoadException)
        {
            return null;
        }
        return _personaName;
    }

    /// <summary>配信セッションを開始する。二重 start は 409。設定不備は 400。</summary>
    public LiveStatus Start(string source, string? target)
    {
        lock (_lock)
        {
            if (_session is not null)
            {
                throw new LiveSessionHostException(409,
                    $"配信セッションは既に {_session.State} です。先に停止してください。");
            }

            // 発話資源のリースを原子的に取る (実況・他プロセスと排他)。以降の失敗では必ず解放する
            SessionLease lease = _coordinator.Acquire("live");
            try
            {
                return StartLocked(source, target, lease);
            }
            catch (LiveSessionHostException)
            {
                lease.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                lease.Dispose();
                throw new LiveSessionHostException(400, $"配信セッションを開始できませんでした: {ex.Message}");
            }
        }
    }

    // _lock 保持中に呼ぶ。失敗時に自分で作った資源は解放してから例外を投げる (リースは呼び出し側が解放)
    private LiveStatus StartLocked(string source, string? target, SessionLease lease)
    {
        {

            _observation?.Dispose();
            _observation = null;

            // --- 実効設定の解決 (デフォルト < persona.json < 環境変数 < studio.json) ---
            var config = _dependencies.LoadConfig();
            var studio = _settings.Current();
            config = config with { LlmProvider = studio.LlmProvider ?? config.LlmProvider };

            if (!new[] { "claude", "gemini", "openai" }.Contains(config.LlmProvider.ToLowerInvariant()))
            {
                throw new LiveSessionHostException(400,
                    $"未知の LLM プロバイダです: {config.LlmProvider} (claude / gemini / openai)");
            }
            if (string.IsNullOrEmpty(config.LlmApiKey))
            {
                throw new LiveSessionHostException(400,
                    $"環境変数 {config.LlmApiKeyEnvName} が未設定です (LLM_PROVIDER={config.LlmProvider})");
            }

            // --- ペルソナ (fail fast。不足ファイル名を含むメッセージをそのまま返す) ---
            var resolved = StudioActivityRuntime.Load(config, studio, "live_system.md",
                warning => Emit(new SessionNotice(DateTimeOffset.Now, "warn", warning)));
            var runtime = resolved.Runtime;
            config = runtime.Config;
            var personaPackage = runtime.Package;
            _personaName = personaPackage.Manifest.Name;
            var effective = resolved.Effective;

            // --- コメントソース: 選択ソース + ManualCommentSource の合成 (manual は Manual のみ) ---
            var manualSource = new ManualCommentSource();
            ICommentSource? commentSource = null;
            IAudioSink? audioSink = null;
            try
            {
                commentSource = _dependencies.CreateCommentSource is { } createSource
                    ? new CompositeCommentSource(createSource(source, target, config), manualSource)
                    : source.ToLowerInvariant() switch
                    {
                        "manual" => manualSource,
                        "twitch" => new CompositeCommentSource(CreateTwitchSource(target), manualSource),
                        "youtube" => new CompositeCommentSource(CreateYouTubeSource(target, config), manualSource),
                        _ => throw new LiveSessionHostException(400,
                            $"未知のコメントソースです: {source} (manual / twitch / youtube)"),
                    };
                var chatClient = _dependencies.CreateChatClient(runtime, effective.LlmModel);
                AttachUsage(chatClient, config.LlmProvider, effective.LlmModel, text => Emit(new SessionNotice(DateTimeOffset.Now, "warn", text)));
                var persona = runtime.CreatePersona(chatClient);
                var filter = runtime.CreateFilter();
                var memory = runtime.CreateMemory();
                var synthesizer = _dependencies.CreateSynthesizer(config);
                audioSink = _dependencies.CreateAudioSink(effective.OutputDevice);

                var options = new LiveSessionOptions
                {
                    CommentBatchSec = effective.CommentBatchSec,
                    FreetalkAfterSec = effective.FreetalkAfterSec,
                    FreetalkEnabled = effective.FreetalkEnabled,
                    SpeakerId = effective.SpeakerId,
                    StyleSpeakerId = config.SpeakerId,
                    AllowedEmotions = config.AllowedEmotions,
                    EmotionStyleIds = config.EmotionStyleIds,
                    Paused = effective.Paused,
                };

                var session = new LiveSession(
                    options, commentSource, persona, filter, memory, synthesizer, audioSink,
                    config.HistoryTurns, config.UseStreaming, config.LowLatencySpeech,
                    speculativeTts: config.SpeculativeTts);
                _observation = StudioObservation.Create("live", runtime, effective, session.SpeechMode,
                    source.ToLowerInvariant(), Emit, "live_system.md");
                session.EventRaised += Emit;
                lease.Runtime = runtime;
                _lease = lease;

                var cts = new CancellationTokenSource();
                _speechMode = session.SpeechMode;
                _session = session;
                _manualSource = manualSource;
                _audioSink = audioSink;
                _cts = cts;
                _source = source.ToLowerInvariant();
                _startedAt = DateTimeOffset.Now;
                _faulted = false;

                // バックグラウンドで配信ループを実行。致命例外は Faulted 表示に使う (握って再スローしない)
                _runTask = Task.Run(async () =>
                {
                    try
                    {
                        await session.RunAsync(cts.Token);
                    }
                    catch
                    {
                        // LiveSession が Faulted へ遷移済み。SessionStateChanged が SSE で通知される
                    }
                });

                return new LiveStatus(nameof(SessionState.Starting), _source, _personaName, _startedAt);
            }
            catch
            {
                try { (audioSink as IDisposable)?.Dispose(); }
                finally
                {
                    try { commentSource?.Dispose(); }
                    finally { manualSource.Dispose(); }
                }
                throw;
            }
        }
    }

    private static ICommentSource CreateTwitchSource(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            throw new LiveSessionHostException(400, "twitch ソースには target (チャンネル名または twitch.tv の URL) が必要です。");
        }
        return new TwitchCommentSource(target);
    }

    private static ICommentSource CreateYouTubeSource(string? target, AppConfig config)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            throw new LiveSessionHostException(400, "youtube ソースには target (videoId または URL) が必要です。");
        }
        if (string.IsNullOrEmpty(config.YouTubeApiKey))
        {
            throw new LiveSessionHostException(400, "環境変数 YOUTUBE_API_KEY が未設定です (YouTube Data API v3 のキーが必要です)。");
        }
        return new YouTubeCommentSource(target, config.YouTubeApiKey);
    }

    /// <summary>
    /// 配信セッションを停止する (配信メモ保存まで待つ)。停止処理中の二重 stop は同じ終了処理を待つ。
    /// 停止が <see cref="StopTimeout"/> を超えたら Stopping を返し、終了後に資源を解放する。
    /// </summary>
    public Task<LiveStatus> StopAsync()
    {
        lock (_lock)
        {
            if (_stopTask is not null)
            {
                return _stopTask;
            }
            if (_session is null)
            {
                throw new LiveSessionHostException(409, "配信セッションは開始されていません。");
            }
            LiveSession session = _session;
            CancellationTokenSource cts = _cts!;
            Task? runTask = _runTask;
            // ロック外で実行する (キャンセルの継続がこのスレッドで走ってもロック順序が崩れないように)
            var cleanup = Task.Run(() => StopCoreAsync(session, cts, runTask));
            _stopTask = StopResponse.WaitAsync(cleanup, _dependencies.StopResponseTimeout ?? StopTimeout, () =>
            {
                Emit(new SessionNotice(DateTimeOffset.Now, "error",
                    "停止処理が続いています。終了まで再開できません。応答が戻らない場合は Studio を再起動してください。"));
                return Status();
            });
            return _stopTask;
        }
    }

    private async Task<LiveStatus> StopCoreAsync(LiveSession session, CancellationTokenSource cts, Task? runTask)
    {
        try
        {
            try { cts.Cancel(); }
            finally { if (runTask is not null) await runTask; }
        }
        finally
        {
            bool faulted = session.State == SessionState.Faulted;
            session.EventRaised -= Emit;
            try
            {
                await session.DisposeAsync(); // コメントソース (Manual 含む) はここで破棄される
            }
            catch (Exception ex)
            {
                Emit(new SessionNotice(DateTimeOffset.Now, "error", $"コメントソースの破棄に失敗: {ex.Message}"));
            }
            // Dispose can wait for a device. Status must remain available during cleanup.
            try { (_audioSink as IDisposable)?.Dispose(); }
            catch (Exception) { /* Release the lease even if device cleanup fails. */ }
            lock (_lock)
            {
                _audioSink = null;
                _session = null;
                _manualSource = null;
                _cts = null;
                _runTask = null;
                _source = null;
                _startedAt = null;
                _faulted = faulted;
                cts.Dispose();
                _observation?.Dispose();
                _lease?.Dispose();
                _lease = null;
                _stopTask = null;
            }
            // StudioStateNotifier reads Status() in the callback. Notify after releasing the lease.
            Notify(new SessionStateChanged(DateTimeOffset.Now, faulted ? SessionState.Faulted : SessionState.Stopped));
        }
        return Status();
    }

    /// <summary>UI からのテストコメント注入。</summary>
    public void InjectComment(string author, string text)
    {
        ManualCommentSource? manual;
        lock (_lock)
        {
            manual = _stopTask is null ? _manualSource : null;
        }
        if (manual is null)
        {
            throw new LiveSessionHostException(409, "配信セッションが開始されていないため、コメントを注入できません。");
        }
        if (!manual.Enqueue(new Comment(author, text)))
        {
            throw new LiveSessionHostException(400, "空のコメントは注入できません。");
        }
    }

    /// <summary>実行中セッションがあれば即時反映系の設定を反映する (無ければ何もしない)。</summary>
    public void ApplyImmediate(ImmediatePatch patch)
    {
        LiveSession? session;
        lock (_lock)
        {
            session = _session;
        }
        session?.UpdateOptions(options =>
        {
            if (patch.CommentBatchSec is double batch) { options.CommentBatchSec = batch; }
            if (patch.FreetalkAfterSec is double freetalk) { options.FreetalkAfterSec = freetalk; }
            if (patch.FreetalkEnabled is bool enabled) { options.FreetalkEnabled = enabled; }
            if (patch.SpeakerId is int speakerId) { options.SpeakerId = speakerId; }
            if (patch.Paused is bool paused) { options.Paused = paused; }
        });
    }

    private void Emit(LiveEvent evt)
    {
        _observation?.Observe(evt); // 例外を投げない
        if (evt is SessionStateChanged { State: SessionState.Stopped or SessionState.Faulted })
        {
            lock (_lock) { if (_stopTask is not null) return; }
        }
        Notify(evt);
    }

    private void Notify(LiveEvent evt)
    {
        try { _onLiveEvent(evt); }
        catch { /* UI の障害で資源の所有権や停止処理を壊さない。 */ }
    }

    public async ValueTask DisposeAsync()
    {
        bool running;
        lock (_lock)
        {
            running = _session is not null;
        }
        if (running)
        {
            try
            {
                await StopAsync();
            }
            catch (LiveSessionHostException)
            {
                // 停止済みなら何もしない
            }
        }
        lock (_lock) { if (_stopTask is null) _observation?.Dispose(); }
    }
}
