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

    private async void VoiceButton_Click(object sender, RoutedEventArgs e)
    {
        var version = _version;
        _voiceButton.IsEnabled = false;
        _status.Text = "正在准备语音输入…";
        try
        {
            using var recognizer = new SpeechRecognizer(new Language("zh-CN"));
            recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "dictation"));
            var compilation = await recognizer.CompileConstraintsAsync();
            if (version != _version) return;
            if (compilation.Status != SpeechRecognitionResultStatus.Success)
            {
                _status.Text = "语音输入不可用，请检查 Windows 语音设置。";
                return;
            }

            _status.Text = "正在聆听，请说出批注…";
            var result = await recognizer.RecognizeAsync();
            if (version != _version) return;
            if (result.Status == SpeechRecognitionResultStatus.Success)
            {
                var start = _input.SelectionStart;
                _input.Text = _input.Text.Remove(start, _input.SelectionLength).Insert(start, result.Text);
                _input.SelectionStart = start + result.Text.Length;
                _input.Focus(FocusState.Programmatic);
                _status.Text = string.Empty;
            }
            else
            {
                _status.Text = "未识别到语音，请重试。";
            }
        }
        catch (Exception)
        {
            if (version == _version)
                _status.Text = "语音输入不可用，请检查麦克风权限和 Windows 语音设置。";
        }
        finally
        {
            _voiceButton.IsEnabled = true;
        }
    }
}
