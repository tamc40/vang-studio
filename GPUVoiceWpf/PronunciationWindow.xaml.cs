using System.Windows;
using System.Windows.Controls;

namespace GPUVoiceWpf;

public partial class PronunciationWindow : Window
{
    private readonly IReadOnlyList<string> _engineTexts;
    public IReadOnlyList<PronunciationRule> ResultRules { get; private set; } = Array.Empty<PronunciationRule>();

    public PronunciationWindow(IReadOnlyList<string> engineTexts, IReadOnlyList<PronunciationRule> rules)
    {
        _engineTexts = engineTexts;
        InitializeComponent();
        RulesBox.Text = string.Join(Environment.NewLine, rules.Select(x => $"{x.Written} => {x.Spoken}"));
        UpdatePreview();
    }

    private void Rules_Changed(object sender, TextChangedEventArgs e)
    {
        if (PreviewBox is not null) UpdatePreview();
    }

    private void UpdatePreview()
    {
        try
        {
            ResultRules = PronunciationNormalizer.ParseRules(RulesBox.Text);
            PreviewBox.Text = string.Join(Environment.NewLine + Environment.NewLine,
                _engineTexts.Select((text, index) => $"{index + 1}. {PronunciationNormalizer.Apply(text, ResultRules)}"));
            ErrorText.Text = "";
            SaveButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
            SaveButton.IsEnabled = false;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
