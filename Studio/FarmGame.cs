using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Medoz.Live;
using Medoz.Studio.Events;
using Medoz.Studio.LiveHosting;
using Medoz.Studio.Sessions;
using Medoz.Studio.Settings;
using Medoz.Voicevox;

namespace Medoz.Studio;

// Studio 内で一つの畑を共有。OBS は読み取り専用で、再接続しても発話を再生しない。
public sealed record FarmState(long Revision = 0, int Harvested = 0, int Last = -1, string? Dish = null)
{
    public int Count => BitOperations.PopCount((uint)Harvested);

    public GameSnapshot Snapshot() => new(Revision, "秋の牧場でかぼちゃを収穫して料理する遊び。" + (Dish switch
    {
        "soup" => "全12個を収穫し、かぼちゃスープを選んで完成。ゲームクリア！",
        "pudding" => "全12個を収穫し、かぼちゃプリンを選んで完成。ゲームクリア！",
        _ when Count == 12 => "全12個を収穫！スープかプリンを選ぶところ。まだ調理前。",
        _ when Count == 0 => "収穫を始めるところ。まだ一つも収穫していない。",
        _ => $"今、{(Last < 4 ? "奥" : Last < 8 ? "真ん中" : "手前")}の畝で収穫。残り{12 - Count}個。" +
             $"現在収穫できた合計は{Count}個。まだ収穫の途中。"
    }), AcceptCount);

    // 個数は実況ターンだけで照合。視聴者の別の話題に出てくる数字は対象外。
    private bool AcceptCount(string text)
    {
        foreach (Match m in Regex.Matches(text.Normalize(System.Text.NormalizationForm.FormKC),
            @"(全(?:部で)?|残り|あと|後)?\s*([0-9]+|[零一二三四五六七八九十]+)\s*個",
            RegexOptions.None, TimeSpan.FromMilliseconds(100)))
        {
            string value = m.Groups[2].Value;
            string[] kanji = ["零", "一", "二", "三", "四", "五", "六", "七", "八", "九", "十", "十一", "十二"];
            int number = int.TryParse(value, out int n) ? n : Array.IndexOf(kanji, value);
            string prefix = m.Groups[1].Value;
            int expected = prefix.StartsWith('全') ? 12 : m.Groups[1].Success ? 12 - Count : Count;
            if (number != expected) return false;
        }
        return true;
    }

    public FarmState? Play(string action, int? tile) => action switch
    {
        "reset" => new FarmState(Revision + 1),
        "pick" when tile is >= 0 and < 12 && (Harvested & (1 << tile.Value)) == 0 =>
            new(Revision + 1, Harvested | (1 << tile.Value), tile.Value),
        "soup" or "pudding" when Count == 12 && Dish is null => this with { Revision = Revision + 1, Dish = action },
        _ => null,
    };

    // プレイヤー入力を文字列として読み上げず、確定したゲーム状態から台詞を選ぶ。
    [System.Text.Json.Serialization.JsonIgnore]
    public string Line => Dish switch
    {
        "soup" => "[joy]ほかほかのかぼちゃスープ、ぽとふにもひとくちちょうだい！",
        "pudding" => "[joy]かぼちゃプリン完成！カラメルはたっぷりでお願いね。",
        _ => Count switch
        {
            0 => "秋の収穫祭、かぼちゃを十二個集めるよ！",
            1 => "[joy]一個目、とれた！つやつやのかぼちゃだね。",
            12 => "[joy]十二個ぜんぶ収穫！スープとプリン、どっちにする？",
            6 => "これで半分、六個も集まったよ！",
            11 => "あと一個！最後のかぼちゃ、見つけた？",
            _ when (Harvested & 15) == 15 && Last < 4 => "奥の一列、きれいに収穫できたね！",
            _ when Count >= 9 => $"残り{12 - Count}個、ゴールが見えてきたよ！",
            _ when Last >= 8 => $"手前のかぼちゃもゲット、これで{Count}個目！",
            _ => $"これで{Count}個、かごが重たくなってきたね。",
        },
    };
}

public sealed record FarmCommand(long Revision, string Action, int? Tile = null);
public sealed record FarmVoice(long Revision);

public sealed class FarmGame
{
    private static readonly HttpClient LocalHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
    private readonly object gate = new();
    private FarmState state = new();

    public GameSnapshot Snapshot() { lock (gate) return state.Snapshot(); }

    public static ISynthesizer LocalSynthesizer(string address) => new VoicevoxSynthesizer(LocalVoicevox(address));

    internal static VoicevoxClient LocalVoicevox(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) ||
            url.Scheme != "http" || url.Host is not ("127.0.0.1" or "localhost" or "[::1]") ||
            url.UserInfo.Length != 0 || url.AbsolutePath != "/" || url.Query.Length + url.Fragment.Length != 0)
            throw new LiveSessionHostException(400, "ローカルの VOICEVOX を指定してください。");
        return new VoicevoxClient(url.AbsoluteUri, LocalHttp);
    }

    public void MapFarm(WebApplication app, EventBroker broker, SessionCoordinator coordinator,
                               StudioSettingsStore settings, SessionDependencies audio)
    {
        long lastSpoken = -1;
        app.MapGet("/api/farm", () => { lock (gate) return state; });
        app.MapPost("/api/farm/play", (FarmCommand input) =>
        {
            lock (gate)
            {
                if (input.Revision != state.Revision || state.Play(input.Action, input.Tile) is not { } next)
                    return Results.Conflict(state);
                state = next;
                broker.Publish(new SseEvent("farm", JsonSerializer.Serialize(state, JsonSerializerOptions.Web)));
                return Results.Ok(state);
            }
        });

        app.MapPost("/api/farm/voice", async (FarmVoice request, CancellationToken ct) =>
        {
            try
            {
                var config = audio.LoadConfig();
                var synth = LocalSynthesizer(config.VoicevoxUrl);

                using var lease = coordinator.Acquire("farm");
                string line;
                lock (gate)
                {
                    if (request.Revision != state.Revision || lastSpoken == request.Revision) return Results.NoContent();
                    line = state.Line;
                }
                var output = SettingsMerger.Merge(config, settings.Current());
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, app.Lifetime.ApplicationStopping);
                deadline.CancelAfter(TimeSpan.FromSeconds(30));
                var sink = audio.CreateAudioSink(output.OutputDevice);
                using var owned = sink as IDisposable;
                await using var avatar = new AvatarSync(null, enabled: false);
                var speaker = new UtteranceSpeaker(synth, sink, avatar, evt =>
                {
                    if (SseEventMapper.Map(evt, synced: true) is { } message) broker.Publish(message);
                });
                var result = await speaker.SpeakAsync($"farm-{request.Revision}", line,
                    new EmotionStyleMap(output.SpeakerId), ["joy"], deadline.Token);
                if (result.Completed)
                {
                    lock (gate) lastSpoken = request.Revision;
                    return Results.Ok(new { result.SpokenText });
                }
            }
            catch (LiveSessionHostException ex) { return Results.Json(new { error = ex.Message }, statusCode: ex.StatusCode); }
            catch (Exception ex)
            {
                app.Logger.LogWarning("Farm speech stopped ({Kind})", ex.GetType().Name);
            }
            return Results.Json(new { error = "VOICEVOX と音声出力先を確認してください。" }, statusCode: 503);
        });
    }
}
