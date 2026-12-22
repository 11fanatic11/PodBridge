using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PodBridge.Core.Protocol;

/// <summary>
/// A TCP connection that optionally speaks HomeKit's framed ChaCha20-Poly1305 encryption:
/// [2-byte LE length][ciphertext up to 1024 bytes][16-byte tag], with a per-direction counter nonce.
/// </summary>
public sealed class HapChannel : IDisposable
{
    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private ChaCha20Poly1305? _encrypt;
    private ChaCha20Poly1305? _decrypt;
    private ulong _writeCounter;
    private ulong _readCounter;
    private byte[] _pending = Array.Empty<byte>();
    private int _pendingOffset;

    public HapChannel(TcpClient client)
    {
        _client = client;
        _client.NoDelay = true;
        _stream = client.GetStream();
    }

    public static byte[] DeriveKey(byte[] secret, string salt, string info) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA512, secret, 32, Encoding.ASCII.GetBytes(salt), Encoding.ASCII.GetBytes(info));

    public void EnableEncryption(byte[] writeKey, byte[] readKey)
    {
        _encrypt = new ChaCha20Poly1305(writeKey);
        _decrypt = new ChaCha20Poly1305(readKey);
    }

    public async Task WriteAsync(byte[] data, CancellationToken ct)
    {
        if (_encrypt == null)
        {
            await _stream.WriteAsync(data, ct);
            return;
        }

        var output = new MemoryStream();
        for (int offset = 0; offset < data.Length; offset += 1024)
        {
            int length = Math.Min(1024, data.Length - offset);
            var header = new byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(header, (ushort)length);
            var cipher = new byte[length];
            var tag = new byte[16];
            _encrypt.Encrypt(Nonce(_writeCounter++), data.AsSpan(offset, length), cipher, tag, header);
            output.Write(header);
            output.Write(cipher);
            output.Write(tag);
        }
        await _stream.WriteAsync(output.ToArray(), ct);
    }

    private static byte[] Nonce(ulong counter)
    {
        var nonce = new byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4), counter);
        return nonce;
    }

    private async Task FillAsync(CancellationToken ct)
    {
        byte[] chunk;
        if (_decrypt == null)
        {
            var buffer = new byte[4096];
            int read = await _stream.ReadAsync(buffer, ct);
            if (read == 0) throw new IOException("connection closed by speaker");
            chunk = buffer.AsSpan(0, read).ToArray();
        }
        else
        {
            var header = new byte[2];
            await _stream.ReadExactlyAsync(header, ct);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(header);
            var body = new byte[length + 16];
            await _stream.ReadExactlyAsync(body, ct);
            chunk = new byte[length];
            _decrypt.Decrypt(Nonce(_readCounter++), body.AsSpan(0, length), body.AsSpan(length, 16), chunk, header);
        }

        var rest = _pending.AsSpan(_pendingOffset).ToArray();
        _pending = rest.Length == 0 ? chunk : rest.Concat(chunk).ToArray();
        _pendingOffset = 0;
    }

    /// <summary>Read one RTSP/HTTP style message: start line, headers and body.</summary>
    public async Task<Message> ReadMessageAsync(CancellationToken ct)
    {
        int end;
        while ((end = _pending.AsSpan(_pendingOffset).IndexOf("\r\n\r\n"u8)) < 0)
        {
            if (_pending.Length > 1 << 20) throw new IOException("oversized header");
            await FillAsync(ct);
        }

        var head = Encoding.UTF8.GetString(_pending, _pendingOffset, end).Split("\r\n");
        _pendingOffset += end + 4;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in head.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        int length = headers.TryGetValue("Content-Length", out var text) && int.TryParse(text, out var n) ? n : 0;
        if (length is < 0 or > 1 << 22) throw new IOException("bad content length");
        while (_pending.Length - _pendingOffset < length) await FillAsync(ct);

        var body = _pending.AsSpan(_pendingOffset, length).ToArray();
        _pendingOffset += length;
        return new Message(head[0], headers, body);
    }

    public void Dispose()
    {
        _client.Dispose();
        _encrypt?.Dispose();
        _decrypt?.Dispose();
    }

    public sealed record Message(string StartLine, Dictionary<string, string> Headers, byte[] Body);
}
