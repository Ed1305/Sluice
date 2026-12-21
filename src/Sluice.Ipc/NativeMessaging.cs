using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Sluice.Ipc;

/// <summary>
/// Chrome's native-messaging wire format: a 4-byte little-endian length prefix followed by
/// UTF-8 JSON, on stdin and stdout.
/// </summary>
public static class NativeMessaging
{
    /// <summary>Chrome's own cap is 1 MB inbound; anything larger is a bug or an attack.</summary>
    public const int MaxMessageBytes = 1024 * 1024;

    public static async Task<string?> ReadMessageAsync(Stream input, CancellationToken ct = default)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(input, header, ct).ConfigureAwait(false)) return null;

        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxMessageBytes)
            throw new InvalidDataException($"Refusing a {length}-byte native message.");

        var payload = new byte[length];
        if (!await ReadExactAsync(input, payload, ct).ConfigureAwait(false)) return null;
        return Encoding.UTF8.GetString(payload);
    }

    public static async Task WriteMessageAsync(Stream output, object value, CancellationToken ct = default)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(value);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await output.WriteAsync(header, ct).ConfigureAwait(false);
        await output.WriteAsync(body, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> ReadExactAsync(Stream input, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await input.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (read == 0) return false;        // the browser closed the port
            offset += read;
        }
        return true;
    }
}
