namespace PodBridge.Core.Audio;

/// <summary>A real-time source of 44.1 kHz stereo 16-bit audio.</summary>
public interface IAudioSource : IDisposable
{
    /// <summary>Fill the whole buffer (interleaved L/R). Must not block; pad with silence.</summary>
    void Read(short[] stereo);
}

/// <summary>A soft chime repeating once a second, used to test speakers.</summary>
public sealed class ChimeSource : IAudioSource
{
    private long _frame;

    public void Read(short[] stereo)
    {
        for (int i = 0; i < stereo.Length; i += 2, _frame++)
        {
            double t = _frame % 44100 / 44100.0;
            double frequency = (_frame / 44100 % 2 == 0) ? 523.25 : 659.25;
            double envelope = Math.Min(1, t * 200) * Math.Exp(-t * 6);
            short value = (short)(Math.Sin(2 * Math.PI * frequency * t) * envelope * 9000);
            stereo[i] = stereo[i + 1] = value;
        }
    }

    public void Dispose() { }
}

/// <summary>
/// Jitter buffer between the capture thread and the network pacer. The sound card and the PC clock
/// drift apart slowly, so playback speed is nudged by a fraction of a percent to hold the fill level.
/// It holds as little as it can: the reserve grows only after it has run dry mid-sound, then shrinks back.
/// </summary>
public sealed class AudioBuffer
{
    private const int Capacity = 44100;                 // frames
    private const int MinTarget = 1100;                 // 25 ms: one capture chunk plus one network packet
    private const int MaxTarget = 3528;                 // 80 ms, for devices that deliver audio unevenly
    private const int Step = 441;                       // 10 ms
    private const int Headroom = 3310;                  // 75 ms above the target before old audio is dropped
    private const int Fade = 132;                       // 3 ms, so a gap does not click
    private const int CalmFrames = 44100 * 60;          // a minute without trouble before shrinking

    private readonly float[] _data = new float[Capacity * 2];
    private readonly object _gate = new();
    private long _written;
    private double _read;
    private double _level = MinTarget;
    private int _target = MinTarget;
    private bool _primed;
    private int _fadeIn;
    private int _fadeOut;
    private readonly float[] _last = new float[2];      // last sample sent, to fade out from
    private readonly float[] _from = new float[2];      // where a fade-in starts
    private long _starvedAt;                            // when it ran dry, 0 if it has not
    private long _calm;
    private int _dropouts;

    public int ReserveMs { get { lock (_gate) return _target * 1000 / 44100; } }

    /// <summary>Times the audio ran out while sound was still arriving, since the last call.</summary>
    public int TakeDropouts()
    {
        lock (_gate)
        {
            int count = _dropouts;
            _dropouts = 0;
            return count;
        }
    }

    public void Write(ReadOnlySpan<float> stereo)
    {
        lock (_gate)
        {
            // Audio straight after running dry means the sound had not stopped: the reserve was too small.
            // (When playback really ends, nothing more arrives for much longer.)
            if (_starvedAt != 0 && Environment.TickCount64 - _starvedAt < 100)
            {
                _dropouts++;
                _target = Math.Min(MaxTarget, _target + Step);
                _calm = 0;
            }
            _starvedAt = 0;

            for (int i = 0; i + 1 < stereo.Length; i += 2, _written++)
            {
                long at = _written % Capacity * 2;
                _data[at] = stereo[i];
                _data[at + 1] = stereo[i + 1];
            }
            if (_written - _read > _target + Headroom)
            {
                _read = _written - _target;
                _level = _target;
                StartFadeIn(_last[0], _last[1]);        // blend across the skip
            }
        }
    }

    public void Read(short[] output)
    {
        int frames = output.Length / 2;
        lock (_gate)
        {
            double available = _written - _read;
            if (!_primed && available >= _target)
            {
                _primed = true;
                _level = available;
                float left = _fadeOut > 0 ? _last[0] * _fadeOut / Fade : 0;
                float right = _fadeOut > 0 ? _last[1] * _fadeOut / Fade : 0;
                _fadeOut = 0;
                StartFadeIn(left, right);
            }
            if (!_primed)
            {
                Silence(output, 0);
                return;
            }

            _calm += frames;
            if (_calm >= CalmFrames && _target > MinTarget)
            {
                _target = Math.Max(MinTarget, _target - Step / 2);
                _calm = 0;
            }

            _level += (available - _level) * 0.02;
            double ratio = 1.0 + Math.Clamp((_level - _target) / _target * 0.002, -0.004, 0.004);

            int produced = 0;
            for (; produced < frames && _written - _read >= 2; produced++)
            {
                long index = (long)_read;
                float fraction = (float)(_read - index);
                float gain = _fadeIn > 0 ? 1 - _fadeIn-- / (float)Fade : 1;
                for (int c = 0; c < 2; c++)
                {
                    float a = _data[index % Capacity * 2 + c];
                    float b = _data[(index + 1) % Capacity * 2 + c];
                    float value = _from[c] * (1 - gain) + (a + (b - a) * fraction) * gain;
                    _last[c] = value;
                    output[produced * 2 + c] = ToSample(value);
                }
                _read += ratio;
            }

            if (produced < frames)
            {
                _primed = false;
                _starvedAt = Environment.TickCount64;
                _fadeOut = Fade;
                Silence(output, produced);
            }
        }
    }

    private void StartFadeIn(float left, float right)
    {
        _from[0] = left;
        _from[1] = right;
        _fadeIn = Fade;
    }

    /// <summary>Silence, easing down from the last sample so the gap does not click.</summary>
    private void Silence(short[] output, int fromFrame)
    {
        for (int i = fromFrame; i < output.Length / 2; i++)
        {
            float gain = _fadeOut > 0 ? --_fadeOut / (float)Fade : 0;
            output[i * 2] = ToSample(_last[0] * gain);
            output[i * 2 + 1] = ToSample(_last[1] * gain);
        }
    }

    private static short ToSample(float value) => (short)Math.Clamp(value * 32767f, -32768f, 32767f);
}
