using System.Globalization;
using Windows.Globalization;

namespace Boombox.Core;

/// <summary>
/// The display language setting. It's applied once, at startup: changing the override while the
/// app runs would mix languages, because pages loaded later would use the new one.
/// </summary>
public static class AppLanguage
{
    /// <summary>The setting this process started with.</summary>
    public static string AppliedSetting { get; private set; } = AppLanguageSetting.System;

    /// <summary>Call before anything loads a resource.</summary>
    public static void ApplyAtStartup(string? setting)
    {
        AppliedSetting = AppLanguageSetting.Normalize(setting);
        try
        {
            // Windows keeps the override between sessions, so "System" has to clear it. Don't use
            // Microsoft.Windows.Globalization here: its getter returns "" in a new process even
            // when an override is saved, so the check below would never clear it.
            var tag = AppLanguageSetting.ToOverrideTag(AppliedSetting);
            if (!string.Equals(ApplicationLanguages.PrimaryLanguageOverride, tag, StringComparison.OrdinalIgnoreCase))
            {
                ApplicationLanguages.PrimaryLanguageOverride = tag;
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write("Loc", $"Language override failed: {ex.Message}");
        }

        try
        {
            // Follow the resources that were actually chosen, so InnerTube's "hl" and the sign-in
            // window use the same language as the app. Number and date formats (CurrentCulture)
            // stay with the Windows region settings.
            var culture = CultureInfo.GetCultureInfo(Loc.Get("App_LanguageTag"));
            CultureInfo.DefaultThreadCurrentUICulture = culture;
            CultureInfo.CurrentUICulture = culture;
        }
        catch (CultureNotFoundException ex)
        {
            DiagLog.Write("Loc", $"UI culture not set: {ex.Message}");
        }
    }
}
