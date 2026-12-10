using System.Globalization;
using Microsoft.UI.Xaml;
using global::Windows.System.UserProfile;

namespace Takt.Windows.Localization;

internal static class AppLanguage
{
    private static readonly CultureInfo SystemLanguage = ReadSystemLanguage();
    internal static CultureInfo Culture { get; private set; } = SystemLanguage;
    internal static bool IsRussian => Culture.TwoLetterISOLanguageName == "ru";
    internal static string Normalize(string? choice) => choice is "en" or "ru" ? choice : "system";

    private static CultureInfo ReadSystemLanguage()
    {
        var tag = GlobalizationPreferences.Languages.FirstOrDefault();
        var culture = tag is null ? CultureInfo.CurrentUICulture : CultureInfo.GetCultureInfo(tag);
        return culture.TwoLetterISOLanguageName == "ru" ? CultureInfo.GetCultureInfo("ru-RU") :
               culture.TwoLetterISOLanguageName == "en" ? culture : CultureInfo.GetCultureInfo("en-US");
    }

    internal static void Apply(string choice)
    {
        Culture = Normalize(choice) switch
        {
            "ru" => CultureInfo.GetCultureInfo("ru-RU"),
            "en" => CultureInfo.GetCultureInfo("en-US"),
            _ => SystemLanguage
        };
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = Culture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = Culture;
        // The Windows App SDK resource manager also serves unpackaged WinUI applications.
        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = Culture.Name;
        if (Application.Current?.Resources.TryGetValue("UiLabels", out var resource) == true && resource is LocalizedLabels labels)
            labels.Refresh();
    }
}
