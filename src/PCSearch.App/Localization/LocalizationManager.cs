using System.Globalization;
using System.Windows;
using System.Windows.Markup;

namespace PCSearch.App.Localization;

public sealed record LanguageOption(string Code, string DisplayName);

public static class LocalizationManager
{
    private const string ResourcePrefix = "Resources/Strings.";
    private static string _currentLanguage = "en";

    public static event EventHandler? LanguageChanged;

    public static IReadOnlyList<LanguageOption> Languages { get; } =
    [
        new("en", "English"),
        new("ar", "العربية"),
    ];

    public static string CurrentLanguage => _currentLanguage;
    public static bool IsRightToLeft => string.Equals(_currentLanguage, "ar", StringComparison.OrdinalIgnoreCase);

    public static string NormalizeLanguage(string? language) =>
        !string.IsNullOrWhiteSpace(language) && language.StartsWith("ar", StringComparison.OrdinalIgnoreCase)
            ? "ar"
            : "en";

    public static void ApplyLanguage(string? language)
    {
        string normalized = NormalizeLanguage(language);
        Application? application = Application.Current;
        if (application is null)
        {
            _currentLanguage = normalized;
            return;
        }

        var dictionary = new ResourceDictionary
        {
            Source = new Uri($"{ResourcePrefix}{normalized}.xaml", UriKind.Relative),
        };
        var dictionaries = application.Resources.MergedDictionaries;
        int existingIndex = -1;
        for (int index = 0; index < dictionaries.Count; index++)
        {
            string? source = dictionaries[index].Source?.OriginalString;
            if (source?.Contains(ResourcePrefix, StringComparison.OrdinalIgnoreCase) == true)
            {
                existingIndex = index;
                break;
            }
        }

        if (existingIndex >= 0)
        {
            dictionaries[existingIndex] = dictionary;
        }
        else
        {
            dictionaries.Insert(0, dictionary);
        }

        _currentLanguage = normalized;
        CultureInfo culture = CultureInfo.GetCultureInfo(normalized == "ar" ? "ar-EG" : "en-US");
        CultureInfo.CurrentUICulture = culture;
        FlowDirection direction = IsRightToLeft ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        XmlLanguage xmlLanguage = XmlLanguage.GetLanguage(culture.IetfLanguageTag);
        foreach (Window window in application.Windows)
        {
            window.FlowDirection = direction;
            window.Language = xmlLanguage;
        }

        LanguageChanged?.Invoke(null, EventArgs.Empty);
    }

    public static string Text(string key)
    {
        object? value = Application.Current?.TryFindResource(key);
        return value?.ToString() ?? key;
    }

    public static string Format(string key, params object?[] values) =>
        string.Format(CultureInfo.CurrentCulture, Text(key), values);
}
