using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using PodBridge.Core.Protocol;

namespace PodBridge.Core.AirPlay;

/// <summary>The one clock every speaker synchronises to (served to them as NTP time).</summary>
public static class MediaClock
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();
    private static readonly double BaseNtpSeconds = (DateTime.UtcNow - new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

    public static double Seconds => Watch.Elapsed.TotalSeconds;

    public static ulong Ntp(double offsetSeconds = 0)
    {
        double t = BaseNtpSeconds + Seconds + offsetSeconds;
        ulong whole = (ulong)t;
        return (whole << 32) | (uint)((t - whole) * 4294967296.0);
    }
}

public sealed class AirPlayException : Exception
{
    public AirPlayException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// One AirPlay 2 realtime audio session with one speaker:
/// transient HomeKit pairing, encrypted RTSP, NTP timing, ALAC over encrypted RTP.
/// </summary>
public sealed class AirPlaySession : IAsyncDisposable
{
    private const int Backlog = 1024;

    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _rtspLock = new(1, 1);
    private readonly Action<string> _log;
    private readonly byte[][] _backlog = new byte[Backlog][];
    private readonly byte[] _audioKey = RandomNumberGenerator.GetBytes(32);
    private readonly uint _sessionId = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
    private readonly string _clientInstance = Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    private readonly uint _activeRemote = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);

    private HapChannel? _control;
    private HapChannel? _events;
    private UdpClient? _timingSocket;
    private UdpClient? _controlSocket;
    private UdpClient? _audioSocket;
    private ChaCha20Poly1305? _audioCipher;
    private IPAddress _local = IPAddress.Any;
    private IPEndPoint? _remoteAudio;
    private IPEndPoint? _remoteControl;
    private byte[] _sharedSecret = Array.Empty<byte>();
    private int _cseq;
    private ulong _packetCounter;
    private volatile bool _closed;
    private int _timingRequests;
    private int _retransmits;
    private int _failed;

    public SpeakerInfo Speaker { get; }
    public int TimingRequests => _timingRequests;
    public int RetransmitRequests => _retransmits;

    /// <summary>Raised once if the session dies (speaker taken over, network lost, ...).</summary>
    public event Action<AirPlaySession, string>? Failed;

    public AirPlaySession(SpeakerInfo speaker, Action<string>? log = null)
    {
        Speaker = speaker;
        _log = log ?? (_ => { });
    }

    private void Log(string message) => _log($"[{Speaker.Name}] {message}");

    private string Url => $"rtsp://{_local}/{_sessionId}";

    /// <summary>What the speaker says about itself (unauthenticated GET /info). Diagnostic use.</summary>
    public async Task<Dictionary<string, object?>> ReadInfoAsync(CancellationToken ct = default)
    {
        var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(Speaker.Address, Speaker.Port, ct);
        _control = new HapChannel(tcp);
        var reply = await RequestAsync("GET", "/info", null, null, null, ct, requireOk: false);
        return reply.Body.Length > 0 && BinaryPlist.Read(reply.Body) is Dictionary<string, object?> dict
            ? dict
            : new Dictionary<string, object?>();
    }

    /// <summary>Connect and run transient pairing; everything afterwards is encrypted.</summary>
    public async Task PairAsync(CancellationToken ct = default)
    {
        var tcp = new TcpClient(AddressFamily.InterNetwork);
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            try { await tcp.ConnectAsync(Speaker.Address, Speaker.Port, timeout.Token); }
            catch (Exception e)
            {
                tcp.Dispose();
                throw new AirPlayException($"Could not reach {Speaker.Name} at {Speaker.Address}.", e);
            }
        }
        _local = ((IPEndPoint)tcp.Client.LocalEndPoint!).Address;
        _control = new HapChannel(tcp);

        await RequestAsync("GET", "/info", null, null, null, ct, requireOk: false);

        var srp = new SrpClient();
        var m2 = await PairStepAsync(Tlv8.Encode(
            (Tlv8.State, new byte[] { 1 }),
            (Tlv8.Method, new byte[] { 0 }),
            (Tlv8.Flags, new byte[] { 0x10 })), ct);

        if (!m2.TryGetValue(Tlv8.Salt, out var salt) || !m2.TryGetValue(Tlv8.PublicKey, out var serverKey))
            throw new AirPlayException("The speaker sent an incomplete pairing reply.");

        var proof = srp.Respond(salt, serverKey);
        var m4 = await PairStepAsync(Tlv8.Encode(
            (Tlv8.State, new byte[] { 3 }),
            (Tlv8.PublicKey, srp.PublicKey),
            (Tlv8.Proof, proof)), ct);

        if (!m4.TryGetValue(Tlv8.Proof, out var serverProof) || !srp.Verify(serverProof))
            throw new AirPlayException("Pairing proof did not match.");

        _sharedSecret = srp.SessionKey;
        _control.EnableEncryption(
            HapChannel.DeriveKey(_sharedSecret, "Control-Salt", "Control-Write-Encryption-Key"),
            HapChannel.DeriveKey(_sharedSecret, "Control-Salt", "Control-Read-Encryption-Key"));
        Log("paired");
    }

    private async Task<Dictionary<byte, byte[]>> PairStepAsync(byte[] body, CancellationToken ct)
    {
        var reply = await RequestAsync("POST", "/pair-setup", body, "application/octet-stream",
            new() { ["X-Apple-HKP"] = "4" }, ct, requireOk: false);
        var tlv = Tlv8.Decode(reply.Body);
        if (Status(reply) != 200 || tlv.ContainsKey(Tlv8.Error))
        {
            var code = tlv.TryGetValue(Tlv8.Error, out var e) ? $"error {e[0]}" : $"status {Status(reply)}";
            throw new AirPlayException($"{Speaker.Name} refused pairing ({code}). In the Home app open Home Settings > " +
                                       "Speakers & TV and allow access to \"Anyone On the Same Network\" with no password.");
        }
        return tlv;
    }

    /// <summary>Set up the audio stream. <see cref="PairAsync"/> must have succeeded.</summary>
    public async Task StartAsync(ushort firstSequence, uint firstTimestamp, CancellationToken ct = default)
    {
        _timingSocket = NewUdp();
        _controlSocket = NewUdp();
        _audioSocket = NewUdp();
        _ = Task.Run(() => TimingLoopAsync(_stop.Token));
        _ = Task.Run(() => ControlLoopAsync(_stop.Token));

        var mac = RandomNumberGenerator.GetBytes(6);
        mac[0] = (byte)((mac[0] & 0xFC) | 0x02);
        var deviceId = string.Join(':', mac.Select(b => b.ToString("X2")));

        var session = await PlistRequestAsync("SETUP", new Dictionary<string, object>
        {
            ["deviceID"] = deviceId,
            ["macAddress"] = deviceId,
            ["sessionUUID"] = Guid.NewGuid().ToString().ToUpperInvariant(),
            ["name"] = $"{Environment.MachineName} (PodBridge)",
            ["timingPort"] = Port(_timingSocket),
            ["timingProtocol"] = "NTP",
        }, ct);

        // Sending something first opens the Windows Firewall's stateful pinhole for the replies.
        int remoteTiming = Number(session, "timingPort");
        if (remoteTiming > 0) await _timingSocket.SendAsync(new byte[4], 4, new IPEndPoint(Speaker.Address, remoteTiming));

        int eventPort = Number(session, "eventPort");
        if (eventPort > 0) await OpenEventChannelAsync(eventPort, ct);

        var stream = await PlistRequestAsync("SETUP", new Dictionary<string, object>
        {
            ["streams"] = new List<object>
            {
                new Dictionary<string, object>
                {
                    ["type"] = 96,
                    ["audioFormat"] = 0x40000,     // ALAC 44100/16/2
                    ["audioMode"] = "default",
                    ["ct"] = 2,                    // ALAC
                    ["sr"] = 44100,
                    ["spf"] = AlacEncoder.FramesPerPacket,
                    ["isMedia"] = true,
                    ["latencyMin"] = 11025,
                    ["latencyMax"] = 88200,
                    ["shk"] = _audioKey,
                    ["controlPort"] = Port(_controlSocket),
                    ["supportsDynamicStreamID"] = false,
                    ["streamConnectionID"] = (long)_sessionId,
                },
            },
        }, ct);

        if (stream.GetValueOrDefault("streams") is not List<object?> { Count: > 0 } streams
            || streams[0] is not Dictionary<string, object?> info)
            throw new AirPlayException("The speaker did not open an audio stream.");

        _remoteAudio = new IPEndPoint(Speaker.Address, Number(info, "dataPort"));
        _remoteControl = new IPEndPoint(Speaker.Address, Number(info, "controlPort"));
        _audioCipher = new ChaCha20Poly1305(_audioKey);
        await _controlSocket.SendAsync(new byte[4], 4, _remoteControl);

        var record = await RequestAsync("RECORD", Url, null, null, new()
        {
            ["Range"] = "npt=0-",
            ["Session"] = "1",
            ["RTP-Info"] = $"seq={firstSequence};rtptime={firstTimestamp}",
        }, ct);
        if (record.Headers.TryGetValue("Audio-Latency", out var declared))
            Log($"speaker declares Audio-Latency {declared} frames");
        foreach (var key in new[] { "latencyMin", "latencyMax", "audioLatency" })
            if (info.TryGetValue(key, out var value)) Log($"stream reply {key}={value}");

        _ = Task.Run(() => KeepAliveLoopAsync(_stop.Token));
        Log($"streaming (audio port {_remoteAudio.Port}, timing requests so far {_timingRequests})");
    }

    public Task SetVolumeAsync(int percent, CancellationToken ct = default)
    {
        double db = percent <= 0 ? -144.0 : -30.0 + 30.0 * Math.Min(percent, 100) / 100.0;
        var body = Encoding.ASCII.GetBytes(FormattableString.Invariant($"volume: {db:F6}\r\n"));
        Log(FormattableString.Invariant($"volume {percent}% ({db:F1} dB)"));
        return RequestAsync("SET_PARAMETER", Url, body, "text/parameters", new() { ["Session"] = "1" }, ct);
    }

    /// <summary>Send one packet of 352 stereo frames. Called only from the engine's pacing thread.</summary>
    public void SendAudio(ushort sequence, uint timestamp, ReadOnlySpan<byte> alac, bool first)
    {
        if (_closed || _audioCipher == null || _remoteAudio == null) return;

        var packet = new byte[12 + alac.Length + 16 + 8];
        packet[0] = 0x80;
        packet[1] = first ? (byte)0xE0 : (byte)0x60;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), _sessionId);

        Span<byte> nonce = stackalloc byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], _packetCounter++);
        try
        {
            _audioCipher.Encrypt(nonce, alac, packet.AsSpan(12, alac.Length), packet.AsSpan(12 + alac.Length, 16),
                packet.AsSpan(4, 8));
            nonce[4..].CopyTo(packet.AsSpan(packet.Length - 8));
            Volatile.Write(ref _backlog[sequence % Backlog], packet);
            _audioSocket!.Send(packet, packet.Length, _remoteAudio);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            if (!_closed) Fail($"sending audio failed: {e.Message}");
        }
    }

    /// <summary>Tell the speaker which RTP timestamp corresponds to which moment on our clock.</summary>
    public void SendSync(uint playingNow, ulong ntp, uint next, bool first)
    {
        if (_closed || _remoteControl == null) return;
        var packet = new byte[20];
        packet[0] = first ? (byte)0x90 : (byte)0x80;
        packet[1] = 0xD4;
        packet[3] = 0x07;
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), playingNow);
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(8), ntp);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16), next);
        try { _controlSocket!.Send(packet, packet.Length, _remoteControl); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
    }

    private UdpClient NewUdp()
    {
        var socket = new UdpClient(new IPEndPoint(_local, 0));
        // Ignore ICMP "port unreachable" instead of throwing on the next receive.
        const int SioUdpConnReset = unchecked((int)0x9800000C);
        socket.Client.IOControl(SioUdpConnReset, new byte[4], null);
        socket.Client.SendBufferSize = 1 << 18;
        return socket;
    }

    private static int Port(UdpClient socket) => ((IPEndPoint)socket.Client.LocalEndPoint!).Port;

    private static int Number(Dictionary<string, object?> dict, string key) =>
        dict.GetValueOrDefault(key) is long n ? (int)n : 0;

    private async Task TimingLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var request = await _timingSocket!.ReceiveAsync(ct);
                ulong received = MediaClock.Ntp();
                var data = request.Buffer;
                if (data.Length < 32 || (data[1] & 0x7F) != 0x52) continue;

                var reply = new byte[32];
                reply[0] = 0x80;
                reply[1] = 0xD3;
                reply[2] = data[2];
                reply[3] = data[3];
                data.AsSpan(24, 8).CopyTo(reply.AsSpan(8));
                BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(16), received);
                BinaryPrimitives.WriteUInt64BigEndian(reply.AsSpan(24), MediaClock.Ntp());
                await _timingSocket.SendAsync(reply, request.RemoteEndPoint, ct);
                Interlocked.Increment(ref _timingRequests);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        catch (SocketException e) { Fail($"timing channel failed: {e.Message}"); }
    }

    private async Task ControlLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var request = await _controlSocket!.ReceiveAsync(ct);
                var data = request.Buffer;
                if (data.Length < 8 || (data[1] & 0x7F) != 0x55) continue;

                ushort first = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
                int count = Math.Min((int)BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6)), 128);
                Interlocked.Add(ref _retransmits, count);
                for (int i = 0; i < count; i++)
                {
                    ushort sequence = (ushort)(first + i);
                    var original = Volatile.Read(ref _backlog[sequence % Backlog]);
                    if (original == null || BinaryPrimitives.ReadUInt16BigEndian(original.AsSpan(2)) != sequence) continue;

                    var reply = new byte[4 + original.Length];
                    reply[0] = 0x80;
                    reply[1] = 0xD6;
                    BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2), sequence);
                    original.CopyTo(reply, 4);
                    await _controlSocket.SendAsync(reply, request.RemoteEndPoint, ct);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        catch (SocketException e) { Fail($"control channel failed: {e.Message}"); }
    }

    private async Task OpenEventChannelAsync(int port, CancellationToken ct)
    {
        var tcp = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(Speaker.Address, port, timeout.Token);
        }
        catch (Exception e)
        {
            tcp.Dispose();
            throw new AirPlayException("Could not open the speaker's event channel.", e);
        }

        _events = new HapChannel(tcp);
        // The speaker is the "client" on this channel, so the key names are mirrored.
        _events.EnableEncryption(
            HapChannel.DeriveKey(_sharedSecret, "Events-Salt", "Events-Read-Encryption-Key"),
            HapChannel.DeriveKey(_sharedSecret, "Events-Salt", "Events-Write-Encryption-Key"));
        _ = Task.Run(() => EventLoopAsync(_events, _stop.Token));
    }

    private async Task EventLoopAsync(HapChannel events, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var message = await events.ReadMessageAsync(ct);
                var cseq = message.Headers.GetValueOrDefault("CSeq", "0");
                var reply = $"RTSP/1.0 200 OK\r\nCSeq: {cseq}\r\nContent-Length: 0\r\nAudio-Latency: 0\r\n\r\n";
                await events.WriteAsync(Encoding.ASCII.GetBytes(reply), ct);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception e) { Fail($"the speaker closed the session ({e.Message})"); }
    }

    private async Task KeepAliveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(2000, ct);
                await RequestAsync("POST", "/feedback", null, null, null, ct, requireOk: false);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
        catch (Exception e) { Fail($"lost contact ({e.Message})"); }
    }

    private void Fail(string reason)
    {
        if (_closed || Interlocked.Exchange(ref _failed, 1) != 0) return;
        Log(reason);
        Failed?.Invoke(this, reason);
    }

    private static int Status(HapChannel.Message message)
    {
        var parts = message.StartLine.Split(' ');
        return parts.Length > 1 && int.TryParse(parts[1], out var code) ? code : 0;
    }

    private async Task<Dictionary<string, object?>> PlistRequestAsync(string method, Dictionary<string, object> body,
        CancellationToken ct)
    {
        var reply = await RequestAsync(method, Url, BinaryPlist.Write(body), "application/x-apple-binary-plist", null, ct);
        return reply.Body.Length > 0 && BinaryPlist.Read(reply.Body) is Dictionary<string, object?> dict
            ? dict
            : new Dictionary<string, object?>();
    }

    private async Task<HapChannel.Message> RequestAsync(string method, string uri, byte[]? body, string? contentType,
        Dictionary<string, string>? extra, CancellationToken ct, bool requireOk = true)
    {
        if (_control == null) throw new AirPlayException("not connected");
        await _rtspLock.WaitAsync(ct);
        try
        {
            var head = new StringBuilder();
            head.Append($"{method} {uri} RTSP/1.0\r\n");
            head.Append($"CSeq: {++_cseq}\r\n");
            head.Append("User-Agent: AirPlay/550.10\r\n");
            head.Append($"Client-Instance: {_clientInstance}\r\n");
            head.Append($"DACP-ID: {_clientInstance}\r\n");
            head.Append($"Active-Remote: {_activeRemote}\r\n");
            if (extra != null)
                foreach (var (key, value) in extra) head.Append($"{key}: {value}\r\n");
            if (contentType != null) head.Append($"Content-Type: {contentType}\r\n");
            head.Append($"Content-Length: {body?.Length ?? 0}\r\n\r\n");

            var bytes = Encoding.ASCII.GetBytes(head.ToString());
            if (body != null) bytes = bytes.Concat(body).ToArray();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            HapChannel.Message reply;
            try
            {
                await _control.WriteAsync(bytes, timeout.Token);
                reply = await _control.ReadMessageAsync(timeout.Token);
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                var hint = method == "SETUP" && _timingRequests == 0
                    ? " The speaker never reached this PC's timing port: allow PodBridge through Windows Firewall."
                    : "";
                throw new AirPlayException($"{Speaker.Name} did not answer {method}.{hint}", e);
            }
            catch (Exception e) when (e is IOException or SocketException or CryptographicException)
            {
                throw new AirPlayException($"Connection to {Speaker.Name} failed during {method}: {e.Message}", e);
            }

            // Keep-alives and successful volume changes would bury everything else in the log.
            bool routine = (method == "POST" && uri == "/feedback")
                           || (method == "SET_PARAMETER" && reply.StartLine.Contains(" 200"));
            if (!routine) Log($"{method} {(uri.StartsWith('/') ? uri : "")} -> {reply.StartLine}");
            if (requireOk && Status(reply) != 200)
                throw new AirPlayException($"{Speaker.Name} rejected {method}: {reply.StartLine}");
            return reply;
        }
        finally
        {
            _rtspLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed) return;
        bool started = _remoteAudio != null;
        _closed = true;
        if (started && _failed == 0)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await RequestAsync("TEARDOWN", Url, BinaryPlist.Write(new Dictionary<string, object>()),
                    "application/x-apple-binary-plist", new() { ["Session"] = "1" }, timeout.Token, requireOk: false);
            }
            catch (Exception e) when (e is AirPlayException or OperationCanceledException) { }
        }
        _stop.Cancel();
        _events?.Dispose();
        _control?.Dispose();
        _timingSocket?.Dispose();
        _controlSocket?.Dispose();
        _audioSocket?.Dispose();
    }
}
