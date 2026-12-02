using System.Text.Json;

namespace Boombox.InnerTube.Streaming;

/// <summary>
/// The signature and n snippets extracted from one player script, saved next to the cached
/// scripts. A later start prepares the decipherer from this small file instead of reading and
/// parsing the 2.7 MB base.js again (hundreds of milliseconds and ~100 MB of short-lived memory).
/// </summary>
internal static class DecipherSnippetCache
{
    public sealed record Entry(
        int ExtractorVersion,
        string ScriptHash,
        int SourceLength,
        int SignatureTimestamp,
        string SigSnippet,
        string NSnippet);

    // A snippet is a few tens of KB; anything far bigger isn't one of ours.
    private const long MaxFileBytes = 4 * 1024 * 1024;

    public static string FilePath(string scriptsDir, string hash) => Path.Combine(scriptsDir, $"decipher_{hash}.json");

    /// <summary>
    /// The saved snippets for <paramref name="hash"/>, or null when there are none, the file is
    /// damaged, or it was written by another extractor version (whose output may differ).
    /// </summary>
    public static Entry? Read(string scriptsDir, string hash, int extractorVersion)
    {
        try
        {
            var path = FilePath(scriptsDir, hash);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFileBytes)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetInt(root, "extractorVersion", out var version) || version != extractorVersion ||
                !TryGetString(root, "scriptHash", out var scriptHash) || !string.Equals(scriptHash, hash, StringComparison.Ordinal) ||
                !TryGetInt(root, "sourceLength", out var sourceLength) || sourceLength <= 0 ||
                !TryGetInt(root, "signatureTimestamp", out var sts) ||
                !TryGetString(root, "sigSnippet", out var sig) || !sig.Contains(AcornimaJintDecipher.SigFunctionName, StringComparison.Ordinal) ||
                !TryGetString(root, "nSnippet", out var n) || !n.Contains(AcornimaJintDecipher.NFunctionName, StringComparison.Ordinal))
            {
                return null;
            }

            return new Entry(version, scriptHash, sourceLength, sts, sig, n);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void Write(string scriptsDir, Entry entry)
    {
        try
        {
            Directory.CreateDirectory(scriptsDir);
            var path = FilePath(scriptsDir, entry.ScriptHash);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var stream = File.Create(temp))
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("extractorVersion", entry.ExtractorVersion);
                writer.WriteString("scriptHash", entry.ScriptHash);
                writer.WriteNumber("sourceLength", entry.SourceLength);
                writer.WriteNumber("signatureTimestamp", entry.SignatureTimestamp);
                writer.WriteString("sigSnippet", entry.SigSnippet);
                writer.WriteString("nSnippet", entry.NSnippet);
                writer.WriteEndObject();
            }

            // Renamed into place, so a crash mid-write never leaves a half file to be trusted.
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only an optimisation: without it the next start parses base.js.
        }
    }

    public static void Delete(string scriptsDir, string hash)
    {
        try
        {
            File.Delete(FilePath(scriptsDir, hash));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Replaced by the next successful extraction anyway.
        }
    }

    /// <summary>Removes snippet files whose player script is no longer cached.</summary>
    public static void PruneOrphans(string scriptsDir)
    {
        try
        {
            foreach (var file in new DirectoryInfo(scriptsDir).GetFiles("decipher_*.json"))
            {
                var hash = file.Name["decipher_".Length..^".json".Length];
                if (!File.Exists(PlayerScriptMemo.ScriptPath(scriptsDir, hash)))
                {
                    try { file.Delete(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Non-fatal cache cleanup.
        }
    }

    private static bool TryGetInt(JsonElement root, string name, out int value)
    {
        value = 0;
        return root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out value);
    }

    private static bool TryGetString(JsonElement root, string name, out string value)
    {
        value = string.Empty;
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = prop.GetString() ?? string.Empty;
        return value.Length > 0;
    }
}
