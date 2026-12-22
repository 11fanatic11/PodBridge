using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using PodBridge.Core.AirPlay;
using PodBridge.Core.Audio;

namespace PodBridge.App;

public enum LinkState { Off, Connecting, Playing, Waiting }

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>One HomePod that is currently on the network.</summary>
public sealed class SpeakerVM : Observable
{
    private bool _enabled;
    private LinkState _state;
    private string _detail = "";
    private int _volume = 30;
    private SoundMode _sound;
    private Finish _finish;
    private ImageSource? _image;
    private SpeakerInfo _info;

    public string Id => _info.Id;
    public SpeakerSettings Settings { get; } = new();

    public DateTime LastSeen { get; set; }
    public DateTime RetryAt { get; set; }
    public int Failures { get; set; }
    public bool Busy { get; set; }
    public int ResendsReported { get; set; }

    /// <summary>Colour chosen by hand, if any.</summary>
    public string? ChosenFinish { get; set; }

    public event Action<SpeakerVM>? EnabledChanged;
    public event Action<SpeakerVM>? VolumeChanged;
    public event Action<SpeakerVM>? PreferencesChanged;

    public SpeakerVM(SpeakerInfo info, SpeakerPref? pref, int defaultVolume)
    {
        _info = info;
        _volume = Math.Clamp(defaultVolume, 0, 100);
        if (pref != null)
        {
            _sound = pref.Sound;
            _enabled = pref.Enabled;
            ChosenFinish = pref.Finish;
        }
        Settings.Volume = _volume;
        Settings.Sound = _sound;
        _finish = HomePodImages.Detect(info.Model, info.Color, ChosenFinish);
    }

    public SpeakerInfo Info
    {
        get => _info;
        set
        {
            _info = value;
            Raise(nameof(Name));
            Raise(nameof(ModelName));
        }
    }

    public string Name => _info.Name;
    public string ModelName => _info.ModelName;

    public Finish Finish
    {
        get => _finish;
        set { if (Set(ref _finish, value)) Raise(nameof(PictureTip)); }
    }

    public ImageSource? Image
    {
        get => _image;
        set => Set(ref _image, value);
    }

    /// <summary>A mini is drawn smaller than a full-size HomePod.</summary>
    public double ImageHeight => HomePodImages.IsMini(_info.Model) ? 60 : 76;

    public string PictureTip => $"{_finish.Label} · right-click to change colour";

    public bool Enabled
    {
        get => _enabled;
        set { if (Set(ref _enabled, value)) { EnabledChanged?.Invoke(this); PreferencesChanged?.Invoke(this); } }
    }

    public LinkState State
    {
        get => _state;
        set { if (Set(ref _state, value)) Raise(nameof(StateText)); }
    }

    /// <summary>Why the last attempt failed; shown only as a tooltip and in Details.</summary>
    public string? Detail
    {
        get => _detail.Length == 0 ? null : _detail;
        set => Set(ref _detail, value ?? "");
    }

    public string StateText => _state switch
    {
        LinkState.Playing => "Playing",
        LinkState.Connecting => "Connecting…",
        LinkState.Waiting => "Reconnecting…",
        _ => "Off",
    };

    public int Volume
    {
        get => _volume;
        set
        {
            if (!Set(ref _volume, Math.Clamp(value, 0, 100))) return;
            Settings.Volume = _volume;
            Raise(nameof(VolumeText));
            VolumeChanged?.Invoke(this);
            PreferencesChanged?.Invoke(this);
        }
    }

    public string VolumeText => $"{_volume}%";

    public SoundMode Sound
    {
        get => _sound;
        set
        {
            if (!Set(ref _sound, value)) return;
            Settings.Sound = value;
            PreferencesChanged?.Invoke(this);
        }
    }

    public SpeakerPref ToPreference() => new()
    {
        Name = Name,
        Model = ModelName,
        Enabled = _enabled,
        Level = _volume,
        Sound = _sound,
        Finish = ChosenFinish,
    };
}
