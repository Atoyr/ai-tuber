using System.Globalization;

namespace Medoz.StageCheck;

/// <summary>StageCheck のコマンド。</summary>
public enum StageCommand { Help, ListWindows, Snapshot, Screen, Lipsync, Audio }

/// <summary>コマンドライン引数 (副作用の無い解析。ユニットテスト対象)。</summary>
public sealed record StageCheckOptions
{
    public const string DefaultText = "こんにちは、テスト中です";

    public StageCommand Command { get; init; } = StageCommand.Help;
    public IReadOnlyList<string> Windows { get; init; } = [];
    public string Text { get; init; } = DefaultText;
    public string Device { get; init; } = "CABLE Input";
    public string CaptureMethod { get; init; } = "wgc";
    public int Frames { get; init; } = 10;
    public int IntervalMs { get; init; } = 200;
    public int SpeakerId { get; init; } = 3;
    public string VoicevoxUrl { get; init; } = "http://127.0.0.1:50021";
    public string? OutputDir { get; init; }
    /// <summary>口パク判定の対象領域 (null = 画像全体)。</summary>
    public CaptureRegion? Region { get; init; }

    public const string Usage = """
        StageCheck — 配信最終段 (VB-CABLE → PuruPuruPNGTuber → OBS) のローカル検証。外部投稿・配信開始はしない。
          --list-windows                          可視ウィンドウのタイトル一覧
          --snapshot "<タイトル片>" [...]           ウィンドウを1枚ずつ JPEG 保存
          --screen                                デスクトップ全体を JPEG 保存 (写り込みに注意)
          --lipsync "<タイトル片>" [--text ...]     無音時と発話時のフレーム差分で口パクを判定 (exit 0=合格 / 1=不合格)
              [--region x,y,w,h]                  判定を口の周り (画像に対する割合 0〜1) に絞る。フレームは全体を保存
          --audio [--device "CABLE Input"] [--text ...]  ループバック録音の RMS で音声経路を判定
        共通: --device <出力デバイス名の一部> --capture-method wgc|printwindow --frames N --interval-ms N
              --speaker <VOICEVOX 話者ID> --out <出力先> (既定 artifacts/stagecheck/<日時>)
        環境変数: VOICEVOX_URL (既定 http://127.0.0.1:50021)、VOICEVOX_SPEAKER_ID、CAPTURE_METHOD
        """;

    /// <summary>引数を解析する。不正なら <see cref="ArgumentException"/> (メッセージは利用者向け)。</summary>
    public static StageCheckOptions Parse(IReadOnlyList<string> args, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var o = new StageCheckOptions
        {
            VoicevoxUrl = env("VOICEVOX_URL") is { Length: > 0 } url ? url : "http://127.0.0.1:50021",
            SpeakerId = int.TryParse(env("VOICEVOX_SPEAKER_ID"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sid) ? sid : 3,
            CaptureMethod = env("CAPTURE_METHOD") is { Length: > 0 } m ? m : "wgc",
        };
        var windows = new List<string>();
        StageCommand? command = null;

        void SetCommand(StageCommand c)
        {
            if (command is not null && command != c) throw new ArgumentException("コマンドは1つだけ指定してください。");
            command = c;
        }

        string Value(ref int i, string name)
        {
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"{name} には値が必要です。");
            return args[++i];
        }

        int Positive(string value, string name, int max)
            => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 1 && n <= max
                ? n : throw new ArgumentException($"{name} は 1〜{max} の整数で指定してください: {value}");

        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--help" or "-h": SetCommand(StageCommand.Help); break;
                case "--list-windows": SetCommand(StageCommand.ListWindows); break;
                case "--screen": SetCommand(StageCommand.Screen); break;
                case "--audio": SetCommand(StageCommand.Audio); break;
                case "--snapshot":
                    SetCommand(StageCommand.Snapshot);
                    while (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) windows.Add(args[++i]);
                    if (windows.Count == 0) throw new ArgumentException("--snapshot にはウィンドウタイトルの一部を指定してください。");
                    break;
                case "--lipsync":
                    SetCommand(StageCommand.Lipsync);
                    windows.Add(Value(ref i, a));
                    break;
                case "--text": o = o with { Text = Value(ref i, a) }; break;
                case "--device": o = o with { Device = Value(ref i, a) }; break;
                case "--capture-method": o = o with { CaptureMethod = Value(ref i, a) }; break;
                case "--frames": o = o with { Frames = Positive(Value(ref i, a), a, 100) }; break;
                case "--interval-ms": o = o with { IntervalMs = Positive(Value(ref i, a), a, 5000) }; break;
                case "--speaker": o = o with { SpeakerId = Positive(Value(ref i, a), a, 100000) }; break;
                case "--out": o = o with { OutputDir = Value(ref i, a) }; break;
                case "--region": o = o with { Region = CaptureRegion.Parse(Value(ref i, a)) }; break;
                default: throw new ArgumentException($"未知の引数です: {a}");
            }
        }
        if (string.IsNullOrWhiteSpace(o.Text)) throw new ArgumentException("--text が空です。");
        if (o.Text.Length > 200) throw new ArgumentException("--text は 200 文字以内にしてください。");
        if (o.Region is not null && command is not StageCommand.Lipsync) throw new ArgumentException("--region は --lipsync でのみ使えます。");
        if (command is StageCommand.Lipsync && o.Frames < 2) throw new ArgumentException("--frames は 2 以上にしてください。");
        return o with { Command = command ?? StageCommand.Help, Windows = windows };
    }

    /// <summary>既定の出力先 (artifacts/stagecheck/&lt;yyyyMMdd-HHmmss&gt;)。artifacts/ は .gitignore 済み。</summary>
    public string ResolveOutputDir(DateTimeOffset now)
        => OutputDir ?? Path.Combine("artifacts", "stagecheck", now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);

    /// <summary>ファイル名に使える形にする (ウィンドウタイトルを含めない: 個人情報の写り込み対策)。</summary>
    public static string FrameName(string prefix, int index) => $"{prefix}-{index:00}.jpg";
}
