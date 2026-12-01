namespace Boombox.Core;

/// <summary>Values of <c>AppSettings.Language</c>: "System" or the tag of a Strings folder.</summary>
public static class AppLanguageSetting
{
    public const string System = "System";

    /// <summary>Same order as the ComboBox items in SettingsPage.xaml.</summary>
    public static IReadOnlyList<string> Options { get; } = new[] { System, "ko-KR", "en-US" };

    /// <summary>Unknown values (a hand-edited or newer settings.json) follow the system.</summary>
    public static string Normalize(string? setting)
        => Options.FirstOrDefault(o => string.Equals(o, setting, StringComparison.OrdinalIgnoreCase)) ?? System;

    /// <summary>The PrimaryLanguageOverride value: empty means no override.</summary>
    public static string ToOverrideTag(string? setting)
    {
        var normalized = Normalize(setting);
        return normalized == System ? string.Empty : normalized;
    }

    public static int IndexOf(string? setting)
    {
        var normalized = Normalize(setting);
        for (var i = 0; i < Options.Count; i++)
        {
            if (Options[i] == normalized)
            {
                return i;
            }
        }

        return 0;
    }
}
