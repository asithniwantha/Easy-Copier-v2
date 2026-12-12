using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace EasyCopier.Features.Library.Details;

/// <summary>
/// User control displaying detailed information, system requirements, and folder contents for a game entry in a flyout.
/// </summary>
public sealed partial class GameDetailsFlyout : UserControl
{
    /// <summary>Gets the <see cref="GameDetailsViewModel"/> backing this details view.</summary>
    public GameDetailsViewModel ViewModel { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="GameDetailsFlyout"/> class.
    /// </summary>
    public GameDetailsFlyout(GameDetailsViewModel viewModel, string formattedSysReqText, string folderPath)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        PopulateSysReqs(formattedSysReqText);
        Unloaded += (_, _) => ViewModel.CancelFolderLoad();
        _ = ViewModel.LoadFolderContentsAsync(folderPath);
    }

    private void PopulateSysReqs(string formattedText)
    {
        SysReqTextBlock.Blocks.Clear();
        SysReqTextBlock.Blocks.Add(CreateColoredParagraph(formattedText));
    }

    private static Paragraph CreateColoredParagraph(string text)
    {
        Paragraph paragraph = new();
        Brush? accentBrush = ResolveThemeBrush("AccentTextFillColorPrimaryBrush");
        Brush? secondaryBrush = ResolveThemeBrush("TextFillColorSecondaryBrush");

        if (string.IsNullOrWhiteSpace(text))
        {
            Run emptyRun = new()
            {
                Text = "System requirements not available.\n",
                FontStyle = Windows.UI.Text.FontStyle.Italic
            };
            if (secondaryBrush is not null)
            {
                emptyRun.Foreground = secondaryBrush;
            }

            paragraph.Inlines.Add(emptyRun);
            return paragraph;
        }

        string[] lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);
        string[] specPrefixes = ["CPU:", "GPU:", "RAM:", "Storage:", "OS:"];

        foreach (string line in lines)
        {
            string? prefix = specPrefixes.FirstOrDefault(p => line.StartsWith(p, StringComparison.Ordinal));
            if (prefix is not null)
            {
                Run labelRun = new() { Text = prefix, FontWeight = FontWeights.SemiBold };
                if (accentBrush is not null)
                {
                    labelRun.Foreground = accentBrush;
                }

                paragraph.Inlines.Add(labelRun);
                paragraph.Inlines.Add(new Run { Text = line[prefix.Length..] + "\n" });
            }
            else if (line.StartsWith("Minimum:", StringComparison.Ordinal))
            {
                paragraph.Inlines.Add(new Run { Text = "Minimum:", FontWeight = FontWeights.Bold });
                paragraph.Inlines.Add(new Run { Text = line[8..] + "\n" });
            }
            else if (line.StartsWith("Recommended:", StringComparison.Ordinal))
            {
                paragraph.Inlines.Add(new Run { Text = "Recommended:", FontWeight = FontWeights.Bold });
                paragraph.Inlines.Add(new Run { Text = line[12..] + "\n" });
            }
            else
            {
                paragraph.Inlines.Add(new Run { Text = line + "\n" });
            }
        }

        return paragraph;
    }

    private static Brush? ResolveThemeBrush(string key) =>
        Application.Current?.Resources?.TryGetValue(key, out object? resource) == true && resource is Brush brush
            ? brush
            : null;
}

