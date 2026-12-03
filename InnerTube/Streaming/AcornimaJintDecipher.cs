using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Acornima;
using Acornima.Ast;
using Jint;

namespace Boombox.InnerTube.Streaming;

/// <summary>
/// Pure C# YouTube base.js decipherer using Acornima's full ECMAScript parser to index the player IIFE's
/// top-level symbol table once per script version, then extracting minimal dependency closures for both
/// signatureCipher and n-parameter transforms into a zero-CLR Jint sandbox.
/// </summary>
public sealed partial class AcornimaJintDecipher
{
    private static readonly HashSet<string> JsBuiltIns = new(StringComparer.Ordinal)
    {
        "Array", "Object", "String", "Number", "Boolean", "Math", "Date", "RegExp", "Error", "TypeError",
        "RangeError", "SyntaxError", "Map", "Set", "WeakMap", "WeakSet", "JSON", "Promise", "Symbol",
        "Int8Array", "Uint8Array", "Int32Array", "Uint32Array", "Float64Array", "BigInt",
        "parseInt", "parseFloat", "isNaN", "isFinite", "decodeURI", "decodeURIComponent",
        "encodeURI", "encodeURIComponent", "escape", "unescape", "undefined", "NaN", "Infinity",
        "arguments", "this", "window", "globalThis", "self", "console", "g"
    };

    // n-parameter results repeat within a session but the set of inputs is unbounded.
    private const int MaxNCacheEntries = 512;

    /// <summary>
    /// Version of the snippet extraction. Raise it whenever the snippets built from the same
    /// base.js would differ, so snippets saved by an older build are parsed again.
    /// </summary>
    internal const int ExtractorVersion = 1;

    internal const string SigFunctionName = "__boombox_decipher_sig";
    internal const string NFunctionName = "__boombox_transform_n";

    private readonly ConcurrentDictionary<string, string> _nCache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _compileLock = new(1, 1);

    /// <summary>The prepared snippets for one base.js, published as a single immutable reference.</summary>
    /// <param name="FromSnippetCache">Read from the saved snippets instead of parsed in this process.</param>
    private sealed record PreparedScript(
        string ScriptHash,
        int SourceLength,
        string? SigSnippet,
        string? NSnippet,
        bool FromSnippetCache)
    {
        // The length too: a file re-downloaded under the same hash (the old one was damaged) is parsed again.
        public bool IsFor(PlayerScriptBundle bundle)
            => SourceLength == bundle.SourceLength &&
               string.Equals(ScriptHash, bundle.ScriptHash, StringComparison.Ordinal);

        public SandboxedFunction? Sig { get; } = SigSnippet is null ? null : new(SigSnippet, SigFunctionName);

        public SandboxedFunction? N { get; } = NSnippet is null ? null : new(NSnippet, NFunctionName);

        public bool HasEngine => Sig?.HasEngine == true || N?.HasEngine == true;

        public void ReleaseEngines()
        {
            Sig?.Reset();
            N?.Reset();
        }
    }

    /// <summary>
    /// One snippet loaded into a sandboxed engine, kept for later calls instead of being parsed and
    /// run again each time. Calls are serialized (an engine isn't thread-safe), each starts with
    /// fresh limits, and an engine that throws is replaced on the next call.
    /// </summary>
    internal sealed class SandboxedFunction(string snippet, string functionName)
    {
        private readonly Lock _gate = new();
        private Engine? _engine;

        /// <summary>Whether an engine is loaded right now.</summary>
        public bool HasEngine
        {
            get
            {
                lock (_gate)
                {
                    return _engine is not null;
                }
            }
        }

        /// <summary>
        /// Builds the engine and loads the snippet without calling the function in it, so the first
        /// real call doesn't pay for it. With <paramref name="sample"/>, the function also runs once
        /// on it in a separate, discarded engine, which compiles the interpreter's call paths
        /// without leaving any state in this one. Failures are left for the real call to report.
        /// </summary>
        /// <returns>True when this call built the engine.</returns>
        public bool Warm(string? sample = null)
        {
            lock (_gate)
            {
                if (_engine is not null)
                {
                    return false;
                }

                try
                {
                    LoadLocked();
                }
                catch (Exception)
                {
                    ResetLocked();
                    return false;
                }
            }

            if (sample is not null)
            {
                try
                {
                    using var scratch = CreateSandboxedEngine();
                    scratch.Execute(snippet);
                    scratch.Invoke(functionName, sample);
                }
                catch (Exception)
                {
                    // Only a warm-up.
                }
            }

            return true;
        }

        public string Invoke(string argument)
        {
            lock (_gate)
            {
                try
                {
                    var engine = _engine ?? LoadLocked();

                    // Jint 4 already resets the limits per Invoke; done here too so a reused engine
                    // never runs on a used-up statement or time budget.
                    engine.Constraints.Reset();
                    return engine.Invoke(functionName, argument).AsString();
                }
                catch
                {
                    ResetLocked();
                    throw;
                }
            }
        }

        /// <summary>Drops the engine; the next call starts from a fresh one.</summary>
        public void Reset()
        {
            lock (_gate)
            {
                ResetLocked();
            }
        }

        private Engine LoadLocked()
        {
            var engine = CreateSandboxedEngine();
            try
            {
                engine.Execute(snippet);
            }
            catch
            {
                engine.Dispose();
                throw;
            }

            _engine = engine;
            return engine;
        }

        private void ResetLocked()
        {
            _engine?.Dispose();
            _engine = null;
        }
    }

    /// <summary>Gets the script ready now, so the first playback doesn't wait for it.</summary>
    /// <returns>
    /// True when this call parsed base.js; false when it was already prepared or the saved
    /// snippets were used.
    /// </returns>
    public bool Prepare(PlayerScriptBundle bundle)
    {
        EnsurePrepared(bundle, out var parsed);
        return parsed;
    }

    /// <summary>
    /// Drops the script engines (and the snippet syntax trees they hold) while the app sits in the
    /// tray. The snippets stay; the next decipher builds an engine again in a few milliseconds.
    /// </summary>
    public void ReleaseEngines()
    {
        var slots = Volatile.Read(ref _prepared);
        slots.Newest?.ReleaseEngines();
        slots.Older?.ReleaseEngines();
    }

    /// <summary>
    /// Builds the engines of the newest prepared script ahead of the first playback (loading Jint
    /// and the snippets takes ~100 ms on a cold start). Does nothing when no script is prepared.
    /// </summary>
    /// <returns>True when an engine was built.</returns>
    public bool WarmEngines()
    {
        if (Volatile.Read(ref _prepared).Newest is not { } newest)
        {
            return false;
        }

        var built = newest.Sig?.Warm(SigSample) == true;
        built |= newest.N?.Warm(NSample) == true;
        return built;
    }

    /// <summary>Whether any prepared script has an engine loaded (tests and diagnostics).</summary>
    internal bool HasLoadedEngines
    {
        get
        {
            var slots = Volatile.Read(ref _prepared);
            return slots.Newest?.HasEngine == true || slots.Older?.HasEngine == true;
        }
    }

    /// <summary>The two most recently prepared scripts, newest first.</summary>
    private sealed record PreparedSlots(PreparedScript? Newest, PreparedScript? Older)
    {
        public PreparedScript? Find(PlayerScriptBundle bundle)
            => Newest?.IsFor(bundle) == true ? Newest : Older?.IsFor(bundle) == true ? Older : null;
    }

    // Read lock-free by every decipher call; replaced whole under _compileLock. Two scripts are
    // kept so that a stream resolved with the previous script (a prefetched next song, a retry)
    // doesn't throw away the new one and parse megabytes again, back and forth.
    private PreparedSlots _prepared = new(null, null);

    public string DecipherSignature(PlayerScriptBundle bundle, string encryptedSignature)
    {
        var prepared = EnsurePrepared(bundle);
        try
        {
            return InvokeSignature(prepared, encryptedSignature);
        }
        catch (Exception ex) when (prepared.FromSnippetCache && ex is not OperationCanceledException)
        {
            // Saved snippets that don't work (damaged, or not what this build extracts): parse
            // base.js as on a first run and try once more.
            Boombox.Core.DiagLog.Write("Decipher", $"Saved signature snippet failed ({ex.Message}); parsing {bundle.ScriptHash} again");
            return InvokeSignature(Reparse(bundle), encryptedSignature);
        }
    }

    private static string InvokeSignature(PreparedScript prepared, string encryptedSignature)
    {
        var sig = prepared.Sig
            ?? throw new InvalidOperationException("Could not locate signature decipher function in player base.js.");
        return sig.Invoke(encryptedSignature);
    }

    public string TransformNParameter(PlayerScriptBundle bundle, string nValue)
    {
        var cacheKey = $"{bundle.ScriptHash}:{nValue}";
        if (_nCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var prepared = EnsurePrepared(bundle);
        var transformed = TryTransformN(prepared, nValue);
        if (transformed is null && prepared.FromSnippetCache)
        {
            Boombox.Core.DiagLog.Write("Decipher", $"Saved n snippet failed; parsing {bundle.ScriptHash} again");
            try
            {
                transformed = TryTransformN(Reparse(bundle), nValue);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Boombox.Core.DiagLog.Write("Decipher", $"Parsing {bundle.ScriptHash} again failed: {ex.Message}");
            }
        }

        if (transformed is null)
        {
            return nValue;
        }

        if (_nCache.Count >= MaxNCacheEntries)
        {
            _nCache.Clear();
        }

        _nCache[cacheKey] = transformed;
        return transformed;
    }

    /// <summary>Runs the n transform; null when it is missing, throws or reports an error.</summary>
    private static string? TryTransformN(PreparedScript prepared, string nValue)
    {
        var nSnippet = prepared.NSnippet;
        if (string.IsNullOrEmpty(nSnippet) || prepared.N is not { } nFunction)
        {
            Boombox.Core.DiagLog.Write("Decipher", "nEvalSnippet is NULL (pattern did not match)");
            return null;
        }

        try
        {
            var transformed = nFunction.Invoke(nValue);
            Boombox.Core.DiagLog.Write("Decipher", $"n transform: '{nValue}' -> '{transformed}' (snippetLen={nSnippet.Length})");
            if (string.IsNullOrEmpty(transformed) ||
                transformed.StartsWith("enhanced_except_", StringComparison.Ordinal))
            {
                // The script caught an error inside itself; its state may be off, so start the
                // next call from a fresh engine.
                nFunction.Reset();
                return null;
            }

            return transformed;
        }
        catch (Jint.Runtime.JavaScriptException jex)
        {
            Boombox.Core.DiagLog.Write("Decipher", $"n transform FAILED: {jex.Message} | Stack: {jex.JavaScriptStackTrace}");
#if DEBUG && WINDOWS
            try
            {
                var dumpPath = Path.Combine(Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path, "n_snippet.js");
                File.WriteAllText(dumpPath, nSnippet);
            }
            catch { }
#endif
        }
        catch (Exception ex)
        {
            Boombox.Core.DiagLog.Write("Decipher", $"n transform FAILED: {ex.GetType().Name}: {ex.Message}");
        }

        return null;
    }

    private PreparedScript EnsurePrepared(PlayerScriptBundle bundle) => EnsurePrepared(bundle, out _);

    /// <summary>Parses base.js even when saved snippets are loaded for it (they just failed).</summary>
    private PreparedScript Reparse(PlayerScriptBundle bundle) => EnsurePrepared(bundle, out _, ignoreSnippetCache: true);

    private PreparedScript EnsurePrepared(PlayerScriptBundle bundle, out bool parsed, bool ignoreSnippetCache = false)
    {
        parsed = false;

        // A forced refresh doesn't trust saved snippets either: it parses what it downloaded.
        ignoreSnippetCache |= bundle.BypassSnippetCache;
        if (Volatile.Read(ref _prepared).Find(bundle) is { } found && !(ignoreSnippetCache && found.FromSnippetCache))
        {
            return found;
        }

        _compileLock.Wait();
        try
        {
            var slots = Volatile.Read(ref _prepared);
            if (slots.Find(bundle) is { } current && !(ignoreSnippetCache && current.FromSnippetCache))
            {
                return current;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var prepared = ignoreSnippetCache ? null : TryLoadSavedSnippets(bundle);
            if (prepared is null)
            {
                prepared = ParseAndExtract(bundle, sw);
                parsed = true;
                SaveSnippets(bundle, prepared);
            }
            else
            {
                Boombox.Core.PerfLog.Write("Script", $"{bundle.ScriptHash}: prepare from saved snippets {sw.ElapsedMilliseconds}ms");
            }

            // n results of a replaced same-hash script can't be trusted; others are keyed by hash.
            if (slots.Newest?.ScriptHash == bundle.ScriptHash || slots.Older?.ScriptHash == bundle.ScriptHash)
            {
                _nCache.Clear();
            }

            var keep = slots.Newest?.ScriptHash == bundle.ScriptHash ? slots.Older : slots.Newest;
            Volatile.Write(ref _prepared, new PreparedSlots(prepared, keep));
            return prepared;
        }
        finally
        {
            _compileLock.Release();
        }
    }

    private static PreparedScript? TryLoadSavedSnippets(PlayerScriptBundle bundle)
    {
        if (bundle.SnippetCacheDirectory is not { } dir ||
            DecipherSnippetCache.Read(dir, bundle.ScriptHash, ExtractorVersion) is not { } entry ||
            entry.SourceLength != bundle.SourceLength)
        {
            return null;
        }

        return new PreparedScript(bundle.ScriptHash, bundle.SourceLength, entry.SigSnippet, entry.NSnippet, FromSnippetCache: true);
    }

    /// <summary>Reads and parses base.js; its text and syntax tree are garbage once this returns.</summary>
    private static PreparedScript ParseAndExtract(PlayerScriptBundle bundle, System.Diagnostics.Stopwatch sw)
    {
        var source = bundle.LoadSource();
        if (source.Length != bundle.SourceLength)
        {
            // The file changed on disk since the bundle was made: retryable, with a refreshed script.
            throw new InvalidOperationException(
                $"Player {bundle.ScriptHash} changed on disk ({source.Length} characters, expected {bundle.SourceLength}).");
        }

        Dictionary<string, SymbolEntry> symbols;
        try
        {
            symbols = BuildTopLevelSymbolIndex(source);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Retryable by the playback engine, which then refreshes the script.
            throw new InvalidOperationException($"Couldn't parse player {bundle.ScriptHash}: {ex.Message}", ex);
        }

        var table = ExtractGlobalStringTable(symbols);
        var prepared = new PreparedScript(
            bundle.ScriptHash,
            bundle.SourceLength,
            BuildSignatureSnippet(source, symbols, table),
            BuildNTransformSnippet(source, symbols, table),
            FromSnippetCache: false);

        Boombox.Core.PerfLog.Write("Script", $"{bundle.ScriptHash}: prepare {sw.ElapsedMilliseconds}ms");
        Boombox.Core.DiagLog.Write(
            "Decipher",
            $"Prepared base.js ({bundle.ScriptHash}) in {sw.ElapsedMilliseconds}ms: symbols={symbols.Count}, table={table?.Name ?? "none"}, sigLen={prepared.SigSnippet?.Length ?? 0}, nLen={prepared.NSnippet?.Length ?? 0}");
        return prepared;
    }

    /// <summary>Saves the snippets of a complete extraction; drops stale ones after an incomplete one.</summary>
    private static void SaveSnippets(PlayerScriptBundle bundle, PreparedScript prepared)
    {
        if (bundle.SnippetCacheDirectory is not { } dir)
        {
            return;
        }

        if (prepared.SigSnippet is { } sig && prepared.NSnippet is { } n)
        {
            DecipherSnippetCache.Write(dir, new DecipherSnippetCache.Entry(
                ExtractorVersion,
                bundle.ScriptHash,
                bundle.SourceLength,
                bundle.SignatureTimestamp,
                sig,
                n));
        }
        else
        {
            DecipherSnippetCache.Delete(dir, bundle.ScriptHash);
        }
    }

    private static Engine CreateSandboxedEngine()
    {
        return new Engine(options =>
        {
            options.TimeoutInterval(TimeSpan.FromSeconds(3));
            options.LimitMemory(32 * 1024 * 1024);
            options.MaxStatements(500_000);
            options.LimitRecursion(256);
            options.Strict(false);
        });
    }

    private sealed record SymbolEntry(string Name, string DefinitionSource, Node AstNode);
    private sealed record StringTableInfo(string Name, string Definition, string[] Values);

    private static Dictionary<string, SymbolEntry> BuildTopLevelSymbolIndex(string js)
    {
        var map = new Dictionary<string, SymbolEntry>(StringComparer.Ordinal);
        var program = new Parser(new ParserOptions { Tolerant = true }).ParseScript(js);

        IndexStatements(js, program.Body, map);

        // YouTube player base.js wraps its code in an IIFE: (function(g){ ... })(_yt_player);
        foreach (var stmt in program.Body)
        {
            if (stmt is ExpressionStatement { Expression: CallExpression call })
            {
                var callee = call.Callee;
                if (callee is ParenthesizedExpression pe)
                {
                    callee = pe.Expression;
                }

                if (callee is FunctionExpression { Body: BlockStatement block })
                {
                    IndexStatements(js, block.Body, map);
                }
            }
        }

        return map;
    }

    private static void IndexStatements(string js, NodeList<Statement> statements, Dictionary<string, SymbolEntry> map)
    {
        foreach (var stmt in statements)
        {
            switch (stmt)
            {
                case FunctionDeclaration { Id: not null } fd:
                    map[fd.Id.Name] = new SymbolEntry(fd.Id.Name, js[fd.Range.Start..fd.Range.End], fd);
                    break;

                case VariableDeclaration vd:
                    foreach (var decl in vd.Declarations)
                    {
                        if (decl.Id is Identifier id && decl.Init is not null)
                        {
                            var src = $"var {js[decl.Range.Start..decl.Range.End]};";
                            map[id.Name] = new SymbolEntry(id.Name, src, decl.Init);
                        }
                    }
                    break;

                case ExpressionStatement es:
                    IndexExpression(js, es.Expression, map);
                    break;
            }
        }
    }

    private static void IndexExpression(string js, Expression expr, Dictionary<string, SymbolEntry> map)
    {
        switch (expr)
        {
            case AssignmentExpression { Left: Identifier id, Right: not null } assign:
                map[id.Name] = new SymbolEntry(id.Name, $"var {js[assign.Range.Start..assign.Range.End]};", assign.Right);
                break;

            case SequenceExpression seq:
                foreach (var item in seq.Expressions)
                {
                    IndexExpression(js, item, map);
                }
                break;
        }
    }

    private static StringTableInfo? ExtractGlobalStringTable(Dictionary<string, SymbolEntry> symbols)
    {
        foreach (var entry in symbols.Values)
        {
            if (entry.AstNode is CallExpression
                {
                    Callee: MemberExpression
                    {
                        Computed: false,
                        Object: Literal { Value: string rawTable },
                        Property: Identifier { Name: "split" }
                    },
                    Arguments.Count: 1
                } call &&
                rawTable.Contains("signatureCipher", StringComparison.Ordinal) &&
                call.Arguments[0] is Literal { Value: string sep })
            {
                var values = sep.Length == 0
                    ? rawTable.Select(static c => c.ToString()).ToArray()
                    : rawTable.Split(sep, StringSplitOptions.None);
                return new StringTableInfo(entry.Name, entry.DefinitionSource, values);
            }

            if (entry.AstNode is ArrayExpression arr && arr.Elements.Count >= 4)
            {
                var values = new string[arr.Elements.Count];
                var allStrings = true;
                var hasSignatureCipher = false;

                for (var i = 0; i < arr.Elements.Count; i++)
                {
                    if (arr.Elements[i] is Literal { Value: string item })
                    {
                        values[i] = item;
                        if (string.Equals(item, "signatureCipher", StringComparison.Ordinal))
                        {
                            hasSignatureCipher = true;
                        }
                    }
                    else
                    {
                        allStrings = false;
                        break;
                    }
                }

                if (allStrings && hasSignatureCipher)
                {
                    return new StringTableInfo(entry.Name, entry.DefinitionSource, values);
                }
            }
        }

        return null;
    }

    private static string? BuildSignatureSnippet(
        string js,
        Dictionary<string, SymbolEntry> symbols,
        StringTableInfo? table)
    {
        var modernMatch = ModernSigCallIfKsRegex().Match(js);
        if (!modernMatch.Success)
        {
            modernMatch = ModernSigCallInlineRegex().Match(js);
        }

        if (modernMatch.Success)
        {
            var sigFn = modernMatch.Groups["sigFn"].Value;
            var arg1 = modernMatch.Groups["a1"].Value;
            var arg2 = modernMatch.Groups["a2"].Value;

            var closure = CollectDependencyClosure(symbols, [sigFn], table?.Name, maxDepth: 6);
            if (closure.Count > 0)
            {
                return AssembleSandboxScript(table, closure, $"function {SigFunctionName}(s) {{ return {sigFn}({arg1}, {arg2}, s); }}");
            }
        }

        var classicMatch = ClassicSigCallRegex().Match(js);
        if (classicMatch.Success)
        {
            var fnName = classicMatch.Groups[1].Value;
            var closure = CollectDependencyClosure(symbols, [fnName], table?.Name, maxDepth: 6);
            if (closure.Count > 0)
            {
                return AssembleSandboxScript(table, closure, $"function {SigFunctionName}(s) {{ return {fnName}(s); }}");
            }
        }

        return null;
    }

    private static string? BuildNTransformSnippet(
        string js,
        Dictionary<string, SymbolEntry> symbols,
        StringTableInfo? table)
    {
        if (table is not null)
        {
            var setIdx = Array.IndexOf(table.Values, "set");
            var nIdx = Array.IndexOf(table.Values, "n");

            if (setIdx >= 0 && nIdx >= 0)
            {
                // A call whose "set" index is a literal is only tied to "n" through its own key, so
                // another obj.set(name, f(..)) call can match too. Each candidate is run once on a
                // sample value, and the first that transforms it like an n value is used.
                string? firstCandidate = null;
                foreach (Match m in ModernNDispatchRegex().Matches(js))
                {
                    if (!string.Equals(m.Groups["w"].Value, table.Name, StringComparison.Ordinal) ||
                        !string.Equals(m.Groups["dst"].Value, m.Groups["val"].Value, StringComparison.Ordinal) ||
                        !TryResolveNCall(m, setIdx, nIdx, out var aArg, out var bArg))
                    {
                        continue;
                    }

                    var nFn = m.Groups["nFn"].Value;
                    var closure = CollectDependencyClosure(symbols, [nFn], table.Name, maxDepth: 10);
                    if (closure.Count == 0)
                    {
                        continue;
                    }

                    var snippet = AssembleSandboxScript(
                        table,
                        closure,
                        $"function {NFunctionName}(n) {{ return {nFn}({aArg.ToString(CultureInfo.InvariantCulture)}, {bArg.ToString(CultureInfo.InvariantCulture)}, n); }}");
                    if (LooksLikeNTransform(snippet))
                    {
                        return snippet;
                    }

                    Boombox.Core.DiagLog.Write("Decipher", $"n candidate {nFn}({aArg}, {bArg}) did not transform a sample value");
                    firstCandidate ??= snippet;
                }

                // None passed the check: keep the earlier behaviour (first candidate), since a
                // check that rejects a working transform shouldn't stop playback.
                if (firstCandidate is not null)
                {
                    return firstCandidate;
                }
            }
        }

        var nMatch = ClassicNCallRegex().Match(js);
        if (nMatch.Success)
        {
            var fnName = nMatch.Groups[1].Value;
            var arrayIndex = nMatch.Groups[2].Success ? nMatch.Groups[2].Value : null;
            var targetFn = fnName;

            if (!string.IsNullOrEmpty(arrayIndex) && symbols.TryGetValue(fnName, out var arrayEntry))
            {
                var itemMatch = Regex.Match(arrayEntry.DefinitionSource, @"\[\s*([a-zA-Z0-9_$]+)");
                if (itemMatch.Success)
                {
                    targetFn = itemMatch.Groups[1].Value;
                }
            }

            var closure = CollectDependencyClosure(symbols, [targetFn], table?.Name, maxDepth: 8);
            if (closure.Count > 0)
            {
                return AssembleSandboxScript(table, closure, $"function {NFunctionName}(n) {{ return {targetFn}(n); }}");
            }
        }

        return null;
    }

    /// <summary>
    /// Works out the two key arguments of a matched n call. Each argument and table index is either
    /// a literal or <c>key ^ K</c> with one shared local key. The key comes from whichever of the
    /// "set" and "n" indexes uses it; a literal index must already point at the right string.
    /// When both indexes are literals the key can't be known, so a keyed argument fails.
    /// </summary>
    internal static bool TryResolveNCall(Match m, int setIdx, int nIdx, out int aArg, out int bArg)
    {
        aArg = bArg = 0;
        string? key = null;
        int? q = null;

        bool Index(string prefix, int expected)
        {
            if (m.Groups[prefix + "Lit"].Success)
            {
                return TryParseInt(m.Groups[prefix + "Lit"].Value, out var literal) && literal == expected;
            }

            var name = m.Groups[prefix + "Q"].Value;
            if (key is not null && key != name)
            {
                return false;
            }

            key = name;
            if (!TryParseInt(m.Groups[prefix + "K"].Value, out var k))
            {
                return false;
            }

            var derived = k ^ expected;
            if (q is { } known && known != derived)
            {
                return false;
            }

            q = derived;
            return true;
        }

        bool Arg(string prefix, out int value)
        {
            value = 0;
            if (m.Groups[prefix + "Lit"].Success)
            {
                return TryParseInt(m.Groups[prefix + "Lit"].Value, out value);
            }

            if (q is not { } known || m.Groups[prefix + "Q"].Value != key ||
                !TryParseInt(m.Groups[prefix + "K"].Value, out var argK))
            {
                return false;
            }

            value = known ^ argK;
            return true;
        }

        return Index("set", setIdx) && Index("n", nIdx) && Arg("a1", out aArg) && Arg("a2", out bArg);
    }

    private static bool TryParseInt(string s, out int value)
        => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    private const string NSample = "abcdEFGHijklMN12";

    // Shaped like an encrypted signature (base64url, ~100 characters).
    private const string SigSample =
        "AOq0QJ8wRAIgXyz0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ-_0123456789abcdefghijklmnopq";

    /// <summary>
    /// Runs a candidate snippet on a sample: an n transform returns a different, URL-safe string
    /// of similar length.
    /// </summary>
    private static bool LooksLikeNTransform(string snippet)
    {
        try
        {
            using var engine = CreateSandboxedEngine();
            engine.Execute(snippet);
            var result = engine.Invoke(NFunctionName, NSample);
            if (!result.IsString())
            {
                return false;
            }

            var text = result.AsString();
            return text.Length is >= 8 and <= 64 &&
                   !string.Equals(text, NSample, StringComparison.Ordinal) &&
                   !text.StartsWith("enhanced_except_", StringComparison.Ordinal) &&
                   text.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string AssembleSandboxScript(StringTableInfo? table, List<string> closure, string entryWrapper)
    {
        var parts = new List<string>(closure.Count + 3)
        {
            """
            var window = globalThis; globalThis.window = globalThis; globalThis.self = globalThis;
            var document = { createElement: function(){ return {}; } };
            var __gProxy = new Proxy(function(){ return __gProxy; }, {
              get: function(t, p) {
                if (p === 'window') return globalThis;
                if (p === Symbol.toPrimitive) return function(){ return ''; };
                return (p in t) ? t[p] : __gProxy;
              },
              construct: function() { return __gProxy; },
              apply: function() { return __gProxy; }
            });
            var g = __gProxy;
            """
        };

        if (table is not null)
        {
            parts.Add(table.Definition);
        }

        parts.AddRange(closure);
        parts.Add(entryWrapper);
        return string.Join("\n", parts);
    }

    private static List<string> CollectDependencyClosure(
        Dictionary<string, SymbolEntry> symbols,
        string[] rootIdentifiers,
        string? alreadyProvidedGlobal,
        int maxDepth)
    {
        var collectedOrder = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(alreadyProvidedGlobal))
        {
            visited.Add(alreadyProvidedGlobal);
        }

        var queue = new Queue<(string Name, int Depth)>();
        foreach (var root in rootIdentifiers)
        {
            if (visited.Add(root))
            {
                queue.Enqueue((root, 0));
            }
        }

        while (queue.Count > 0)
        {
            var (name, depth) = queue.Dequeue();
            if (!symbols.TryGetValue(name, out var entry))
            {
                continue;
            }

            collectedOrder.Add(entry.DefinitionSource);
            if (depth >= maxDepth)
            {
                continue;
            }

            var bound = new HashSet<string>(StringComparer.Ordinal) { name };
            CollectBoundNames(entry.AstNode, bound);
            var free = new HashSet<string>(StringComparer.Ordinal);
            CollectReferencedIdentifiers(entry.AstNode, bound, free);

            foreach (var freeId in free)
            {
                if (!JsBuiltIns.Contains(freeId) && visited.Add(freeId))
                {
                    queue.Enqueue((freeId, depth + 1));
                }
            }
        }

        collectedOrder.Reverse();
        return collectedOrder;
    }

    private static void CollectBoundNames(Node node, HashSet<string> bound)
    {
        switch (node)
        {
            case VariableDeclarator vd:
                CollectPatternNames(vd.Id, bound);
                break;
            case FunctionDeclaration fd:
                if (fd.Id is not null) bound.Add(fd.Id.Name);
                foreach (var p in fd.Params) CollectPatternNames(p, bound);
                break;
            case FunctionExpression fe:
                if (fe.Id is not null) bound.Add(fe.Id.Name);
                foreach (var p in fe.Params) CollectPatternNames(p, bound);
                break;
            case ArrowFunctionExpression afe:
                foreach (var p in afe.Params) CollectPatternNames(p, bound);
                break;
            case CatchClause cc when cc.Param is not null:
                CollectPatternNames(cc.Param, bound);
                break;
        }

        foreach (var child in node.ChildNodes)
        {
            CollectBoundNames(child, bound);
        }
    }

    private static void CollectPatternNames(Node pattern, HashSet<string> bound)
    {
        switch (pattern)
        {
            case Identifier id:
                bound.Add(id.Name);
                break;
            case AssignmentPattern ap:
                CollectPatternNames(ap.Left, bound);
                break;
            case RestElement re:
                CollectPatternNames(re.Argument, bound);
                break;
            case ArrayPattern arr:
                foreach (var el in arr.Elements)
                {
                    if (el is not null) CollectPatternNames(el, bound);
                }
                break;
            case ObjectPattern obj:
                foreach (var prop in obj.Properties)
                {
                    if (prop is Property p) CollectPatternNames(p.Value, bound);
                    else if (prop is RestElement r) CollectPatternNames(r.Argument, bound);
                }
                break;
        }
    }

    private static void CollectReferencedIdentifiers(Node node, HashSet<string> bound, HashSet<string> free)
    {
        switch (node)
        {
            case Identifier id:
                if (!bound.Contains(id.Name))
                {
                    free.Add(id.Name);
                }
                return;

            case MemberExpression me:
                CollectReferencedIdentifiers(me.Object, bound, free);
                if (me.Computed)
                {
                    CollectReferencedIdentifiers(me.Property, bound, free);
                }
                return;

            case Property prop:
                if (prop.Computed)
                {
                    CollectReferencedIdentifiers(prop.Key, bound, free);
                }
                CollectReferencedIdentifiers(prop.Value, bound, free);
                return;

            case LabeledStatement ls:
                CollectReferencedIdentifiers(ls.Body, bound, free);
                return;

            case BreakStatement or ContinueStatement:
                return;
        }

        foreach (var child in node.ChildNodes)
        {
            CollectReferencedIdentifiers(child, bound, free);
        }
    }

    [GeneratedRegex(@"if\s*\(\s*(?<obj>[a-zA-Z0-9_$]+)\.s\s*\)\s*\{[^\}]{0,180}?=\s*(?<sigFn>[a-zA-Z0-9_$]+)\s*\(\s*(?<a1>-?\d+)\s*,\s*(?<a2>-?\d+)\s*,\s*[a-zA-Z0-9_$]+\s*\(\s*-?\d+\s*,\s*-?\d+\s*,\s*\k<obj>\.s\s*\)\s*\)", RegexOptions.Compiled)]
    private static partial Regex ModernSigCallIfKsRegex();

    [GeneratedRegex(@"\b(?<v>[a-zA-Z0-9_$]+)\s*&&\s*\(\s*\k<v>\s*=\s*(?<sigFn>[a-zA-Z0-9_$]+)\s*\(\s*(?<a1>-?\d+)\s*,\s*(?<a2>-?\d+)\s*,\s*[a-zA-Z0-9_$]+\s*\(\s*-?\d+\s*,\s*-?\d+\s*,\s*\k<v>\s*\)\s*\)", RegexOptions.Compiled)]
    private static partial Regex ModernSigCallInlineRegex();

    // The n call, e.g. "u=qd(q^6830,q^4734,c),d[w[q^6863]](w[q^6890],u)" (b485e332),
    // "var m=zG(l^260,l^4802,c);d[w[l^294]](w[l^297],m)" (21c1f4b5) or
    // "k=Pi(3,f^2862,c),d[w[4]](w[f^60],k)" (e7620c75): dst = nFn(arg, arg, x) then
    // obj[w["set"]](w["n"], dst). Each argument and index is a literal or key ^ K.
    [GeneratedRegex(@"(?<![a-zA-Z0-9_$.])(?<dst>[a-zA-Z0-9_$]+)\s*=\s*(?<nFn>[a-zA-Z0-9_$]+)\s*\(\s*(?:(?<a1Q>[a-zA-Z0-9_$]+)\s*\^\s*(?<a1K>[0-9]+)|(?<a1Lit>-?[0-9]+))\s*,\s*(?:(?<a2Q>[a-zA-Z0-9_$]+)\s*\^\s*(?<a2K>[0-9]+)|(?<a2Lit>-?[0-9]+))\s*,\s*[a-zA-Z0-9_$]+\s*\)\s*[,;]\s*[a-zA-Z0-9_$]+\s*\[\s*(?<w>[a-zA-Z0-9_$]+)\s*\[\s*(?:(?<setQ>[a-zA-Z0-9_$]+)\s*\^\s*(?<setK>[0-9]+)|(?<setLit>-?[0-9]+))\s*\]\s*\]\s*\(\s*\k<w>\s*\[\s*(?:(?<nQ>[a-zA-Z0-9_$]+)\s*\^\s*(?<nK>[0-9]+)|(?<nLit>-?[0-9]+))\s*\]\s*,\s*(?<val>[a-zA-Z0-9_$]+)\s*\)", RegexOptions.Compiled)]
    internal static partial Regex ModernNDispatchRegex();

    [GeneratedRegex(@"\b[cs]\s*&&\s*\(\s*[cs]\s*=\s*([a-zA-Z0-9_$]+)\s*\(\s*decodeURIComponent\s*\(\s*[cs]\s*\)\s*\)", RegexOptions.Compiled)]
    private static partial Regex ClassicSigCallRegex();

    [GeneratedRegex("""\.get\("n"\)\)&&\(b=([a-zA-Z0-9_$]+)(?:\[(\d+)\])?\(b\)""", RegexOptions.Compiled)]
    private static partial Regex ClassicNCallRegex();
}
