namespace PodBridge.Core.Audio;

/// <summary>Lets the app temporarily replace the captured audio (for the test chime).</summary>
public sealed class SwitchSource : IAudioSource
{
    private readonly IAudioSource _primary;
    private readonly short[] _scratch = new short[704];
    private volatile IAudioSource? _override;

    public SwitchSource(IAudioSource primary) => _primary = primary;

    public IAudioSource? Override
    {
        get => _override;
        set => _override = value;
    }

    public void Read(short[] stereo)
    {
        var replacement = _override;
        if (replacement == null)
        {
            _primary.Read(stereo);
            return;
        }

        // Keep draining the capture buffer so it does not overflow while the chime plays.
        if (stereo.Length == _scratch.Length) _primary.Read(_scratch);
        replacement.Read(stereo);
    }

    public void Dispose()
    {
        _primary.Dispose();
        _override?.Dispose();
    }
}
