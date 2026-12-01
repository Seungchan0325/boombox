namespace Boombox.Core;

/// <summary>
/// Stands in for Core/Loc.cs, which needs the Windows App SDK. Returns the key, so tests of
/// linked code don't depend on a language.
/// </summary>
public static class Loc
{
    public static string Get(string key) => key;

    public static string Format(string key, params object?[] args) => $"{key}({string.Join(", ", args)})";
}
