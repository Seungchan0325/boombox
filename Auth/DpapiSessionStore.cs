using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Boombox.Core.Models;
using Windows.Security.Cryptography.DataProtection;
using Windows.Storage;

namespace Boombox.Auth;

public sealed record PersistedAuthSession(
    IReadOnlyList<StoredCookie> Cookies,
    AuthBootstrapMetadata Metadata,
    PremiumVerificationResult? LastPremiumVerification,
    DateTimeOffset SavedAtUtc);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PersistedAuthSession))]
[JsonSerializable(typeof(StoredCookie))]
[JsonSerializable(typeof(AuthBootstrapMetadata))]
[JsonSerializable(typeof(PremiumVerificationResult))]
internal sealed partial class AuthJsonContext : JsonSerializerContext;

public sealed class DpapiSessionStore
{
    private static readonly byte[] MagicHeader = [(byte)'B', (byte)'M', (byte)'B', (byte)'X', 0x01];
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    private static string GetSessionFilePath()
    {
        var authDir = Path.Combine(Boombox.Storage.AppDataPaths.GetLocalFolderPath(), "auth");
        Directory.CreateDirectory(authDir);
        return Path.Combine(authDir, "session.dat");
    }

    public async Task<PersistedAuthSession?> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = GetSessionFilePath();
            if (!File.Exists(path))
            {
                return null;
            }

            var envelope = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            if (envelope.Length <= MagicHeader.Length || !envelope.AsSpan(0, MagicHeader.Length).SequenceEqual(MagicHeader))
            {
                return null;
            }

            var protectedBytes = envelope[MagicHeader.Length..];
            var provider = new DataProtectionProvider();
            var unprotectedBuffer = await provider.UnprotectAsync(protectedBytes.AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
            var plaintext = unprotectedBuffer.ToArray();

            try
            {
                return JsonSerializer.Deserialize(plaintext, AuthJsonContext.Default.PersistedAuthSession);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(PersistedAuthSession session, CancellationToken cancellationToken = default)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = GetSessionFilePath();
            var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";

            var plaintext = JsonSerializer.SerializeToUtf8Bytes(session, AuthJsonContext.Default.PersistedAuthSession);
            try
            {
                var provider = new DataProtectionProvider("LOCAL=user");
                var protectedBuffer = await provider.ProtectAsync(plaintext.AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
                var protectedBytes = protectedBuffer.ToArray();

                var envelope = new byte[MagicHeader.Length + protectedBytes.Length];
                MagicHeader.CopyTo(envelope, 0);
                protectedBytes.CopyTo(envelope, MagicHeader.Length);

                await using (var fs = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    useAsync: true))
                {
                    await fs.WriteAsync(envelope, cancellationToken).ConfigureAwait(false);
                    await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                if (File.Exists(path))
                {
                    File.Replace(tempPath, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tempPath, path, overwrite: true);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        await _ioLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = GetSessionFilePath();
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                var length = new FileInfo(path).Length;
                if (length > 0)
                {
                    var zeros = new byte[Math.Min(length, 65536)];
                    await using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                    long remaining = length;
                    while (remaining > 0)
                    {
                        var toWrite = (int)Math.Min(remaining, zeros.Length);
                        await fs.WriteAsync(zeros.AsMemory(0, toWrite), cancellationToken).ConfigureAwait(false);
                        remaining -= toWrite;
                    }
                    await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                // Best-effort overwrite before deletion.
            }

            File.Delete(path);
        }
        finally
        {
            _ioLock.Release();
        }
    }
}
