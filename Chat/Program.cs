using Medoz.AiTuber.Core;
using Medoz.MultiLLMClient;
using Medoz.Voicevox;

Console.WriteLine("使用するLLMを選択してください:");
Console.WriteLine("1. Gemini");
Console.WriteLine("2. OpenAI");
Console.WriteLine("3. Claude");
Console.Write("選択肢の番号を入力してください: ");
string? llmChoice = Console.ReadLine();

string apiKey = "";
string clientType = "";

switch (llmChoice)
{
    case "1":
        clientType = "gemini";
        break;
    case "2":
        clientType = "openai";
        break;
    case "3":
        clientType = "claude";
        break;
    default:
        Console.WriteLine("無効な選択肢です。");
        return;
}

var config = AppConfig.LoadFromEnvironment() with { LlmProvider = clientType };
apiKey = config.LlmApiKey;
if (string.IsNullOrWhiteSpace(apiKey))
{
    Console.Error.WriteLine($"{config.LlmApiKeyEnvName} を設定してください。");
    return;
}
var filter = new ModerationFilter(config.BannedWords);
var client = LLMClientFactory.CreateChatClient(clientType, apiKey);

Console.Write("システムプロンプトを入力してください: ");
string systemPrompt = Console.ReadLine() ?? "";

// VOICEVOX 発話オプション(デフォルト無効)
VoicevoxClient? voicevoxClient = null;
AudioPlayer? audioPlayer = null;
int speakerId = 3;

Console.Write("VOICEVOXで発話しますか? (y/N): ");
string? speakChoice = Console.ReadLine();
bool speak = string.Equals(speakChoice?.Trim(), "y", StringComparison.OrdinalIgnoreCase);
using var lease = speak ? SpeechResourceLock.TryAcquire(SpeechResourceLock.DefaultPath(config.DataDir), "Chat", out _) : null;
if (speak && lease is null) { Console.Error.WriteLine("音声出力を使用中です。"); return; }
if (speak)
{
    string voicevoxUrl = Environment.GetEnvironmentVariable("VOICEVOX_URL") ?? "http://127.0.0.1:50021";
    string defaultDeviceName = Environment.GetEnvironmentVariable("VOICEVOX_OUTPUT_DEVICE") ?? "CABLE Input";
    if (int.TryParse(Environment.GetEnvironmentVariable("VOICEVOX_SPEAKER_ID"), out int parsedSpeakerId))
    {
        speakerId = parsedSpeakerId;
    }

    try
    {
        var deviceNames = AudioPlayer.GetOutputDeviceNames();
        Console.WriteLine("出力デバイスを選択してください:");
        for (int i = 0; i < deviceNames.Count; i++)
        {
            Console.WriteLine($"{i + 1}. {deviceNames[i]}");
        }
        Console.Write($"番号を入力してください (Enterで '{defaultDeviceName}' を含むデバイス): ");
        string? deviceChoice = Console.ReadLine();

        string outputDeviceName = defaultDeviceName;
        if (int.TryParse(deviceChoice, out int deviceNumber) && deviceNumber >= 1 && deviceNumber <= deviceNames.Count)
        {
            outputDeviceName = deviceNames[deviceNumber - 1];
        }

        voicevoxClient = new VoicevoxClient(voicevoxUrl);
        audioPlayer = new AudioPlayer(outputDeviceName);
        Console.WriteLine($"発話有効: {voicevoxUrl} speaker={speakerId} 出力デバイス={audioPlayer.DeviceName}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"発話の初期化に失敗しました: {ex.GetType().Name}");
        return;
    }
}

using var ownedPlayer = audioPlayer;
while (true)
{
    Console.Write("質問を入力してください (終了するには exit と入力): ");
    string? input = Console.ReadLine();

    if (input is null) break;
    if (string.IsNullOrEmpty(input))
    {
        continue;
    }

    if (input.ToLower() == "exit")
    {
        break;
    }

    try
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        string response = await client.GenerateAsync(systemPrompt, [new("user", input)], ct: deadline.Token);
        if (!filter.Check(response, ModerationPurpose.LiveSpeech).Allowed)
        {
            Console.WriteLine("審査により回答を表示できません。");
            continue;
        }
        Console.WriteLine("回答: " + response);

        if (voicevoxClient is not null && audioPlayer is not null)
        {
            byte[] wav = await voicevoxClient.SynthesizeAsync(response, speakerId, deadline.Token);
            await audioPlayer.PlayWavAsync(wav, deadline.Token);
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"エラー: {ex.GetType().Name}");
    }
}


Console.WriteLine("チャットを終了します。");
