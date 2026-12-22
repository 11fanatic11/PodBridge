namespace PodBridge.Core.Audio;

/// <summary>Which part of the sound a speaker plays.</summary>
public enum SoundMode { All, Left, Right, Bass, Treble }

/// <summary>
/// Turns the stereo mix into what one speaker should play. When any speaker is set to Bass, the All,
/// Left and Right speakers give up everything below the same crossover. All filters are 24 dB/octave
/// Linkwitz-Riley (two cascaded Butterworth stages). Keep one instance per speaker,
/// because the filters remember earlier samples.
/// </summary>
public sealed class SoundShaper
{
    public const double BassCutoffHz = 250;
    public const double TrebleCutoffHz = 2000;
    private const double SampleRate = 44100;

    private SoundMode _mode = SoundMode.All;
    private bool _bassRemoved;
    private Biquad[] _filters = Array.Empty<Biquad>();

    /// <summary>Both buffers are interleaved L/R and the same length.</summary>
    /// <param name="bassElsewhere">Another speaker is playing the bass, so leave it out here.</param>
    public void Process(short[] input, short[] output, SoundMode mode, bool bassElsewhere = false)
    {
        bool removeBass = bassElsewhere && mode is SoundMode.All or SoundMode.Left or SoundMode.Right;
        if (mode != _mode || removeBass != _bassRemoved)
        {
            _mode = mode;
            _bassRemoved = removeBass;
            _filters = mode switch
            {
                SoundMode.Bass => Stages(() => Biquad.LowPass(BassCutoffHz)),
                SoundMode.Treble => Stages(() => Biquad.HighPass(TrebleCutoffHz)),
                _ when removeBass => Stages(() => Biquad.HighPass(BassCutoffHz)),
                _ => Array.Empty<Biquad>(),
            };
        }

        if (mode is SoundMode.Left or SoundMode.Right)
        {
            int channel = mode == SoundMode.Left ? 0 : 1;
            for (int i = 0; i < input.Length; i += 2) output[i] = output[i + 1] = input[i + channel];
        }
        else
        {
            input.CopyTo(output, 0);
        }

        if (_filters.Length == 0) return;
        for (int i = 0; i < output.Length; i++)
        {
            int c = i & 1;
            double value = _filters[c * 2 + 1].Next(_filters[c * 2].Next(output[i]));
            output[i] = (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue);
        }
    }

    /// <summary>Two identical stages for each of the two channels.</summary>
    private static Biquad[] Stages(Func<Biquad> make) => new[] { make(), make(), make(), make() };

    private sealed class Biquad
    {
        private readonly double _b0, _b1, _b2, _a1, _a2;
        private double _z1, _z2;

        private Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
        {
            _b0 = b0 / a0; _b1 = b1 / a0; _b2 = b2 / a0; _a1 = a1 / a0; _a2 = a2 / a0;
        }

        public static Biquad LowPass(double hz)
        {
            var (cos, alpha) = Prepare(hz);
            return new Biquad((1 - cos) / 2, 1 - cos, (1 - cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
        }

        public static Biquad HighPass(double hz)
        {
            var (cos, alpha) = Prepare(hz);
            return new Biquad((1 + cos) / 2, -(1 + cos), (1 + cos) / 2, 1 + alpha, -2 * cos, 1 - alpha);
        }

        private static (double Cos, double Alpha) Prepare(double hz)
        {
            double w = 2 * Math.PI * hz / SampleRate;
            return (Math.Cos(w), Math.Sin(w) / Math.Sqrt(2));   // Q = 0.707 (Butterworth)
        }

        public double Next(double x)
        {
            double y = _b0 * x + _z1;
            _z1 = _b1 * x - _a1 * y + _z2;
            _z2 = _b2 * x - _a2 * y;
            return y;
        }
    }
}
