using System.Text.Json;
using Medoz.AiTuber.Core;

namespace Medoz.Studio.Settings;

/// <summary>
/// data/studio.json の読み書き (docs/studio-architecture.md)。
/// UI で明示的に変更した項目だけを保存する。CLI (Live -- --console) はこのファイルを読まない。
/// - 保存は一時ファイル + 置換 (書き込み中に落ちても壊れない)
/// - 壊れた studio.json は**黙って上書きしない**: 読み込み時は空の設定で起動し <see cref="LoadError"/> に理由を残し、
///   最初の保存の前に原本を ".corrupt-*" に退避する
/// - 不正な値 (範囲外の秒数など) は無視して <see cref="LoadWarnings"/> に残す
/// </summary>
public sealed class StudioSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly object _lock = new();
    private StudioSettingsData _data;
    private bool _corruptPending;

    public StudioSettingsStore(string path = "data/studio.json")
    {
        _path = path;
        (_data, LoadError, LoadWarnings) = Load(path);
        _corruptPending = LoadError is not null;
    }

    /// <summary>読み込み時に studio.json が壊れていた場合の説明 (正常なら null)。</summary>
    public string? LoadError { get; }

    /// <summary>読み込み時に無視した不正値の警告。</summary>
    public IReadOnlyList<string> LoadWarnings { get; }

    /// <summary>退避した壊れたファイルのパス (退避していなければ null)。</summary>
    public string? CorruptBackupPath { get; private set; }

    /// <summary>現在の保存済み設定のスナップショット。</summary>
    public StudioSettingsData Current()
    {
        lock (_lock)
        {
            return _data.Clone();
        }
    }

    /// <summary>設定を変更して保存する。mutate には UI で触った項目だけをセットさせる。</summary>
    public StudioSettingsData Update(Action<StudioSettingsData> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        lock (_lock)
        {
            var next = _data.Clone();
            mutate(next);
            Save(next);
            _data = next;
            return _data.Clone();
        }
    }

    private static (StudioSettingsData Data, string? Error, IReadOnlyList<string> Warnings) Load(string path)
    {
        if (!File.Exists(path))
        {
            return (new StudioSettingsData(), null, Array.Empty<string>());
        }
        try
        {
            var data = JsonSerializer.Deserialize<StudioSettingsData>(File.ReadAllText(path)) ?? new StudioSettingsData();
            var warnings = StudioSettingsValidator.Sanitize(data);
            return (data, null, warnings);
        }
        catch (JsonException ex)
        {
            // 壊れた studio.json は空の設定で起動する。原本は最初の保存前に退避する (黙って上書きしない)
            return (new StudioSettingsData(), $"studio.json が壊れているため既定の設定で起動しました: {Path.GetFullPath(path)} ({ex.Message})",
                    Array.Empty<string>());
        }
    }

    private void Save(StudioSettingsData next)
    {
        if (_corruptPending && File.Exists(_path))
        {
            CorruptBackupPath = SafeFile.BackupCorrupt(_path);
            _corruptPending = false;
        }
        SafeFile.WriteAllTextAtomic(_path, JsonSerializer.Serialize(next, JsonOptions));
    }
}
