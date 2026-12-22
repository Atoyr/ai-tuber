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

namespace Medoz.Studio.Commentary;

/// <summary>UI・ログへ流すゲーム実況イベント (LiveEvent と同じ方針の UI 非依存 record)。</summary>
public abstract record CommentaryEvent(DateTimeOffset At);

/// <summary>実況が生成・発話された。</summary>
public sealed record CommentarySpoken(DateTimeOffset At, string Text) : CommentaryEvent(At);

/// <summary>CommentaryLoop の診断ログ ([error] / [skip])。</summary>
public sealed record CommentaryLogMessage(DateTimeOffset At, string Level, string Message) : CommentaryEvent(At);

/// <summary>実況セッションの状態が変わった (Stopped / Running / Faulted)。</summary>
public sealed record CommentaryStateChanged(DateTimeOffset At, string State) : CommentaryEvent(At);

/// <summary>GET /api/status の commentary セクションに使う情報。</summary>
public sealed record CommentaryStatus(string State, string? Window, DateTimeOffset? StartedAt);

/// <summary>
/// Studio 内でゲーム実況セッション (GameCommentary の CommentaryLoop) を管理するサービス。
/// - start: 実効設定 → PersonaPackage (game_system.md) / LLM / WindowCapture / VOICEVOX を構築し、
///   キャプチャ→Vision実況→発話ループをバックグラウンド実行。間隔は UI 設定
///   (captureIntervalSec / commentaryTimingMode / commentaryAfterSpeechSec) を毎回読み直して即時反映
/// - stop: キャンセル → ループ完了待ち → 後始末
/// 起動失敗 (ウィンドウ未発見・APIキー未設定・デバイス無し等) は例外メッセージをそのまま返す
/// (LiveSessionHost と同じ fail fast の UX。ウィンドウ未発見時は候補一覧がメッセージに含まれる)。
/// </summary>
public sealed class CommentarySessionHost : IAsyncDisposable
{
    /// <summary>停止を待つ上限。超えたら Stopping を返し、終了後に資源を解放する。</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);

    private readonly StudioSettingsStore _settings;
    private readonly Action<CommentaryEvent> _onEvent;
    private readonly SessionCoordinator _coordinator;
    private readonly object _lock = new();
    private volatile LlmUsageMeter? _usage;
    private volatile SessionObservation? _observation;
    private CommentaryObservationAdapter? _observer;

    /// <summary>直近 (実行中または最後) の実況セッションの観測 (再生開始までの遅延・沈黙・結果)。</summary>
    public SessionObservation? Observation => _observation;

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

    private SessionLease? _lease;
    private Task<CommentaryStatus>? _stopTask;

    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private ISpeaker? _speaker;
    private readonly SessionDependencies _dependencies;
    private IWindowCapture? _capture;
    private string? _window;
    private DateTimeOffset? _startedAt;
    private bool _faulted;

    public CommentarySessionHost(StudioSettingsStore settings, Action<CommentaryEvent> onEvent,
                                 SessionCoordinator coordinator,
                                 SessionDependencies? dependencies = null)
    {
        _dependencies = dependencies ?? new SessionDependencies();
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _onEvent = onEvent ?? throw new ArgumentNullException(nameof(onEvent));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
    }

    /// <summary>現在の実況セッション状態。</summary>
    public CommentaryStatus Status()
    {
        lock (_lock)
        {
            // ループが致命エラーで終わった後は (stop されるまで) Faulted と表示する
            string state = _stopTask is not null ? "Stopping"
                : _runTask is not null ? (_faulted || _runTask.IsCompleted ? "Faulted" : "Running")
                : (_faulted ? "Faulted" : "Stopped");
            return new CommentaryStatus(state, _window, _startedAt);
        }
    }

    /// <summary>
    /// 実況セッションを開始する。二重 start は 409。設定不備は 400。
    /// game を指定するとペルソナの knowledge/&lt;game&gt;.md をシステムプロンプトに結合する
    /// (無い知識名なら利用可能一覧付きの 400。未指定なら環境変数 GAME_KNOWLEDGE → 知識なし)。
    /// </summary>
    public CommentaryStatus Start(string? windowTitle, string? game = null)
    {
        lock (_lock)
        {
            if (_runTask is not null)
            {
                throw new LiveSessionHostException(409,
                    $"ゲーム実況は既に {Status().State} です (対象: {_window})。先に停止してください。");
            }

            // 発話資源のリースを原子的に取る (配信セッション・他プロセスと排他)。失敗時は必ず解放する
            SessionLease lease = _coordinator.Acquire("commentary");
            try
            {
                return StartLocked(windowTitle, game, lease);
            }
            catch (LiveSessionHostException)
            {
                lease.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                lease.Dispose();
                throw new LiveSessionHostException(400, $"ゲーム実況を開始できませんでした: {ex.Message}");
            }
        }
    }

    // _lock 保持中に呼ぶ。失敗時に自分で作った資源は解放してから例外を投げる (リースは呼び出し側が解放)
    private CommentaryStatus StartLocked(string? windowTitle, string? game, SessionLease lease)
    {
        {

            // --- 実効設定の解決 (デフォルト < persona.json < 環境変数 < studio.json。Live と同じ) ---
            var config = _dependencies.LoadConfig();
            var studio = _settings.Current();
            config = config with { LlmProvider = studio.LlmProvider ?? config.LlmProvider };

            var localVision = _dependencies.CreateLocalVisionClient;
            if (localVision is null && !new[] { "claude", "gemini", "openai" }.Contains(config.LlmProvider.ToLowerInvariant()))
            {
                throw new LiveSessionHostException(400,
                    $"未知の LLM プロバイダです: {config.LlmProvider} (claude / gemini / openai)");
            }
            if (localVision is null && string.IsNullOrEmpty(config.LlmApiKey))
            {
                throw new LiveSessionHostException(400,
                    $"環境変数 {config.LlmApiKeyEnvName} が未設定です (LLM_PROVIDER={config.LlmProvider})");
            }

            // ウィンドウ: リクエスト → 環境変数 WINDOW_TITLE_FRAGMENT の順 (CLI の解決順と同じ)
            string window = !string.IsNullOrWhiteSpace(windowTitle) ? windowTitle.Trim() : config.GameWindowTitle;
            if (string.IsNullOrEmpty(window))
            {
                throw new LiveSessionHostException(400,
                    "window (対象ウィンドウタイトルの一部) を指定してください。候補は GET /api/windows で取得できます。");
            }

            // --- ペルソナ (実況モードは game_system.md。不足ファイル名を含むメッセージをそのまま返す) ---
            var resolved = StudioActivityRuntime.Load(config, studio, "game_system.md",
                warning => Emit(new CommentaryLogMessage(DateTimeOffset.Now, "warn", warning)));
            var runtime = resolved.Runtime;
            config = runtime.Config;
            var effective = resolved.Effective;
            IChatClient chatClient;
            if (localVision is not null)
            {
                // Never fall back to a saved cloud provider when the local server is unavailable.
                chatClient = localVision();
                effective = effective with { LlmProvider = "local", LlmModel = LocalVisionClient.Model };
                AttachUsage(chatClient, "local", LocalVisionClient.Model, text => Emit(new CommentaryLogMessage(DateTimeOffset.Now, "warn", text)));
            }
            else
            {
                chatClient = _dependencies.CreateChatClient(runtime, effective.LlmModel);
                AttachUsage(chatClient, config.LlmProvider, effective.LlmModel, text => Emit(new CommentaryLogMessage(DateTimeOffset.Now, "warn", text)));
            }

            // ゲーム知識: リクエスト → 環境変数 GAME_KNOWLEDGE の順 (CLI の --game と同じ解決順)
            string? knowledge = !string.IsNullOrWhiteSpace(game) ? game.Trim()
                : (string.IsNullOrEmpty(config.GameKnowledge) ? null : config.GameKnowledge);
            Persona persona;
            try
            {
                persona = runtime.CreatePersona(chatClient, knowledge);
            }
            catch (PersonaLoadException ex)
            {
                throw new LiveSessionHostException(400, ex.Message);
            }

            IWindowCapture? capture = null;
            ISpeaker? speaker = null;
            try
            {
                bool temporal = localVision is not null && chatClient is IImageSequenceClient;
                // 3枚の合計画素数を従来の1枚程度に抑える。OBS のゲーム映像は別系統。
                var captureConfig = temporal ? config with { MaxImageWidth = Math.Min(config.MaxImageWidth, 448) } : config;
                capture = _dependencies.CreateCapture(captureConfig, window);
                var filter = runtime.CreateFilter();
                speaker = _dependencies.CreateSpeaker(config, effective.OutputDevice, effective.SpeakerId);

                // 観測 (統合セッションと同じ記録形式。ファイル保存は SESSION_RECORD=1 のときだけ)
                var observation = StudioObservation.Create("commentary", runtime, effective, "commentary", "screen",
                    e => { if (e is SessionNotice n) Emit(new CommentaryLogMessage(n.At, n.Level, n.Message)); },
                    "game_system.md");
                var observer = new CommentaryObservationAdapter(observation);
                if (speaker is not IPlaybackAwareSpeaker)
                {
                    Emit(new CommentaryLogMessage(DateTimeOffset.Now, "warn",
                        "発話先が再生開始を通知しないため、再生開始までの遅延は計測できません (結果は unobserved と記録)"));
                }

                var loop = new CommentaryLoop(
                    capture, persona, filter, speaker,
                    config.CommentaryHistoryLimit, runtime.Package.Manifest.Name,
                    log: message => Emit(new CommentaryLogMessage(
                        DateTimeOffset.Now,
                        message.StartsWith("[error]", StringComparison.Ordinal) ? "error" : "info",
                        message)),
                    maxTokens: config.CommentaryMaxTokens,
                    // 発話テキストは SSE へ (発話開始時点で会話ログに出る)。既定の Console.WriteLine のままだと
                    // Studio のコンソールをクリックしてテキスト選択に入った瞬間ループが凍結し発話が止まる
                    onSpeaking: text => Emit(new CommentarySpoken(DateTimeOffset.Now, text)),
                    observer: observer);

                var cts = new CancellationTokenSource();
                lease.Runtime = runtime;
                _lease = lease;
                _cts = cts;
                _speaker = speaker;
                _capture = capture;
                _window = capture.TargetTitle;
                _startedAt = DateTimeOffset.Now;
                _faulted = false;
                var previousObservation = _observation;
                _observation = observation;
                _observer = observer;
                previousObservation?.Dispose();
                observer.State(SessionState.Running);
                _runTask = Task.Run(() => RunLoopAsync(loop, config, temporal ? capture : null, cts.Token));

                Emit(new CommentaryStateChanged(DateTimeOffset.Now, "Running"));
                return new CommentaryStatus("Running", _window, _startedAt);
            }
            catch
            {
                try { (speaker as IDisposable)?.Dispose(); }
                finally { (capture as IDisposable)?.Dispose(); }
                throw;
            }
        }
    }

    /// <summary>
    /// 実況を回すループ。待ち時間は毎回 studio.json を読み直して計算するため、
    /// キャプチャ間隔・方式 (interval / afterSpeech) の UI 変更が次の待ちから即時反映される。
    /// </summary>
    private async Task RunLoopAsync(CommentaryLoop loop, AppConfig config, IWindowCapture? sampler, CancellationToken ct)
    {
        try
        {
            if (sampler is not null)
            {
                await RunTemporalAsync(loop, sampler, config, ct);
                return;
            }
            while (!ct.IsCancellationRequested)
            {
                var start = DateTime.UtcNow;

                // 発話テキストの SSE 通知は CommentaryLoop の onSpeaking (発話開始時) が行う
                await loop.RunOnceAsync(ct);

                double elapsed = (DateTime.UtcNow - start).TotalSeconds;
                var effective = SettingsMerger.Merge(config, _settings.Current());
                double wait = CommentaryTiming.NextWaitSec(
                    effective.CommentaryTimingMode, effective.CaptureIntervalSec,
                    effective.CommentaryAfterSpeechSec, elapsed);
                if (wait > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(wait), ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stop による正常終了
        }
        catch (Exception ex)
        {
            // 想定外の致命エラー: Faulted 表示にしてループを終える (RunOnceAsync 内のエラーはスキップ済み)
            lock (_lock)
            {
                _faulted = true;
            }
            Emit(new CommentaryLogMessage(DateTimeOffset.Now, "error",
                $"[error] 実況ループが停止しました: {ex.Message} (停止ボタンで資源を解放すると再開始できます)"));
            Emit(new CommentaryStateChanged(DateTimeOffset.Now, "Faulted"));
            _observer?.State(SessionState.Faulted);
        }
    }

    private async Task RunTemporalAsync(CommentaryLoop loop, IWindowCapture capture, AppConfig config, CancellationToken ct)
    {
        var scenes = new SceneChanges();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        Task<string?>? speaking = null;
        TimeSpan? finished = null;
        bool failed = false;
        try
        {
            do
            {
                ct.ThrowIfCancellationRequested();
                if (speaking is { IsCompleted: true })
                {
                    if (await speaking is null) scenes.RetryAfterInterval();
                    speaking = null;
                    finished = clock.Elapsed;
                }
                try
                {
                    if (capture is WgcWindowCapture wgc)
                    {
                        var raw = await wgc.SampleRawFrameAsync(ct);
                        scenes.Add(SceneSample.FromRaw(clock.Elapsed, raw));
                    }
                    else
                    {
                        byte[] jpeg = capture.CaptureJpeg();
                        scenes.Add(SceneSample.Decode(clock.Elapsed, jpeg));
                    }
                    failed = false;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    scenes.Clear();
                    if (!failed) Emit(new CommentaryLogMessage(DateTimeOffset.Now, "warn",
                        $"画面取得を中断しました ({ex.GetType().Name})。対象のウィンドウを確認してください。"));
                    failed = true;
                    continue;
                }
                // 読み上げ中も最新の映像を保持する。終了時にはその時点で有効な変化だけを見る。
                if (speaking is not null) continue;
                var settings = SettingsMerger.Merge(config, _settings.Current());
                if (settings.CommentaryTimingMode == CommentaryTiming.AfterSpeech && finished is { } end &&
                    (clock.Elapsed - end).TotalSeconds < settings.CommentaryAfterSpeechSec) continue;
                if (scenes.Select(settings.CaptureIntervalSec) is not { } sequence) continue;
                Emit(new CommentaryLogMessage(DateTimeOffset.Now, "info",
                    $"時系列実況 {sequence.Reason} / 差分 {sequence.Change:P0} / 直近 {-sequence.Images[0].Offset.TotalSeconds:F1}秒の3枚"));
                speaking = loop.RunSequenceAsync(sequence.Images, ct);
            } while (await timer.WaitForNextTickAsync(ct));
        }
        finally
        {
            scenes.Clear();
            if (speaking is not null) await speaking;
        }
    }

    /// <summary>
    /// 実況セッションを停止する (ループ完了と後始末まで待つ)。二重 stop は同じ終了処理を待つ。
    /// 故障 (Faulted) 後も停止でき、停止後は再開始できる。<see cref="StopTimeout"/> を超えたら Stopping を返し、終了後に資源を解放する。
    /// </summary>
    public Task<CommentaryStatus> StopAsync()
    {
        lock (_lock)
        {
            if (_stopTask is not null)
            {
                return _stopTask;
            }
            if (_runTask is null)
            {
                throw new LiveSessionHostException(409, "ゲーム実況は開始されていません。");
            }
            var cts = _cts!;
            var runTask = _runTask;
            var speaker = _speaker;
            var capture = _capture;
            var cleanup = Task.Run(() => StopCoreAsync(cts, runTask, speaker, capture));
            _stopTask = StopResponse.WaitAsync(cleanup, _dependencies.StopResponseTimeout ?? StopTimeout, () =>
            {
                Emit(new CommentaryLogMessage(DateTimeOffset.Now, "error",
                    "停止処理が続いています。終了まで再開できません。応答が戻らない場合は Studio を再起動してください。"));
                return Status();
            });
            return _stopTask;
        }
    }

    private async Task<CommentaryStatus> StopCoreAsync(CancellationTokenSource cts, Task runTask,
                                                       ISpeaker? speaker, IWindowCapture? capture)
    {
        try
        {
            try { cts.Cancel(); }
            finally { if (runTask is not null) await runTask; }
        }
        finally
        {
            try
            {
                try { (speaker as IDisposable)?.Dispose(); }
                finally { (capture as IDisposable)?.Dispose(); }
            }
            catch (Exception ex)
            {
                Emit(new CommentaryLogMessage(DateTimeOffset.Now, "error", $"[error] 後始末に失敗: {ex.Message}"));
            }
            var finalState = new CommentaryStateChanged(DateTimeOffset.Now, _faulted ? "Faulted" : "Stopped");
            lock (_lock)
            {
                _cts = null;
                _runTask = null;
                _speaker = null;
                _capture = null;
                _window = null;
                _startedAt = null;
                // 観測は停止後も直近の値として残し、記録ファイルだけ閉じる
                var observer = _observer;
                _observer = null;
                if (observer is not null && !_faulted) observer.State(SessionState.Stopped);
                _observation?.Dispose();
                cts.Dispose();
                _lease?.Dispose();
                _lease = null;
                _stopTask = null;
            }
            Emit(finalState);
        }
        return Status();
    }

    private void Emit(CommentaryEvent evt)
    {
        try { _onEvent(evt); }
        catch { /* UI の障害で資源の所有権や停止処理を壊さない。 */ }
    }

    public async ValueTask DisposeAsync()
    {
        bool running;
        lock (_lock)
        {
            running = _runTask is not null;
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
    }
}
