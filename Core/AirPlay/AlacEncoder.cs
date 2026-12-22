namespace PodBridge.Core.AirPlay;

/// <summary>
/// Writes ALAC "uncompressed" frames: valid ALAC that carries the PCM verbatim.
/// Lossless, trivial on the CPU, and still fits in one network packet.
/// </summary>
public static class AlacEncoder
{
    public const int FramesPerPacket = 352;
    private const int HeaderBits = 3 + 4 + 12 + 1 + 2 + 1 + 32;
    public const int PacketBytes = (HeaderBits + FramesPerPacket * 32 + 3 + 7) / 8;

    /// <param name="samples">704 interleaved 16-bit samples (L, R, L, R ...).</param>
    public static void Encode(ReadOnlySpan<short> samples, Span<byte> output)
    {
        output.Clear();
        int bit = 0;
        Put(output, ref bit, 1, 3);                    // channel pair element
        Put(output, ref bit, 0, 4);                    // instance tag
        Put(output, ref bit, 0, 12);                   // unused
        Put(output, ref bit, 1, 1);                    // frame count follows
        Put(output, ref bit, 0, 2);                    // no shifted bytes
        Put(output, ref bit, 1, 1);                    // not compressed
        Put(output, ref bit, FramesPerPacket, 32);
        foreach (var sample in samples) Put(output, ref bit, (ushort)sample, 16);
        Put(output, ref bit, 7, 3);                    // end element
    }

    private static void Put(Span<byte> output, ref int bit, uint value, int width)
    {
        while (width > 0)
        {
            int free = 8 - (bit & 7);
            int take = Math.Min(free, width);
            uint chunk = (value >> (width - take)) & ((1u << take) - 1);
            output[bit >> 3] |= (byte)(chunk << (free - take));
            bit += take;
            width -= take;
        }
    }
}
