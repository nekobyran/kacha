using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Globalization;
using Windows.Media.SpeechRecognition;

namespace ScreenshotCat.Services;

internal sealed class AnnotationInputAssistant
{
    private static readonly string[] Phrases =
    [
        "文字需要修改", "文字错别字", "文字对齐", "字体大小", "颜色需要调整",
        "位置需要调整", "间距需要调整", "图片需要替换", "按钮无法点击", "链接无法打开",
        "显示不完整", "请确认内容", "请补充说明", "建议优化", "已完成"
    ];

    private readonly TextBox _input;
    private readonly Button _voiceButton;
    private readonly TextBlock _status;
    private readonly StackPanel _suggestions;
    private int _version;

    public AnnotationInputAssistant(TextBox input, Button voiceButton, TextBlock status, StackPanel suggestions)
    {
        _input = input;
        _voiceButton = voiceButton;
        _status = status;
        _suggestions = suggestions;
        _input.TextChanged += (_, _) => UpdateSuggestions();
        _voiceButton.Click += VoiceButton_Click;
        UpdateSuggestions();
    }

    public void Reset()
    {
        _version++;
        _recognizer?.Dispose();
        _status.Text = string.Empty;
        UpdateSuggestions();
    }

    private void UpdateSuggestions()
    {
        _suggestions.Children.Clear();
        var query = _input.Text.Trim();
        foreach (var phrase in Phrases.Where(phrase => query.Length == 0 ||
                     phrase.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     query.Contains(phrase, StringComparison.OrdinalIgnoreCase)).Take(3))
        {
            var button = new Button { Content = phrase, Padding = new Thickness(7, 3, 7, 3), FontSize = 12 };
            button.Click += (_, _) =>
            {
                _input.Text = phrase;
                _input.Focus(FocusState.Programmatic);
                _input.SelectionStart = _input.Text.Length;
            };
            _suggestions.Children.Add(button);
        }
    }

    private static bool _voiceConsent;
    private SpeechRecognizer? _recognizer;

    private async void VoiceButton_Click(object sender, RoutedEventArgs e)
    {
        var version = _version;
        _voiceButton.IsEnabled = false;
        try
        {
            if (!_voiceConsent)
            {
                var consent = await AnnotationDialogs.ShowAsync(_input.XamlRoot, "允许使用语音输入吗？",
                    "点击同意后，本次运行中可在批注框使用麦克风。Windows 在线听写会将语音发送给微软进行识别。你也可以继续打字。",
                    "同意并听写", "暂不开启");
                if (version != _version || consent != ContentDialogResult.Primary) return;
                _voiceConsent = true;
            }

            _status.Text = "正在准备语音输入…";
            using var recognizer = new SpeechRecognizer(new Language("zh-CN"));
            _recognizer = recognizer;
            recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "dictation"));
            var compilation = await recognizer.CompileConstraintsAsync();
            if (version != _version) return;
            if (compilation.Status != SpeechRecognitionResultStatus.Success)
            {
                await OfferSettingsAsync("中文听写无法启动（" + compilation.Status + "）。请检查已安装的中文语音包。", "speech");
                return;
            }

            _status.Text = "正在聆听，请说出批注…";
            var result = await recognizer.RecognizeAsync();
            if (version != _version) return;
            if (result.Status != SpeechRecognitionResultStatus.Success)
            {
                _status.Text = $"未识别到语音（{result.Status}），请重试。";
                return;
            }
            var start = _input.SelectionStart;
            _input.Text = _input.Text.Remove(start, _input.SelectionLength).Insert(start, result.Text);
            _input.SelectionStart = start + result.Text.Length;
            _input.Focus(FocusState.Programmatic);
            _status.Text = string.Empty;
        }
        catch (Exception error) when (version == _version)
        {
            var code = unchecked((uint)error.HResult);
            if (code == 0x80045509)
                await OfferSettingsAsync("Windows 尚未允许在线听写。请在系统设置中开启在线语音识别，再回来点击语音输入。", "privacy-speech");
            else if (code == 0x80070005)
                await OfferSettingsAsync("Windows 拒绝了麦克风访问。请允许桌面应用访问麦克风，再回来点击语音输入。", "privacy-microphone");
            else
                await OfferSettingsAsync($"听写启动失败（0x{code:X8}）。请检查中文语音包和语音识别设置。也可以在输入框按 Win + H。", "speech");
        }
        catch (Exception) when (version != _version)
        {
            // The draft was closed while Windows was processing recognition.
        }
        finally
        {
            _recognizer = null;
            _voiceButton.IsEnabled = true;
        }
    }

    private async Task OfferSettingsAsync(string message, string page)
    {
        _status.Text = message;
        var choice = await AnnotationDialogs.ShowAsync(_input.XamlRoot, "语音输入需要系统授权或设置",
            message, "打开系统设置", "继续打字");
        if (choice != ContentDialogResult.Primary) return;
        if (!await Windows.System.Launcher.LaunchUriAsync(new Uri($"ms-settings:{page}")))
            _status.Text = "无法打开设置，请在 Windows 设置中搜索麦克风或语音。";
    }
}
