using System.Runtime.InteropServices;
using PodBridge.Core.Audio;

namespace PodBridge.Core.AirPlay;

/// <summary>Per speaker options. Safe to change while streaming.</summary>
public sealed class SpeakerSettings
{
    private volatile int _volume = 30;
    private volatile int _sound;

    /// <summary>0-100. Apply with <see cref="StreamEngine.ApplyVolumeAsync"/>.</summary>
    public int Volume { get => _volume; set => _volume = Math.Clamp(value, 0, 100); }

    public SoundMode Sound { get => (SoundMode)_sound; set => _sound = (int)value; }
}

/// <summary>
/// Pulls audio from a source in real time and sends it to any number of speakers using
/// identical timestamps against one shared clock, which is what keeps them in sync.
/// </summary>
public sealed class StreamEngine : IAsyncDisposable
{
    public const int SampleRate = 44100;
    private const int Frames = AlacEncoder.FramesPerPacket;

    private sealed class Link
    {
        public required AirPlaySession Session;
        public required SpeakerSettings Settings;
        public bool First = true;
        public bool FirstSync = true;
        public SoundShaper Shaper = new();
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Link> _links = new();
    private readonly IAudioSource _source;
    private readonly Action<string> _log;
    private readonly Thread _thread;
    private volatile bool _running = true;
    private volatile int _latencyMs = 500;
    private double _startSeconds;
    private uint _startTimestamp = (uint)Random.Shared.Next();
    private uint _timestamp;
    private ushort _sequence = (ushort)Random.Shared.Next(65536);
    private float _peak;
    private bool _bassSplit;
    private volatile int _worstDelayMs;

    /// <summary>Delay between capture and playback. Lower is snappier, higher survives Wi-Fi hiccups.</summary>
    public int LatencyMs { get => _latencyMs; set => _latencyMs = Math.Clamp(value, 40, 4000); }

    /// <summary>Recent peak level 0..1, for a meter.</summary>
    public float Peak => Volatile.Read(ref _peak);

    /// <summary>The longest this PC went without servicing the stream since the last call.</summary>
    public int TakeWorstDelayMs() => Interlocked.Exchange(ref _worstDelayMs, 0);

    public event Action<SpeakerInfo, string>? SpeakerLost;

    public StreamEngine(IAudioSource source, Action<string>? log = null)
    {
        _source = source;
        _log = log ?? (_ => { });
        _timestamp = _startTimestamp;
        _startSeconds = MediaClock.Seconds;
        timeBeginPeriod(1);
        RealTime.OptOutOfThrottling();
        _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "AirPlay pacer" };
        _thread.Start();
    }

    public bool Contains(string id)
    {
        lock (_gate) return _links.ContainsKey(id);
    }

    public int Count
    {
        get { lock (_gate) return _links.Count; }
    }

    public (int Timing, int Retransmits) Statistics(string id)
    {
        lock (_gate)
            return _links.TryGetValue(id, out var link)
                ? (link.Session.TimingRequests, link.Session.RetransmitRequests)
                : (0, 0);
    }

    public async Task AddAsync(SpeakerInfo speaker, SpeakerSettings settings, CancellationToken ct = default)
    {
        if (Contains(speaker.Id)) return;
        var session = new AirPlaySession(speaker, _log);
        try
        {
            await session.PairAsync(ct);
            ushort sequence;
            uint timestamp;
            lock (_gate) (sequence, timestamp) = (_sequence, _timestamp);
            await session.StartAsync(sequence, timestamp, ct);
            await session.SetVolumeAsync(settings.Volume, ct);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }

        session.Failed += OnSessionFailed;
        lock (_gate) _links[speaker.Id] = new Link { Session = session, Settings = settings };
    }

    public async Task RemoveAsync(string id)
    {
        Link? link;
        lock (_gate)
        {
            if (!_links.Remove(id, out link)) return;
        }
        await link.Session.DisposeAsync();
    }

    public async Task ApplyVolumeAsync(string id, CancellationToken ct = default)
    {
        Link? link;
        lock (_gate) _links.TryGetValue(id, out link);
        if (link != null) await link.Session.SetVolumeAsync(link.Settings.Volume, ct);
    }

    private void OnSessionFailed(AirPlaySession session, string reason)
    {
        _ = Task.Run(async () =>
        {
            bool removed;
            lock (_gate)
            {
                removed = _links.TryGetValue(session.Speaker.Id, out var link) && link.Session == session
                          && _links.Remove(session.Speaker.Id);
            }
            await session.DisposeAsync();
            if (removed) SpeakerLost?.Invoke(session.Speaker, reason);
        });
    }

    private void Run()
    {
        var pcm = new short[Frames * 2];
        var mapped = new short[Frames * 2];
        var alac = new byte[AlacEncoder.PacketBytes];
        double nextSync = 0;
        long sent = 0;
        using var ticker = RealTime.Enter();
        double lastPass = MediaClock.Seconds;

        while (_running)
        {
            double elapsed = MediaClock.Seconds - _startSeconds;
            long due = (long)(elapsed * SampleRate);

            double pass = MediaClock.Seconds;
            int late = (int)((pass - lastPass) * 1000);
            if (late > _worstDelayMs) _worstDelayMs = late;
            lastPass = pass;

            // After a stall (sleep, debugger) jump ahead instead of bursting stale audio.
            if (due - sent > SampleRate)
            {
                lock (_gate)
                {
                    sent = due - Frames;
                    _timestamp = _startTimestamp + (uint)sent;
                    foreach (var link in _links.Values) link.FirstSync = link.First = true;
                }
                nextSync = 0;
            }

            while (due - sent >= Frames)
            {
                _source.Read(pcm);
                UpdatePeak(pcm);
                lock (_gate)
                {
                    // Only connected speakers count: if the Bass one drops out, the others get bass back.
                    bool bassElsewhere = false;
                    foreach (var link in _links.Values) bassElsewhere |= link.Settings.Sound == SoundMode.Bass;
                    if (bassElsewhere != _bassSplit)
                    {
                        _bassSplit = bassElsewhere;
                        _log(bassElsewhere
                            ? "a Bass speaker is playing: removing bass from the other speakers"
                            : "no Bass speaker: the other speakers play the full range again");
                    }

                    foreach (var link in _links.Values)
                    {
                        if (link.First) SendSync(link);
                        link.Shaper.Process(pcm, mapped, link.Settings.Sound, bassElsewhere);
                        AlacEncoder.Encode(mapped, alac);
                        link.Session.SendAudio(_sequence, _timestamp, alac, link.First);
                        link.First = false;
                    }
                    _sequence++;
                    _timestamp += Frames;
                }
                sent += Frames;
            }

            if (elapsed >= nextSync)
            {
                lock (_gate)
                    foreach (var link in _links.Values) SendSync(link);
                nextSync = elapsed + 1.0;
            }

            ticker.Wait();
        }
    }

    private void SendSync(Link link)
    {
        double now = MediaClock.Seconds - _startSeconds;
        uint current = _startTimestamp + (uint)(long)(now * SampleRate);
        uint latency = (uint)(_latencyMs * SampleRate / 1000);
        link.Session.SendSync(current - latency, MediaClock.Ntp(), current, link.FirstSync);
        link.FirstSync = false;
    }

    private void UpdatePeak(short[] pcm)
    {
        int max = 0;
        foreach (var sample in pcm) max = Math.Max(max, Math.Abs((int)sample));
        Volatile.Write(ref _peak, Math.Max(max / 32768f, _peak * 0.92f));
    }

    public async ValueTask DisposeAsync()
    {
        _running = false;
        _thread.Join(1000);
        List<Link> links;
        lock (_gate)
        {
            links = _links.Values.ToList();
            _links.Clear();
        }
        await Task.WhenAll(links.Select(l => l.Session.DisposeAsync().AsTask()));
        _source.Dispose();
        timeEndPeriod(1);
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);
}
