using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace PodBridge.Core.AirPlay;

public sealed record SpeakerInfo(string Id, string Name, IPAddress Address, int Port, string Model, string Version,
    ulong Features, uint Flags, int Color)
{
    public bool IsHomePod => Model.StartsWith("AudioAccessory", StringComparison.Ordinal);

    /// <summary>Feature bit 48 (or 43) advertises HomeKit transient pairing, which this sender needs.</summary>
    public bool Supported => (Features & ((1UL << 48) | (1UL << 43))) != 0;

    public bool NeedsPassword => (Flags & ((1u << 3) | (1u << 7) | (1u << 9))) != 0;

    public string ModelName => Model switch
    {
        "AudioAccessory1,1" or "AudioAccessory1,2" => "HomePod (1st gen)",
        "AudioAccessory5,1" => "HomePod mini",
        "AudioAccessory6,1" => "HomePod (2nd gen)",
        _ when Model.StartsWith("AudioAccessory") => "HomePod",
        _ when Model.StartsWith("AppleTV") => "Apple TV",
        _ => Model,
    };
}

/// <summary>A small mDNS browser for _airplay._tcp, so no Bonjour service needs to be installed.</summary>
public static class Discovery
{
    private const string Service = "_airplay._tcp.local";

    public static async Task<List<SpeakerInfo>> BrowseAsync(TimeSpan duration, CancellationToken ct = default)
    {
        var records = new Records();
        var tasks = LocalAddresses().Select(address => ListenAsync(address, duration, records, ct)).ToList();
        await Task.WhenAll(tasks);
        return records.Build();
    }

    private static IEnumerable<IPAddress> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                        && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                        && n.SupportsMulticast)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."));

    private static async Task ListenAsync(IPAddress local, TimeSpan duration, Records records, CancellationToken ct)
    {
        try
        {
            // An ephemeral source port makes responders answer by unicast ("legacy" mDNS query).
            using var socket = new UdpClient(new IPEndPoint(local, 0));
            socket.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
            var target = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353);
            var query = BuildQuery();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(duration);

            var sender = Task.Run(async () =>
            {
                while (!timeout.IsCancellationRequested)
                {
                    await socket.SendAsync(query, query.Length, target);
                    await Task.Delay(900, timeout.Token);
                }
            }, timeout.Token);

            while (!timeout.IsCancellationRequested)
            {
                try
                {
                    var result = await socket.ReceiveAsync(timeout.Token);
                    records.Add(result.Buffer);
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { /* ICMP noise; keep listening */ }
            }

            try { await sender; } catch (Exception e) when (e is OperationCanceledException or SocketException) { }
        }
        catch (SocketException)
        {
            // Interface without multicast routing (VPN adapters etc.).
        }
    }

    private static byte[] BuildQuery()
    {
        var output = new MemoryStream();
        output.Write(new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
        foreach (var label in Service.Split('.'))
        {
            output.WriteByte((byte)label.Length);
            output.Write(Encoding.ASCII.GetBytes(label));
        }
        output.Write(new byte[] { 0, 0, 12, 0x80, 1 });
        return output.ToArray();
    }

    private sealed class Records
    {
        private readonly Dictionary<string, (string Host, int Port)> _services = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<string, string>> _texts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, IPAddress> _hosts = new(StringComparer.OrdinalIgnoreCase);

        public void Add(byte[] packet)
        {
            lock (this)
            {
                try { Parse(packet); }
                catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or InvalidDataException) { }
            }
        }

        private void Parse(byte[] b)
        {
            int U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(at));
            int questions = U16(4);
            int answers = U16(6) + U16(8) + U16(10);
            int offset = 12;
            for (int i = 0; i < questions; i++)
            {
                ReadName(b, ref offset);
                offset += 4;
            }

            for (int i = 0; i < answers; i++)
            {
                var name = ReadName(b, ref offset);
                int type = U16(offset);
                int length = U16(offset + 8);
                offset += 10;

                if (type == 1 && length == 4)
                {
                    _hosts[name] = new IPAddress(b.AsSpan(offset, 4));
                }
                else if (type == 33)
                {
                    int at = offset + 6;
                    _services[name] = (ReadName(b, ref at), U16(offset + 4));
                }
                else if (type == 16)
                {
                    var text = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int at = offset; at < offset + length;)
                    {
                        int n = b[at++];
                        var entry = Encoding.UTF8.GetString(b, at, n);
                        at += n;
                        int eq = entry.IndexOf('=');
                        if (eq > 0) text[entry[..eq]] = entry[(eq + 1)..];
                    }
                    _texts[name] = text;
                }
                offset += length;
            }
        }

        private static string ReadName(byte[] b, ref int offset)
        {
            var labels = new List<string>();
            int at = offset, jumps = 0;
            bool jumped = false;
            while (true)
            {
                int n = b[at];
                if (n == 0) { at++; break; }
                if ((n & 0xC0) == 0xC0)
                {
                    if (++jumps > 16) throw new InvalidDataException("name loop");
                    if (!jumped) offset = at + 2;
                    jumped = true;
                    at = ((n & 0x3F) << 8) | b[at + 1];
                    continue;
                }
                labels.Add(Encoding.UTF8.GetString(b, at + 1, n));
                at += 1 + n;
            }
            if (!jumped) offset = at;
            return string.Join('.', labels);
        }

        public List<SpeakerInfo> Build()
        {
            var result = new Dictionary<string, SpeakerInfo>();
            foreach (var (name, (host, port)) in _services)
            {
                if (!name.EndsWith("." + Service, StringComparison.OrdinalIgnoreCase)) continue;
                if (!_hosts.TryGetValue(host, out var address) || !_texts.TryGetValue(name, out var text)) continue;

                var label = name[..^(Service.Length + 1)];
                var id = text.GetValueOrDefault("deviceid", label);
                result[id] = new SpeakerInfo(id, label, address, port,
                    text.GetValueOrDefault("model", ""),
                    text.GetValueOrDefault("osvers", ""),
                    ParseFeatures(text.GetValueOrDefault("features", "")),
                    (uint)ParseHex(text.GetValueOrDefault("flags", "0")),
                    int.TryParse(text.GetValueOrDefault("c"), out var color) ? color : -1);
            }
            return result.Values.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private static ulong ParseHex(string text) =>
            ulong.TryParse(text.Replace("0x", "", StringComparison.OrdinalIgnoreCase), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out var v) ? v : 0;

        private static ulong ParseFeatures(string text)
        {
            var parts = text.Split(',');
            ulong value = ParseHex(parts[0]);
            if (parts.Length > 1) value |= ParseHex(parts[1]) << 32;
            return value;
        }
    }
}
