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
/// </summary>
public sealed class AudioBuffer
{
    private const int Capacity = 44100;                 // frames
    private const int Target = 1100;                    // 25 ms: one capture chunk plus one network packet
    private const int Limit = 4410;                     // 100 ms

    private readonly float[] _data = new float[Capacity * 2];
    private readonly object _gate = new();
    private long _written;
    private double _read;
    private double _level = Target;
    private bool _primed;

    public void Write(ReadOnlySpan<float> stereo)
    {
        lock (_gate)
        {
            for (int i = 0; i + 1 < stereo.Length; i += 2, _written++)
            {
                long at = _written % Capacity * 2;
                _data[at] = stereo[i];
                _data[at + 1] = stereo[i + 1];
            }
            if (_written - _read > Limit)
            {
                _read = _written - Target;
                _level = Target;
            }
        }
    }

    public void Read(short[] output)
    {
        int frames = output.Length / 2;
        lock (_gate)
        {
            double available = _written - _read;
            if (!_primed && available >= Target)
            {
                _primed = true;
                _level = available;
            }
            if (!_primed)
            {
                Array.Clear(output);
                return;
            }

            _level += (available - _level) * 0.02;
            double ratio = 1.0 + Math.Clamp((_level - Target) / Target * 0.002, -0.004, 0.004);

            for (int i = 0; i < frames; i++)
            {
                if (_written - _read < 2)
                {
                    Array.Clear(output, i * 2, (frames - i) * 2);
                    _primed = false;
                    return;
                }
                long index = (long)_read;
                float fraction = (float)(_read - index);
                for (int c = 0; c < 2; c++)
                {
                    float a = _data[index % Capacity * 2 + c];
                    float b = _data[(index + 1) % Capacity * 2 + c];
                    float value = a + (b - a) * fraction;
                    output[i * 2 + c] = (short)Math.Clamp(value * 32767f, -32768f, 32767f);
                }
                _read += ratio;
            }
        }
    }
}
