using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace PodBridge.Core.Protocol;

/// <summary>TLV8 encoding used by HomeKit pairing.</summary>
public static class Tlv8
{
    public const byte Method = 0, Salt = 2, PublicKey = 3, Proof = 4, State = 6, Error = 7, Flags = 19;

    public static byte[] Encode(params (byte Type, byte[] Value)[] items)
    {
        var output = new MemoryStream();
        foreach (var (type, value) in items)
        {
            int offset = 0;
            do
            {
                int chunk = Math.Min(255, value.Length - offset);
                output.WriteByte(type);
                output.WriteByte((byte)chunk);
                output.Write(value, offset, chunk);
                offset += chunk;
            } while (offset < value.Length);
        }
        return output.ToArray();
    }

    public static Dictionary<byte, byte[]> Decode(byte[] data)
    {
        var result = new Dictionary<byte, byte[]>();
        int i = 0;
        while (i + 2 <= data.Length)
        {
            byte type = data[i];
            int length = data[i + 1];
            if (i + 2 + length > data.Length) break;
            var value = data.AsSpan(i + 2, length).ToArray();
            result[type] = result.TryGetValue(type, out var previous) ? previous.Concat(value).ToArray() : value;
            i += 2 + length;
        }
        return result;
    }
}

/// <summary>
/// SRP-6a client (3072-bit group, SHA-512) as used by HomeKit "transient" pair-setup,
/// where the PIN is the fixed value 3939 and nothing is stored on either side.
/// </summary>
public sealed class SrpClient
{
    private const string PrimeHex =
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
        "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
        "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA0510" +
        "15728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7" +
        "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
        "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF";

    private static readonly BigInteger N = BigInteger.Parse("0" + PrimeHex, NumberStyles.HexNumber);
    private static readonly BigInteger G = 5;
    private const int Width = 384;

    private readonly string _user;
    private readonly string _password;
    private readonly BigInteger _a;
    private byte[] _m1 = Array.Empty<byte>();

    public byte[] PublicKey { get; }
    public byte[] SessionKey { get; private set; } = Array.Empty<byte>();

    public SrpClient(string user = "Pair-Setup", string password = "3939", byte[]? privateKey = null)
    {
        _user = user;
        _password = password;
        _a = ToNumber(privateKey ?? RandomNumberGenerator.GetBytes(32));
        PublicKey = ToBytes(BigInteger.ModPow(G, _a, N));
    }

    /// <summary>Process the server's salt and public key; returns the client proof M1.</summary>
    public byte[] Respond(byte[] salt, byte[] serverPublicKey)
    {
        var b = ToNumber(serverPublicKey);
        if (b % N == 0) throw new CryptographicException("bad server key");

        var k = ToNumber(Hash(Pad(N), Pad(G)));
        var u = ToNumber(Hash(Pad(ToNumber(PublicKey)), Pad(b)));
        var x = ToNumber(Hash(salt, Hash(Encoding.UTF8.GetBytes($"{_user}:{_password}"))));
        var baseValue = (b - k * BigInteger.ModPow(G, x, N)) % N;
        if (baseValue < 0) baseValue += N;
        var s = BigInteger.ModPow(baseValue, _a + u * x, N);
        SessionKey = Hash(ToBytes(s));

        var hn = Hash(ToBytes(N));
        var hg = Hash(ToBytes(G));
        for (int i = 0; i < hn.Length; i++) hn[i] ^= hg[i];

        _m1 = Hash(hn, Hash(Encoding.UTF8.GetBytes(_user)), salt, PublicKey, ToBytes(b), SessionKey);
        return _m1;
    }

    public bool Verify(byte[] serverProof) =>
        CryptographicOperations.FixedTimeEquals(serverProof, Hash(PublicKey, _m1, SessionKey));

    private static byte[] Hash(params byte[][] parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        foreach (var part in parts) hash.AppendData(part);
        return hash.GetHashAndReset();
    }

    private static BigInteger ToNumber(byte[] bytes) => new(bytes, isUnsigned: true, isBigEndian: true);
    private static byte[] ToBytes(BigInteger n) => n.ToByteArray(isUnsigned: true, isBigEndian: true);

    private static byte[] Pad(BigInteger n)
    {
        var bytes = ToBytes(n);
        var padded = new byte[Width];
        bytes.CopyTo(padded, Width - bytes.Length);
        return padded;
    }
}
