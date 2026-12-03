using Boombox.InnerTube.Streaming;
using Jint.Runtime;
using Xunit;

namespace Boombox.Tests;

/// <summary>A decipher snippet loaded once into a sandboxed engine and called many times.</summary>
public sealed class SandboxedFunctionTests
{
    // Keeps a counter between calls, like a script with module-level state would.
    private const string Snippet = """
        var calls = 0;
        function f(s) {
          calls++;
          if (s === 'throw') { throw new Error('bad input'); }
          if (s === 'loop') { while (true) {} }
          if (s === 'work') { for (var i = 0; i < 300000; i++) { calls = calls; } return 'done'; }
          return s.split('').reverse().join('') + ':' + calls;
        }
        """;

    [Fact]
    public void WarmingWithASampleLeavesNoStateInTheEngine()
    {
        var fn = new AcornimaJintDecipher.SandboxedFunction(Snippet, "f");

        Assert.True(fn.Warm("xyz"));
        Assert.True(fn.HasEngine);
        Assert.False(fn.Warm("xyz"));

        // The sample ran in a discarded engine: this is still the first call here.
        Assert.Equal("cba:1", fn.Invoke("abc"));
    }

    [Fact]
    public void KeepsTheLoadedScriptBetweenCalls()
    {
        var fn = new AcornimaJintDecipher.SandboxedFunction(Snippet, "f");

        Assert.Equal("cba:1", fn.Invoke("abc"));
        Assert.Equal("fed:2", fn.Invoke("def"));
    }

    [Fact]
    public void StartsAgainAfterAnError()
    {
        var fn = new AcornimaJintDecipher.SandboxedFunction(Snippet, "f");
        Assert.Equal("cba:1", fn.Invoke("abc"));

        Assert.Throws<JavaScriptException>(() => fn.Invoke("throw"));

        // A new engine: the counter starts again.
        Assert.Equal("cba:1", fn.Invoke("abc"));
    }

    [Fact]
    public void EachCallGetsTheFullStatementLimit()
    {
        var fn = new AcornimaJintDecipher.SandboxedFunction(Snippet, "f");

        // About 300,000 statements each: two calls exceed the 500,000 limit of one call, so the
        // second only passes if the count starts again.
        Assert.Equal("done", fn.Invoke("work"));
        Assert.Equal("done", fn.Invoke("work"));

        // The limit still stops a runaway call.
        Assert.Throws<StatementsCountOverflowException>(() => fn.Invoke("loop"));
    }

    [Fact]
    public void ConcurrentCallsAreSerialized()
    {
        var fn = new AcornimaJintDecipher.SandboxedFunction(Snippet, "f");

        var results = Enumerable.Range(0, 200).AsParallel().Select(_ => fn.Invoke("ab")).ToList();

        // Every call saw its own count: no two ran at once.
        Assert.Equal(200, results.Select(static r => r.Split(':')[1]).Distinct().Count());
    }

    [Fact]
    public void ResetStartsFromAFreshEngine()
    {
        var fn = new AcornimaJintDecipher.SandboxedFunction(Snippet, "f");
        Assert.Equal("cba:1", fn.Invoke("abc"));
        Assert.Equal("cba:2", fn.Invoke("abc"));

        fn.Reset();

        Assert.Equal("cba:1", fn.Invoke("abc"));
    }
}
