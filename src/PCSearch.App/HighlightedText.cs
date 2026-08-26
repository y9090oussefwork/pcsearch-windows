using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using PCSearch.Core.Models;

namespace PCSearch.App;

public static class HighlightedText
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text",
        typeof(string),
        typeof(HighlightedText),
        new PropertyMetadata(null, OnTextChanged));

    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);
    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);

    private static void OnTextChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs args)
    {
        if (dependencyObject is not TextBlock textBlock)
        {
            return;
        }

        textBlock.Inlines.Clear();
        string value = args.NewValue as string ?? string.Empty;
        int offset = 0;
        while (offset < value.Length)
        {
            int open = value.IndexOf(SearchSnippetMarkers.MatchStart, offset);
            if (open < 0)
            {
                textBlock.Inlines.Add(new Run(value[offset..]));
                break;
            }

            if (open > offset)
            {
                textBlock.Inlines.Add(new Run(value[offset..open]));
            }

            int close = value.IndexOf(SearchSnippetMarkers.MatchEnd, open + 1);
            if (close < 0)
            {
                textBlock.Inlines.Add(new Run(value[open..]));
                break;
            }

            var match = new Run(value[(open + 1)..close]) { FontWeight = FontWeights.SemiBold };
            match.SetResourceReference(TextElement.ForegroundProperty, "InkBrush");
            textBlock.Inlines.Add(match);
            offset = close + 1;
        }
    }
}
