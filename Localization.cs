using System.Globalization;

namespace TrayMonitor;

internal enum AppLanguage
{
    System,
    Russian,
    English,
}

/// <summary>Two-language UI localization (Russian / English) with Windows-language auto-detection.</summary>
internal static class Loc
{
    private static volatile bool _english = true;

    public static bool IsEnglish => _english;

    public static void SetLanguage(AppLanguage language)
    {
        _english = language switch
        {
            AppLanguage.Russian => false,
            AppLanguage.English => true,
            _ => !string.Equals(
                CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
                "ru",
                StringComparison.OrdinalIgnoreCase),
        };
    }

    public static string L(string russian, string english) => _english ? english : russian;
}
