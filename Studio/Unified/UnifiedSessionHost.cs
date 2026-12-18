using Medoz.AiTuber.Core;
using Medoz.GameCommentary;
using Medoz.Live;
using Medoz.Live.Evaluation;
using Medoz.Studio.Observability;
using Medoz.MultiLLMClient;
using Medoz.Studio.LiveHosting;
using Medoz.Studio.Sessions;
using Medoz.Studio.Settings;
using Medoz.Voicevox;

namespace Medoz.Studio.Unified;

/// <summary>GET /api/status の unified セクション。</summary>
public sealed record UnifiedStatus(
    string State,
    string? Source,
    string? Window,
    string? PersonaName,
    DateTimeOffset? StartedAt,
    AvatarStatus? Avatar,
    UnifiedSessionStats? Stats,
    bool Farm = false);

/// <summary>
/// Studio 内で統合セッション (コメント + 画面を単一の発話経路で扱う <see cref="UnifiedSession"/>) を管理する。
/// 発話資源は <see cref="SessionCoordinator"/> のリース ("unified") で配信・実況と排他する (音声が重ならない)。
/// 開始失敗時は作った資源とリースを解放し、停止は期限付き、故障後も停止・再開始できる (LiveSessionHost と同じ方針)。
/// </summary>
public sealed class UnifiedSessionHost : IAsyncDisposable
{
    /// <summary>停止 (配信メモ保存を含む) を待つ上限。</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(45);

    private readonly StudioSettingsStore _settings;
    private readonly Action<LiveEvent> _onEvent;
    private readonly SessionCoordinator _coordinator;
    private readonly SessionDependencies _dependencies;
    private readonly object _lock = new();

    private SessionLease? _lease;
    private UnifiedSession? _session;
    private ManualCommentSource? _manual;
    private IAudioSink? _sink;
    private IWindowCapture? _capture;
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private Task<UnifiedStatus>? _stopTask;
    private string? _source;
    private string? _window;
    private string? _personaName;
    private DateTimeOffset? _startedAt;
    private bool _faulted;
    private bool _farm;
    private Task? _captureDrainTask;
    private volatile SessionObservation? _observation;
    private volatile LlmUsageMeter? _usage;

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

    public UnifiedSessionHost(StudioSettingsStore settings, Action<LiveEvent> onEvent, SessionCoordinator coordinator,
                              SessionDependencies? dependencies = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _onEvent = onEvent ?? throw new ArgumentNullException(nameof(onEvent));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _dependencies = dependencies ?? new SessionDependencies();
    }

    /// <summary>実行中か (コメント注入の振り分けに使う)。</summary>
    public bool IsRunning
    {
        get { lock (_lock) { return _session is not null && _stopTask is null; } }
    }

    public UnifiedStatus Status()
    {
        lock (_lock)
        {
            string state = _stopTask is not null ? nameof(SessionState.Stopping)
                : _session?.State.ToString() ?? (_faulted ? nameof(SessionState.Faulted) : nameof(SessionState.Stopped));
            return new UnifiedStatus(state, _source, _window, _session is null ? null : _personaName, _startedAt,
                                     _session?.AvatarStatus, _session?.Stats(), _farm);
        }
    }

    /// <summary>
    /// 統合セッションを開始する。window が空ならコメントのみ (画面実況なし)。二重開始・他セッション実行中は 409、設定不備は 400。
    /// </summary>
    public UnifiedStatus Start(string? source, string? target, string? window, string? game, bool avatarEnabled,
                               Func<GameSnapshot>? farm = null)
    {
        lock (_lock)
        {
            if (_session is not null)
            {
                throw new LiveSessionHostException(409, $"統合セッションは既に {_session.State} です。先に停止してください。");
            }
            if (!string.IsNullOrWhiteSpace(window) && _captureDrainTask is { IsCompleted: false })
                throw new LiveSessionHostException(409, "前の画面取得処理が終了していません。コメントのみで開始するか、取得処理の終了を待ってください。");
            SessionLease lease = _coordinator.Acquire("unified");
            try
            {
                return StartLocked(source ?? "manual", target, window, game, avatarEnabled, lease, farm);
            }
            catch (LiveSessionHostException)
            {
                lease.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                lease.Dispose();
                throw new LiveSessionHostException(400, $"統合セッションを開始できませんでした: {ex.Message}");
            }
        }
    }

    private UnifiedStatus StartLocked(string source, string? target, string? window, string? game, bool avatarEnabled,
                                      SessionLease lease, Func<GameSnapshot>? farm)
    {
        _observation?.Dispose();
        _observation = null;
        var config = _dependencies.LoadConfig();
        var studio = _settings.Current();
        config = config with { LlmProvider = studio.LlmProvider ?? config.LlmProvider };

        bool local = farm is not null;
        if (local && (!string.IsNullOrWhiteSpace(window) || !string.IsNullOrWhiteSpace(game)))
            throw new LiveSessionHostException(400, "牧場の AI 実況と画面取得は同時に使えません。");
        LlmProviderContract contract;
        try
        {
            contract = local ? new LlmProviderContract("potofu-local", false, false, false, "25秒", "再試行なし")
                             : LlmProviderContracts.For(config.LlmProvider, config.LlmVision);
        }
        catch (ArgumentException ex)
        {
            throw new LiveSessionHostException(400, ex.Message);
        }
        if (!local && string.IsNullOrEmpty(config.LlmApiKey))
        {
            throw new LiveSessionHostException(400,
                $"環境変数 {config.LlmApiKeyEnvName} が未設定です (LLM_PROVIDER={config.LlmProvider})");
        }
        string normalizedSource = source.Trim().ToLowerInvariant();
        if (normalizedSource is not ("manual" or "twitch" or "youtube"))
        {
            throw new LiveSessionHostException(400, $"未知のコメントソースです: {source} (manual / twitch / youtube)");
        }

        void Warn(string warning) => Emit(new SessionNotice(DateTimeOffset.Now, "warn", warning));
        var resolved = StudioActivityRuntime.Load(config, studio, "live_system.md", Warn);
        var runtime = resolved.Runtime;
        config = runtime.Config;
        var effective = resolved.Effective;
        bool withScreen = !string.IsNullOrWhiteSpace(window);

        var manual = new ManualCommentSource();
        ICommentSource? commentSource = null;
        IAudioSink? sink = null;
        IWindowCapture? capture = null;
        IAvatarAdapter? adapter = null;
        AvatarSync? avatar = null;
        try
        {
            commentSource = CreateCommentSource(normalizedSource, target, config, manual);
            var client = local ? _dependencies.CreateFarmClient() : _dependencies.CreateChatClient(runtime, effective.LlmModel);
            if (local) Interlocked.Exchange(ref _usage, null)?.Dispose();
            else AttachUsage(client, config.LlmProvider, effective.LlmModel, Warn);
            var livePersona = runtime.CreatePersona(client);
            Persona? screenPersona = null;
            IScreenSource? screen = null;
            if (withScreen)
            {
                string? knowledge = !string.IsNullOrWhiteSpace(game) ? game.Trim()
                    : (string.IsNullOrEmpty(config.GameKnowledge) ? null : config.GameKnowledge);
                try
                {
                    // 同じ人格スナップショットから実況モード (game_system.md) のプロンプトを作る
                    screenPersona = new Persona(client, runtime.Package, "game_system.md", knowledge);
                }
                catch (PersonaLoadException ex)
                {
                    throw new LiveSessionHostException(400, ex.Message);
                }
                capture = _dependencies.CreateCapture(config, window!.Trim());
                screen = new WindowScreenSource(capture);
            }
            sink = _dependencies.CreateAudioSink(effective.OutputDevice);
            avatarEnabled &= !local;
            adapter = avatarEnabled ? _dependencies.CreateAvatarAdapter(config) : null;
            avatar = new AvatarSync(adapter, avatarEnabled,
                onStatus: status => Emit(new AvatarStatusChanged(DateTimeOffset.Now, status)));
            adapter = null; // AvatarSync owns the adapter even if later dependency construction fails.

            var options = new UnifiedSessionOptions
            {
                TickSec = local ? Math.Min(0.8, effective.CommentBatchSec) : effective.CommentBatchSec,
                CaptureIntervalSec = effective.CaptureIntervalSec,
                SpeakerId = effective.SpeakerId,
                StyleSpeakerId = config.SpeakerId,
                AllowedEmotions = config.AllowedEmotions,
                EmotionStyleIds = config.EmotionStyleIds,
                Paused = effective.Paused,
                SpeculativeTts = !local && config.UseStreaming && config.SpeculativeTts && contract.SupportsStreaming,
                Topics = new TopicSelectionOptions
                {
                    MaxCommentsPerTurn = local ? 1 : 5,
                    FreetalkAfterSec = effective.FreetalkAfterSec,
                    FreetalkEnabled = effective.FreetalkEnabled,
                    ScreenMinIntervalSec = effective.CaptureIntervalSec,
                },
            };
            var session = new UnifiedSession(options, commentSource, screen, livePersona, screenPersona,
                runtime.CreateFilter(), local ? null : runtime.CreateMemory(),
                local ? _dependencies.CreateFarmSynthesizer(config) : _dependencies.CreateSynthesizer(config), sink, avatar,
                contract, local ? 4 : config.HistoryTurns, config.CommentaryHistoryLimit,
                commentaryMaxTokens: config.CommentaryMaxTokens, game: farm);
            _observation = local ? null : StudioObservation.Create("unified", runtime, effective, "unified", normalizedSource, Emit,
                withScreen ? ["live_system.md", "game_system.md"] : ["live_system.md"]);
            session.EventRaised += Emit;

            var cts = new CancellationTokenSource();
            lease.Runtime = runtime;
            _lease = lease;
            _session = session;
            _farm = local;
            _manual = manual;
            _sink = sink;
            _capture = capture;
            _cts = cts;
            _source = normalizedSource;
            _window = capture?.TargetTitle;
            _personaName = runtime.Package.Manifest.Name;
            _startedAt = DateTimeOffset.Now;
            _faulted = false;
            _runTask = Task.Run(async () =>
            {
                try
                {
                    await session.RunAsync(cts.Token);
                }
                catch
                {
                    // Faulted は SessionStateChanged で通知済み
                }
            });
            return new UnifiedStatus(nameof(SessionState.Starting), _source, _window, _personaName, _startedAt,
                                     avatar.Status, null, local);
        }
        catch
        {
            try { (sink as IDisposable)?.Dispose(); } catch { }
            try { (capture as IDisposable)?.Dispose(); } catch { }
            try { avatar?.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); } catch { }
            try { adapter?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
            try { commentSource?.Dispose(); } catch { }
            manual.Dispose();
            throw;
        }
    }

    private ICommentSource CreateCommentSource(string source, string? target, AppConfig config, ManualCommentSource manual)
    {
        if (_dependencies.CreateCommentSource is { } create)
        {
            return new CompositeCommentSource(create(source, target, config), manual);
        }
        return source switch
        {
            "manual" => manual,
            "twitch" => new CompositeCommentSource(
                string.IsNullOrWhiteSpace(target)
                    ? throw new LiveSessionHostException(400, "twitch ソースには target (チャンネル名または URL) が必要です。")
                    : new TwitchCommentSource(target), manual),
            _ => new CompositeCommentSource(
                string.IsNullOrWhiteSpace(target)
                    ? throw new LiveSessionHostException(400, "youtube ソースには target (videoId または URL) が必要です。")
                    : string.IsNullOrEmpty(config.YouTubeApiKey)
                        ? throw new LiveSessionHostException(400, "環境変数 YOUTUBE_API_KEY が未設定です。")
                        : new YouTubeCommentSource(target, config.YouTubeApiKey), manual),
        };
    }

    /// <summary>停止する (配信メモ保存まで待つ)。二重停止は同じ処理を待つ。期限超過時は資源を強制解放して Faulted。</summary>
    public Task<UnifiedStatus> StopAsync(bool farmOnly = false)
    {
        lock (_lock)
        {
            if (farmOnly && !_farm) throw new LiveSessionHostException(409, "牧場の AI 実況は停止中です。");
            if (_stopTask is not null)
            {
                return _stopTask;
            }
            if (_session is null)
            {
                throw new LiveSessionHostException(409, "統合セッションは開始されていません。");
            }
            var session = _session;
            var cts = _cts!;
            var runTask = _runTask;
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

    private async Task<UnifiedStatus> StopCoreAsync(UnifiedSession session, CancellationTokenSource cts, Task? runTask)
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
                await session.DisposeAsync();
            }
            catch (Exception ex)
            {
                Emit(new SessionNotice(DateTimeOffset.Now, "error", $"コメントソース・アバター連携の破棄に失敗: {ex.Message}"));
            }
            // The session has already emitted its terminal state. Do not block Status on device disposal.
            try { (_sink as IDisposable)?.Dispose(); } catch { }
            lock (_lock)
            {
                var capture = _capture;
                // Never dispose a native capture while CaptureJpeg is still touching it.
                var previousCaptureDrain = _captureDrainTask;
                var captureDrain = session.CaptureCompletion.ContinueWith(t =>
                {
                    _ = t.Exception;
                    try { (capture as IDisposable)?.Dispose(); } catch { }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                _captureDrainTask = previousCaptureDrain is { IsCompleted: false }
                    ? Task.WhenAll(previousCaptureDrain, captureDrain) : captureDrain;
                _sink = null;
                _capture = null;
                _session = null;
                _farm = false;
                _manual = null;
                _cts = null;
                _runTask = null;
                _source = null;
                _window = null;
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
    public void InjectComment(string author, string text, bool farmOnly = false)
    {
        ManualCommentSource? manual;
        lock (_lock)
        {
            manual = _stopTask is null && (!farmOnly || _farm) ? _manual : null;
        }
        if (manual is null)
        {
            throw new LiveSessionHostException(409, "統合セッションが開始されていないため、コメントを注入できません。");
        }
        if (!manual.Enqueue(new Comment(author, text) { Source = "manual" }))
        {
            throw new LiveSessionHostException(400, "空のコメントは注入できません。");
        }
    }

    /// <summary>即時反映系の設定を反映する。</summary>
    public void ApplyImmediate(ImmediatePatch patch)
    {
        UnifiedSession? session;
        bool farm;
        lock (_lock)
        {
            session = _session;
            farm = _farm;
        }
        session?.UpdateOptions(o => o with
        {
            TickSec = patch.CommentBatchSec is { } batch ? (farm ? Math.Min(0.8, batch) : batch) : o.TickSec,
            SpeakerId = patch.SpeakerId ?? o.SpeakerId,
            Paused = patch.Paused ?? o.Paused,
            CaptureIntervalSec = patch.CaptureIntervalSec ?? o.CaptureIntervalSec,
            Topics = o.Topics with
            {
                FreetalkAfterSec = patch.FreetalkAfterSec ?? o.Topics.FreetalkAfterSec,
                FreetalkEnabled = patch.FreetalkEnabled ?? o.Topics.FreetalkEnabled,
                ScreenMinIntervalSec = patch.CaptureIntervalSec ?? o.Topics.ScreenMinIntervalSec,
            },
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
        try { _onEvent(evt); }
        catch { /* UI の障害で停止処理を壊さない */ }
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
            }
        }
        lock (_lock) { if (_stopTask is null) _observation?.Dispose(); }
    }

    /// <summary>
    /// <see cref="IWindowCapture"/> を Live の <see cref="IAsyncScreenSource"/> として使う。
    /// WGC 時は常駐セッション＋遅延 JPEG＋変化検知ゲートで静止画の無駄なエンコードと Vision 課金を抑止する。
    /// </summary>
    private sealed class WindowScreenSource(IWindowCapture capture) : IAsyncScreenSource
    {
        private readonly ScreenChangeGate _gate = new();
        public string Name => capture.TargetTitle;
        public byte[] CaptureJpeg() => capture.CaptureJpeg();

        public async Task<byte[]?> CaptureChangedJpegAsync(CancellationToken ct)
        {
            if (capture is WgcWindowCapture wgc)
            {
                var raw = await wgc.SampleRawFrameAsync(ct).ConfigureAwait(false);
                return _gate.ShouldEmit(raw) ? raw.EncodeJpeg() : null;
            }
            byte[] jpeg = await Task.Run(capture.CaptureJpeg, ct).ConfigureAwait(false);
            return _gate.ShouldEmitJpeg(jpeg) ? jpeg : null;
        }
    }
}
