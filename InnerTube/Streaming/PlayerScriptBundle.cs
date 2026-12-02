namespace Boombox.InnerTube.Streaming;

/// <summary>
/// One player script version. It doesn't hold the 2.7 MB script text: the decipherer reads it
/// through <see cref="LoadSource"/> only when it has to parse it, and lets it go afterwards.
/// </summary>
public sealed class PlayerScriptBundle
{
    private readonly Func<string> _loadSource;

    /// <param name="sourceLength">Length of the script text, which tells a re-downloaded file apart.</param>
    /// <param name="loadSource">Reads the script text; throws InvalidOperationException if it can't.</param>
    /// <param name="snippetCacheDirectory">Where the extracted snippets are kept between runs; null for none.</param>
    /// <param name="bypassSnippetCache">Parse instead of trusting saved snippets (a forced refresh).</param>
    public PlayerScriptBundle(
        string scriptHash,
        int signatureTimestamp,
        int sourceLength,
        Func<string> loadSource,
        string? snippetCacheDirectory = null,
        bool bypassSnippetCache = false)
    {
        ScriptHash = scriptHash;
        SignatureTimestamp = signatureTimestamp;
        SourceLength = sourceLength;
        _loadSource = loadSource;
        SnippetCacheDirectory = snippetCacheDirectory;
        BypassSnippetCache = bypassSnippetCache;
    }

    /// <summary>A script already in memory, which this bundle then keeps alive (tests, tools).</summary>
    public PlayerScriptBundle(string scriptHash, int signatureTimestamp, string scriptSource, string? snippetCacheDirectory = null)
        : this(scriptHash, signatureTimestamp, scriptSource.Length, () => scriptSource, snippetCacheDirectory)
    {
    }

    public string ScriptHash { get; }

    public int SignatureTimestamp { get; }

    public int SourceLength { get; }

    public string? SnippetCacheDirectory { get; }

    public bool BypassSnippetCache { get; }

    public string LoadSource() => _loadSource();
}
