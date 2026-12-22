using System.Buffers.Binary;
using System.Text;

namespace PodBridge.Core.Protocol;

/// <summary>Minimal Apple binary property list (bplist00) reader/writer.</summary>
public static class BinaryPlist
{
    public static byte[] Write(object root)
    {
        var objects = new List<object>();
        var children = new List<int[]>();

        int Collect(object value)
        {
            int index = objects.Count;
            objects.Add(value);
            children.Add(Array.Empty<int>());
            if (value is IDictionary<string, object> dict)
            {
                var keys = dict.Keys.Select(k => Collect(k)).ToArray();
                var values = dict.Values.Select(Collect).ToArray();
                children[index] = keys.Concat(values).ToArray();
            }
            else if (value is IEnumerable<object> list)
            {
                children[index] = list.Select(Collect).ToArray();
            }
            return index;
        }

        Collect(root);
        int refSize = objects.Count < 256 ? 1 : 2;
        var output = new MemoryStream();
        output.Write("bplist00"u8);
        var offsets = new long[objects.Count];

        for (int i = 0; i < objects.Count; i++)
        {
            offsets[i] = output.Position;
            switch (objects[i])
            {
                case bool b:
                    output.WriteByte(b ? (byte)0x09 : (byte)0x08);
                    break;
                case int n: WriteInt(output, n); break;
                case long n: WriteInt(output, n); break;
                case ushort n: WriteInt(output, n); break;
                case uint n: WriteInt(output, n); break;
                case double d:
                    output.WriteByte(0x23);
                    WriteBigEndian(output, BitConverter.DoubleToInt64Bits(d), 8);
                    break;
                case string s:
                    if (s.All(char.IsAscii))
                    {
                        WriteMarker(output, 0x50, s.Length);
                        output.Write(Encoding.ASCII.GetBytes(s));
                    }
                    else
                    {
                        WriteMarker(output, 0x60, s.Length);
                        output.Write(Encoding.BigEndianUnicode.GetBytes(s));
                    }
                    break;
                case byte[] data:
                    WriteMarker(output, 0x40, data.Length);
                    output.Write(data);
                    break;
                case IDictionary<string, object> dict:
                    WriteMarker(output, 0xD0, dict.Count);
                    foreach (var child in children[i]) WriteBigEndian(output, child, refSize);
                    break;
                case IEnumerable<object>:
                    WriteMarker(output, 0xA0, children[i].Length);
                    foreach (var child in children[i]) WriteBigEndian(output, child, refSize);
                    break;
                default:
                    throw new NotSupportedException($"plist type {objects[i].GetType()}");
            }
        }

        long tableOffset = output.Position;
        foreach (var offset in offsets) WriteBigEndian(output, offset, 4);
        output.Write(new byte[6]);
        output.WriteByte(4);
        output.WriteByte((byte)refSize);
        WriteBigEndian(output, objects.Count, 8);
        WriteBigEndian(output, 0, 8);
        WriteBigEndian(output, tableOffset, 8);
        return output.ToArray();
    }

    private static void WriteInt(Stream s, long value)
    {
        int size = value < 0 ? 8 : value <= 0xFF ? 1 : value <= 0xFFFF ? 2 : value <= 0xFFFFFFFFL ? 4 : 8;
        s.WriteByte((byte)(0x10 | (size == 1 ? 0 : size == 2 ? 1 : size == 4 ? 2 : 3)));
        WriteBigEndian(s, value, size);
    }

    private static void WriteMarker(Stream s, int type, int count)
    {
        if (count < 15)
        {
            s.WriteByte((byte)(type | count));
        }
        else
        {
            s.WriteByte((byte)(type | 0x0F));
            WriteInt(s, count);
        }
    }

    private static void WriteBigEndian(Stream s, long value, int size)
    {
        for (int i = size - 1; i >= 0; i--) s.WriteByte((byte)(value >> (8 * i)));
    }

    public static object? Read(byte[] data)
    {
        if (data.Length < 40 || !data.AsSpan(0, 6).SequenceEqual("bplist"u8))
            throw new InvalidDataException("not a binary plist");

        var trailer = data.AsSpan(data.Length - 32);
        int offsetSize = trailer[6];
        int refSize = trailer[7];
        long count = BinaryPrimitives.ReadInt64BigEndian(trailer[8..]);
        long top = BinaryPrimitives.ReadInt64BigEndian(trailer[16..]);
        long table = BinaryPrimitives.ReadInt64BigEndian(trailer[24..]);

        long ReadUInt(long position, int size)
        {
            long v = 0;
            for (int i = 0; i < size; i++) v = (v << 8) | data[position + i];
            return v;
        }

        object? Parse(long index, int depth)
        {
            if (depth > 32 || index < 0 || index >= count) throw new InvalidDataException("bad plist");
            long pos = ReadUInt(table + index * offsetSize, offsetSize);
            byte marker = data[pos++];
            int type = marker >> 4;
            long length = marker & 0x0F;

            if (type is 4 or 5 or 6 or 0xA or 0xC or 0xD && length == 15)
            {
                int size = 1 << (data[pos++] & 0x0F);
                length = ReadUInt(pos, size);
                pos += size;
            }

            switch (type)
            {
                case 0x0: return marker == 0x09 ? true : marker == 0x08 ? false : null;
                case 0x1:
                    {
                        int size = 1 << (marker & 0x0F);
                        return ReadUInt(pos + Math.Max(0, size - 8), Math.Min(size, 8));
                    }
                case 0x2:
                    return (marker & 0x0F) == 2
                        ? (double)BitConverter.Int32BitsToSingle((int)ReadUInt(pos, 4))
                        : BitConverter.Int64BitsToDouble(ReadUInt(pos, 8));
                case 0x3: return BitConverter.Int64BitsToDouble(ReadUInt(pos, 8));
                case 0x4: return data.AsSpan((int)pos, (int)length).ToArray();
                case 0x5: return Encoding.ASCII.GetString(data, (int)pos, (int)length);
                case 0x6: return Encoding.BigEndianUnicode.GetString(data, (int)pos, (int)length * 2);
                case 0x8: return ReadUInt(pos, (marker & 0x0F) + 1);
                case 0xA:
                case 0xC:
                    {
                        var list = new List<object?>();
                        for (long i = 0; i < length; i++)
                            list.Add(Parse(ReadUInt(pos + i * refSize, refSize), depth + 1));
                        return list;
                    }
                case 0xD:
                    {
                        var dict = new Dictionary<string, object?>();
                        for (long i = 0; i < length; i++)
                        {
                            var key = Parse(ReadUInt(pos + i * refSize, refSize), depth + 1)?.ToString() ?? "";
                            dict[key] = Parse(ReadUInt(pos + (length + i) * refSize, refSize), depth + 1);
                        }
                        return dict;
                    }
                default: return null;
            }
        }

        return Parse(top, 0);
    }
}
