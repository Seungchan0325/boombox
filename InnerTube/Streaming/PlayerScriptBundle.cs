namespace Boombox.InnerTube.Streaming;

public sealed record PlayerScriptBundle(
    string ScriptHash,
    int SignatureTimestamp,
    string ScriptSource);
