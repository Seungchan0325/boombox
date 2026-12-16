using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Boombox.Core;
using Xunit;

namespace Boombox.Tests;

/// <summary>
/// Checks the source files themselves: both languages have every string, and no Korean text is
/// left outside the resources (an English user would see it untranslated).
/// </summary>
public sealed partial class LocalizationTests
{
    private static readonly string Root = FindRoot();
    private static readonly Dictionary<string, string> Korean = LoadResources("ko-KR");
    private static readonly Dictionary<string, string> English = LoadResources("en-US");

    // Korean that is compared with server responses, so it must not be translated.
    private static readonly HashSet<string> ServerTextFiles = new(StringComparer.Ordinal)
    {
        "RendererParsers.cs",
        "CompositePremiumVerifier.cs",
        "PlaybackFailurePolicy.cs" // matches YouTube's localized playability reasons
    };

    private static readonly HashSet<string> ServerTextLiterals = new(StringComparer.Ordinal)
    {
        "ArtistDetailViewModel.cs:구독자",
        "ArtistDetailViewModel.cs:명"
    };

    [Fact]
    public void BothLanguagesHaveTheSameKeys()
    {
        Assert.Empty(Korean.Keys.Except(English.Keys));
        Assert.Empty(English.Keys.Except(Korean.Keys));
        Assert.Empty(Korean.Concat(English).Where(static e => string.IsNullOrWhiteSpace(e.Value)).Select(static e => e.Key));
    }

    [Fact]
    public void BothLanguagesUseTheSamePlaceholders()
    {
        static string Placeholders(string value)
            => string.Join(",", PlaceholderRegex().Matches(value).Select(static m => m.Value).Distinct().Order());

        Assert.Empty(Korean
            .Where(e => Placeholders(e.Value) != Placeholders(English[e.Key]))
            .Select(static e => e.Key));
    }

    [Fact]
    public void EnglishHasNoKoreanExceptTheLanguageName()
    {
        Assert.Equal(
            ["SettingsLanguageKorean.Content"],
            English.Where(static e => HangulRegex().IsMatch(e.Value)).Select(static e => e.Key));
    }

    [Fact]
    public void EveryKeyUsedInCodeExists()
    {
        var missing = new List<string>();
        foreach (var file in SourceFiles("*.cs"))
        {
            var text = File.ReadAllText(file);
            foreach (Match match in LocCallRegex().Matches(text))
            {
                // Every literal in the call, so both branches of a "a ? x : y" key are checked.
                foreach (Match literal in KeyLiteralRegex().Matches(match.Value))
                {
                    var key = literal.Groups[1].Value;
                    if (!English.ContainsKey(key))
                    {
                        missing.Add($"{Path.GetFileName(file)}: {key}");
                    }

                    if (match.Value.StartsWith("Loc.FormatCount", StringComparison.Ordinal) && !English.ContainsKey(key + "One"))
                    {
                        missing.Add($"{Path.GetFileName(file)}: {key}One");
                    }
                }
            }
        }

        Assert.Empty(missing);
    }

    [Fact]
    public void CodeHasNoKoreanText()
    {
        var found = new List<string>();
        foreach (var file in SourceFiles("*.cs"))
        {
            var name = Path.GetFileName(file);
            if (ServerTextFiles.Contains(name))
            {
                continue;
            }

            foreach (var line in File.ReadLines(file))
            {
                if (line.TrimStart().StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                var code = TrailingCommentRegex().Replace(line, string.Empty);
                found.AddRange(StringLiteralRegex().Matches(code)
                    .Select(static m => m.Groups[1].Value)
                    .Where(text => HangulRegex().IsMatch(text) && !ServerTextLiterals.Contains($"{name}:{text}"))
                    .Select(text => $"{name}: {text}"));
            }
        }

        Assert.Empty(found);
    }

    [Fact]
    public void XamlTextComesFromResources()
    {
        var problems = new List<string>();
        foreach (var file in SourceFiles("*.xaml"))
        {
            foreach (var element in XDocument.Load(file).Descendants())
            {
                var uid = element.Attribute(XName.Get("Uid", "http://schemas.microsoft.com/winfx/2006/xaml"))?.Value;
                var name = Path.GetFileName(file);
                if (uid is not null && !English.Keys.Any(k => k.StartsWith(uid + ".", StringComparison.Ordinal)))
                {
                    problems.Add($"{name}: x:Uid {uid} has no resources");
                }

                // Korean attribute values are only design-time text: the resource replaces them.
                foreach (var attribute in element.Attributes().Where(static a => HangulRegex().IsMatch(a.Value)))
                {
                    if (uid is null || !English.ContainsKey($"{uid}.{ResourceProperty(attribute.Name.LocalName)}"))
                    {
                        problems.Add($"{name}: {element.Name.LocalName} {attribute.Name.LocalName}=\"{attribute.Value}\"");
                    }
                }

                if (element.Nodes().OfType<XText>().Any(static t => HangulRegex().IsMatch(t.Value)))
                {
                    problems.Add($"{name}: text inside {element.Name.LocalName}");
                }
            }
        }

        Assert.Empty(problems);
    }

    [Theory]
    [InlineData("System", "", 0)]
    [InlineData("ko-KR", "ko-KR", 1)]
    [InlineData("en-us", "en-US", 2)]
    [InlineData("fr-FR", "", 0)]
    [InlineData(null, "", 0)]
    public void LanguageSettingMapsToOverrideAndIndex(string? setting, string tag, int index)
    {
        Assert.Equal(tag, AppLanguageSetting.ToOverrideTag(setting));
        Assert.Equal(index, AppLanguageSetting.IndexOf(setting));
    }

    [Fact]
    public void StartupCard_OffStateHasItsOwnDescription()
    {
        // QA: with the toggle off the card still said it "starts quietly in the tray".
        Assert.NotEqual(Korean["Startup_Enabled"], Korean["Startup_Disabled"]);
        Assert.NotEqual(English["Startup_Enabled"], English["Startup_Disabled"]);
        Assert.DoesNotContain("트레이", Korean["Startup_Disabled"], StringComparison.Ordinal);
        Assert.DoesNotContain("tray", English["Startup_Disabled"], StringComparison.OrdinalIgnoreCase);

        var service = File.ReadAllText(Path.Combine(Root, "Integration", "StartupTaskService.cs"));
        Assert.Contains("_ => new(true, false, true, Loc.Get(\"Startup_Disabled\"))", service, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryLanguageOptionHasItsOwnResources()
    {
        // AppLanguage reads App_LanguageTag to learn which language was loaded.
        foreach (var option in AppLanguageSetting.Options.Where(static o => o != AppLanguageSetting.System))
        {
            Assert.Equal(option, LoadResources(option)["App_LanguageTag"]);
        }
    }

    [Fact]
    public void StatsLoudnessLine_UsesTheSettingsName()
    {
        // TODO: the stats window said '음량 정규화' while Settings says '음량 평준화'.
        foreach (var strings in new[] { Korean, English })
        {
            Assert.StartsWith(strings["SettingsNormalizationCard.Header"] + ":", strings["Stats_LoudnessFormat"], StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false, false, "Stats_SourceStreaming")]
    [InlineData(true, false, "Stats_SourceCache")]
    [InlineData(true, true, "Stats_SourceOffline")]
    public void StatsSourceLine_IsTranslated(bool isLocalFile, bool isOffline, string expectedKey)
    {
        // TODO: a streamed track showed the internal type name ('출처: DirectHttp').
        Boombox.Core.Models.StreamSource source = isLocalFile
            ? new Boombox.Core.Models.LocalFileStreamSource(@"C:\x.webm", isOffline)
            : new Boombox.Core.Models.DirectHttpStreamSource(new Uri("https://example.com/a"));
        var key = Boombox.ViewModels.StreamSourceLabel.ResourceKey(source);
        Assert.Equal(expectedKey, key);
        Assert.True(Korean.ContainsKey(key));
        Assert.Equal(expectedKey, Boombox.ViewModels.StreamSourceLabel.ResourceKey(
            isLocalFile ? source : new Boombox.Core.Models.SabrUmpStreamSource(new Uri("https://example.com/s"))));
    }

    private static string ResourceProperty(string attribute)
        => attribute.StartsWith("AutomationProperties.", StringComparison.Ordinal)
            ? $"[using:Microsoft.UI.Xaml.Automation]{attribute}"
            : attribute.StartsWith("ToolTipService.", StringComparison.Ordinal)
                ? $"[using:Microsoft.UI.Xaml.Controls]{attribute}"
                : attribute;

    private static Dictionary<string, string> LoadResources(string language)
        => XDocument.Load(Path.Combine(Root, "Strings", language, "Resources.resw"))
            .Root!
            .Elements("data")
            .ToDictionary(static e => e.Attribute("name")!.Value, static e => e.Element("value")!.Value, StringComparer.Ordinal);

    private static IEnumerable<string> SourceFiles(string pattern)
    {
        string[] skipped = ["bin", "obj", "tests"];
        return Directory.EnumerateFiles(Root, pattern)
            .Concat(Directory.EnumerateDirectories(Root)
                .Where(d => !skipped.Contains(Path.GetFileName(d)) && !Path.GetFileName(d).StartsWith('.'))
                .SelectMany(d => Directory.EnumerateFiles(d, pattern, SearchOption.AllDirectories)));
    }

    private static string FindRoot([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));

    [GeneratedRegex(@"[가-힣]")]
    private static partial Regex HangulRegex();

    [GeneratedRegex(@"\{\d+\}")]
    private static partial Regex PlaceholderRegex();

    // Up to the first "," or ")" after the key expression.
    [GeneratedRegex(@"Loc\.(?:Get|Format|FormatCount)\([^,;]*")]
    private static partial Regex LocCallRegex();

    [GeneratedRegex(@"""([A-Z][A-Za-z0-9]*_[A-Za-z0-9]+)""")]
    private static partial Regex KeyLiteralRegex();

    [GeneratedRegex(@"""((?:[^""\\]|\\.)*)""")]
    private static partial Regex StringLiteralRegex();

    [GeneratedRegex(@"\s//\s.*$")]
    private static partial Regex TrailingCommentRegex();
}
