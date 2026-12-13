using System.Windows;
using System.Windows.Controls;
using Medoz.Setup.Services;
using Medoz.Voicevox;

namespace Medoz.Setup;

public partial class MainWindow : Window
{
    private SetupSettings _loaded = new();

    public MainWindow()
    {
        InitializeComponent();
        LoadFromEnvironment();
    }

    private void LoadFromEnvironment()
    {
        var s = _loaded = SetupStore.LoadCurrent();

        // LLM
        SelectProvider(s.LlmProvider);
        AnthropicKeyBox.Password = s.AnthropicApiKey;
        ClaudeModelBox.Text = s.ClaudeModel;
        YouTubeKeyBox.Password = s.YouTubeApiKey;
        CubismSdkBox.Text = s.CubismSdkDir;
        GeminiKeyBox.Password = s.GeminiApiKey;
        GeminiModelBox.Text = s.GeminiModel;
        OpenAIKeyBox.Password = s.OpenAIApiKey;
        OpenAIModelBox.Text = s.OpenAIModel;

        // ペルソナ
        PersonaDirBox.Text = s.PersonaDir;
        UpdatePersonaPreview();

        // VOICEVOX
        VoicevoxUrlBox.Text = s.VoicevoxUrl;
        SpeakerIdBox.Text = s.SpeakerId.ToString();
        PopulateDevices(s.OutputDeviceName);

        // 外部アプリ
        VoicevoxExeBox.Text = s.VoicevoxExePath;
        PurupuruPathBox.Text = s.PurupuruPath;

        // X
        XConsumerKeyBox.Password = s.XConsumerKey;
        XConsumerSecretBox.Password = s.XConsumerSecret;
        XAccessTokenBox.Password = s.XAccessToken;
        XAccessTokenSecretBox.Password = s.XAccessTokenSecret;

        StatusText.Text = "現在の設定を読み込みました。必要な項目を編集して [保存する] を押してください。";
    }

    private void SelectProvider(string provider)
    {
        foreach (var item in ProviderCombo.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Content?.ToString(), provider, StringComparison.OrdinalIgnoreCase))
            {
                ProviderCombo.SelectedItem = cbi;
                return;
            }
        }
        ProviderCombo.SelectedIndex = 0;
    }

    private string GetSelectedProvider()
        => (ProviderCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "claude";

    private void PopulateDevices(string preferred)
    {
        DeviceCombo.Items.Clear();
        string? selected = null;
        try
        {
            var names = AudioPlayer.GetOutputDeviceNames();
            foreach (var n in names)
            {
                DeviceCombo.Items.Add(n);
                if (selected is null && !string.IsNullOrEmpty(preferred)
                    && n.Contains(preferred, StringComparison.OrdinalIgnoreCase))
                {
                    selected = n;
                }
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"音声デバイスの取得に失敗しました: {ex.Message}";
        }

        if (selected is not null)
        {
            DeviceCombo.SelectedItem = selected;
        }
        else if (!string.IsNullOrEmpty(preferred))
        {
            DeviceCombo.Text = preferred;
        }
        else if (DeviceCombo.Items.Count > 0)
        {
            DeviceCombo.SelectedIndex = 0;
        }
    }

    /// <summary>PERSONA_DIR 欄の値でペルソナをロードし、「現在のペルソナ」欄に要約かエラーを表示する。</summary>
    private void UpdatePersonaPreview()
    {
        string raw = PersonaDirBox.Text?.Trim() ?? "";
        string resolved = PersonaInspector.ResolveDir(raw, SetupStore.FindRepoRoot());
        PersonaInspector.TryInspect(resolved, out string summary);
        string header = string.IsNullOrEmpty(raw)
            ? $"PERSONA_DIR 未設定: 同梱サンプル ({PersonaInspector.DefaultPersonaDir}) で起動します。{Environment.NewLine}{Environment.NewLine}"
            : "";
        PersonaPreviewBox.Text = header + summary;
    }

    private void CheckPersona_Click(object sender, RoutedEventArgs e)
    {
        UpdatePersonaPreview();
    }

    private void BrowsePersonaDir_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "ペルソナディレクトリを選択" };
        string resolved = PersonaInspector.ResolveDir(PersonaDirBox.Text, SetupStore.FindRepoRoot());
        if (System.IO.Directory.Exists(resolved))
        {
            dialog.InitialDirectory = resolved;
        }
        if (dialog.ShowDialog() == true)
        {
            PersonaDirBox.Text = dialog.FolderName;
            UpdatePersonaPreview();
        }
    }

    private void RefreshDevices_Click(object sender, RoutedEventArgs e)
    {
        var current = DeviceCombo.Text;
        PopulateDevices(current);
    }

    private void ReloadButton_Click(object sender, RoutedEventArgs e)
    {
        LoadFromEnvironment();
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var s = CollectValues(out var validationError);
        if (validationError is not null)
        {
            StatusText.Text = validationError;
            return;
        }

        var opts = new SetupStore.SaveOptions(
            SaveLlm: SkipLlm.IsChecked != true,
            SavePersona: SkipPersona.IsChecked != true,
            SaveVoicevox: SkipVoicevox.IsChecked != true,
            SaveApps: SkipApps.IsChecked != true,
            SaveX: SkipX.IsChecked != true);

        if (!opts.SaveLlm && !opts.SavePersona && !opts.SaveVoicevox && !opts.SaveApps && !opts.SaveX)
        {
            StatusText.Text = "保存する項目がありません (すべてスキップ扱いになっています)。";
            return;
        }

        SaveButton.IsEnabled = false;
        SetupStore.SaveReport report;
        try { report = await Task.Run(() => SetupStore.Save(s, opts, _loaded)); }
        finally { SaveButton.IsEnabled = true; }
        if (report.HasErrors)
        {
            StatusText.Text = "保存に失敗しました: " + string.Join(" / ", report.Errors);
            return;
        }

        if (opts.SaveLlm) _loaded.YouTubeApiKey = s.YouTubeApiKey;
        if (opts.SaveApps) _loaded.CubismSdkDir = s.CubismSdkDir;
        if (opts.SaveVoicevox)
        {
            _loaded.SpeakerId = s.SpeakerId;
            _loaded.VoicevoxUrl = s.VoicevoxUrl;
            _loaded.OutputDeviceName = s.OutputDeviceName;
        }
        if (opts.SaveX)
        {
            _loaded.XConsumerKey = s.XConsumerKey;
            _loaded.XConsumerSecret = s.XConsumerSecret;
            _loaded.XAccessToken = s.XAccessToken;
            _loaded.XAccessTokenSecret = s.XAccessTokenSecret;
        }
        var msg = string.Join("  |  ", report.Messages);
        StatusText.Text = msg + "  ※ 反映は次回起動する Live/Chat/TwitterBot から。";
    }

    private SetupSettings CollectValues(out string? validationError)
    {
        validationError = null;
        var s = new SetupSettings
        {
            LlmProvider = GetSelectedProvider(),
            AnthropicApiKey = AnthropicKeyBox.Password,
            ClaudeModel = ClaudeModelBox.Text?.Trim() ?? "",
            YouTubeApiKey = YouTubeKeyBox.Password,
            CubismSdkDir = CubismSdkBox.Text.Trim(),
            GeminiApiKey = GeminiKeyBox.Password,
            GeminiModel = GeminiModelBox.Text?.Trim() ?? "",
            OpenAIApiKey = OpenAIKeyBox.Password,
            OpenAIModel = OpenAIModelBox.Text?.Trim() ?? "",

            PersonaDir = PersonaDirBox.Text?.Trim() ?? "",

            VoicevoxUrl = VoicevoxUrlBox.Text?.Trim() ?? "",
            OutputDeviceName = (DeviceCombo.Text ?? "").Trim(),

            VoicevoxExePath = VoicevoxExeBox.Text?.Trim() ?? "",
            PurupuruPath = PurupuruPathBox.Text?.Trim() ?? "",

            XConsumerKey = XConsumerKeyBox.Password,
            XConsumerSecret = XConsumerSecretBox.Password,
            XAccessToken = XAccessTokenBox.Password,
            XAccessTokenSecret = XAccessTokenSecretBox.Password,
        };

        if (SkipPersona.IsChecked != true && !string.IsNullOrEmpty(s.PersonaDir))
        {
            // 壊れたパスを環境変数に書かない: 起動時 fail fast と同じ検証を保存前に行う
            string resolved = PersonaInspector.ResolveDir(s.PersonaDir, SetupStore.FindRepoRoot());
            if (!PersonaInspector.TryInspect(resolved, out string error))
            {
                validationError = "ペルソナを読み込めません: " + error;
                return s;
            }
        }

        if (SkipVoicevox.IsChecked != true && !string.IsNullOrWhiteSpace(SpeakerIdBox.Text))
        {
            if (!int.TryParse(SpeakerIdBox.Text, out int sid) || sid < 0)
            {
                validationError = "話者 ID には 0 以上の整数を入力してください。";
                return s;
            }
            s.SpeakerId = sid;
        }

        if (SkipApps.IsChecked != true)
        {
            if (s.CubismSdkDir.Length > 0 && s.CubismSdkDir != _loaded.CubismSdkDir &&
                (!System.IO.Path.IsPathFullyQualified(s.CubismSdkDir) ||
                 !System.IO.File.Exists(System.IO.Path.Combine(s.CubismSdkDir, "Core", "live2dcubismcore.min.js"))))
            {
                validationError = "Core/live2dcubismcore.min.js を含む SDK フォルダーを絶対パスで指定してください。";
                return s;
            }
            if (!string.IsNullOrEmpty(s.VoicevoxExePath) && !System.IO.File.Exists(s.VoicevoxExePath))
            {
                validationError = $"VOICEVOX の exe が見つかりません: {s.VoicevoxExePath}";
                return s;
            }
            if (!string.IsNullOrEmpty(s.PurupuruPath) && !System.IO.File.Exists(s.PurupuruPath))
            {
                validationError = $"PuruPuruPNGTuber の run_local_server.bat が見つかりません: {s.PurupuruPath}";
                return s;
            }
        }

        return s;
    }

    private void BrowseVoicevoxExe_Click(object sender, RoutedEventArgs e)
        => Browse(VoicevoxExeBox, "VOICEVOX の exe を選択",
                  "実行ファイル (*.exe)|*.exe|すべてのファイル (*.*)|*.*");

    private void BrowsePurupuruPath_Click(object sender, RoutedEventArgs e)
        => Browse(PurupuruPathBox, "PuruPuruPNGTuber の run_local_server.bat を選択",
                  "バッチファイル (*.bat)|*.bat|すべてのファイル (*.*)|*.*");

    private static void Browse(TextBox target, string title, string filter)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = title,
            Filter = filter,
        };
        if (System.IO.File.Exists(target.Text))
        {
            dialog.InitialDirectory = System.IO.Path.GetDirectoryName(target.Text);
        }
        if (dialog.ShowDialog() == true)
        {
            target.Text = dialog.FileName;
        }
    }
}
