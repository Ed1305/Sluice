using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Sluice.Media;

/// <summary>
/// HLS AES-128 segment decryption.
///
/// Only plain AES-128 as defined by RFC 8216, where the key is served openly over HTTPS to
/// any client that asks for it. Anything tied to a DRM key system is refused upstream in
/// <see cref="DrmGuard"/> and never reaches here.
/// </summary>
public sealed class SegmentCrypto
{
    private readonly HttpClient _http;
    private readonly Dictionary<string, byte[]> _keyCache = new();
    private readonly SemaphoreSlim _lock = new(1, 1);

    private readonly RequestContext? _context;

    public SegmentCrypto(HttpClient http, RequestContext? context = null)
    {
        _http = http;
        _context = context;
    }

    public async Task<byte[]> DecryptAsync(
        byte[] cipherText, EncryptionInfo encryption, long sequenceNumber, CancellationToken ct)
    {
        if (encryption.Kind != ProtectionKind.Aes128)
            throw new ProtectedContentException(encryption.SchemeName ?? encryption.Method ?? "unknown");

        if (encryption.KeyUri is not { Length: > 0 } keyUri)
            throw new InvalidDataException("AES-128 segment with no key URI.");

        byte[] key = await KeyAsync(keyUri, ct).ConfigureAwait(false);
        byte[] iv = encryption.Iv ?? IvFromSequence(sequenceNumber);

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(cipherText, 0, cipherText.Length);
    }

    /// <summary>
    /// With no explicit IV, RFC 8216 says to use the segment's media sequence number as a
    /// 128-bit big-endian value.
    /// </summary>
    internal static byte[] IvFromSequence(long sequenceNumber)
    {
        var iv = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(iv.AsSpan(8), sequenceNumber);
        return iv;
    }

    private async Task<byte[]> KeyAsync(string uri, CancellationToken ct)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_keyCache.TryGetValue(uri, out var cached)) return cached;

            byte[] key;
            if (_context is null)
            {
                key = await _http.GetByteArrayAsync(uri, ct).ConfigureAwait(false);
            }
            else
            {
                using var request = _context.NewRequest(uri);
                using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                key = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            }
            if (key.Length != 16)
                throw new InvalidDataException($"AES-128 key was {key.Length} bytes, expected 16.");

            _keyCache[uri] = key;
            return key;
        }
        finally
        {
            _lock.Release();
        }
    }
}
