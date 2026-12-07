namespace Medoz.Live;

/// <summary>
/// PuruPuruPNGTuber 用のアバターアダプタ。
///
/// 調査結果 (rotejin/PuruPuruPNGTuber 9dc1e73 の scripts/run_local_server.py と app.js):
/// ローカルサーバの API は <c>/api/obs/input</c> (targetX/targetY/angleX/angleY/voiceRaw/talking/timestamp)・
/// <c>/api/obs/snapshot</c>・<c>/api/obs/config</c>・<c>/api/obs/events</c> のみで、
/// **表情 (表情差分) を外部から切り替える API は無い**。表情差分は PuruPuru 内部で口・目の状態から決まる。
/// また <c>/api/obs/input</c> は PuruPuru の操作画面が一定 fps で送り続けている値で、外部から送ると操作画面の値と競合する。
///
/// そのため、このアダプタは疎通確認 (<c>GET /</c>) だけを行い、表情操作は非対応 (neutral 固定) と報告する。
/// 存在しない API を呼ぶことはしない。口の開き (voiceRaw) の直接駆動は docs/studio-architecture.md の将来拡張。
/// </summary>
public sealed class PuruPuruAvatarAdapter : IAvatarAdapter
{
    private readonly Uri _baseUrl;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public PuruPuruAvatarAdapter(string baseUrl, HttpClient? http = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ArgumentException("PuruPuru の URL を指定してください", nameof(baseUrl));
        }
        _baseUrl = new Uri(baseUrl.TrimEnd('/') + "/");
        _ownsHttp = http is null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    }

    public string Name => "PuruPuru";

    public async Task<AvatarCapabilities> ConnectAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync(_baseUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"{_baseUrl} が {(int)response.StatusCode} を返しました");
        }
        return AvatarCapabilities.None; // 表情の外部操作 API が無い
    }

    public Task SetExpressionAsync(string expression, CancellationToken ct) => Task.CompletedTask;

    public Task ResetAsync(CancellationToken ct) => Task.CompletedTask;

    public ValueTask DisposeAsync()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
