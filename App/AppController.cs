using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32;
using PodBridge.Core.AirPlay;
using PodBridge.Core.Audio;

namespace PodBridge.App;

public sealed record DeviceChoice(string? Id, string Name, bool IsInput = false)
{
    public override string ToString() => Name;          // what screen readers announce
}

/// <summary>All application logic. Lives on the UI thread; network work is pushed to the thread pool.</summary>
public sealed class AppController : Observable
{
    /// <summary>How far behind the PC the speakers play. Kept as small as is still reliable on a home network.</summary>
    private const int LatencyMs = 50;

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly CancellationTokenSource _cts = new();
    private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
    private readonly HashSet<string> _volumeDirty = new();
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _volumeTimer;
    private readonly DispatcherTimer _healthTimer;
    private StreamEngine? _engine;
    private SwitchSource? _source;
    private LoopbackCapture? _capture;
    private string _status = "Looking for HomePods…";
    private string _emptyText = "Looking for HomePods…";
    private bool _firewallProblem;
    private bool _chimePlaying;
    private bool _pictureWarningLogged;

    public ObservableCollection<SpeakerVM> Speakers { get; } = new();
    public ObservableCollection<DeviceChoice> Devices { get; } = new();
    public event Action<string>? LogLine;

    public AppController()
    {
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); _settings.Save(); };
        _volumeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _volumeTimer.Tick += (_, _) => FlushVolumes();
        _healthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _healthTimer.Tick += (_, _) => ReportHealth();
    }

    public AppSettings Settings => _settings;

    public string Status { get => _status; private set => Set(ref _status, value); }

    /// <summary>Shown in place of the list while it is empty.</summary>
    public string EmptyText { get => _emptyText; private set => Set(ref _emptyText, value); }

    public bool HasSpeakers => Speakers.Count > 0;

    public bool FirewallProblem { get => _firewallProblem; private set => Set(ref _firewallProblem, value); }

    public bool CanChime => !_chimePlaying && AnyPlaying;

    public bool AnyPlaying => Speakers.Any(s => s.State == LinkState.Playing);

    public float Level => _engine?.Peak ?? 0;

    /// <summary>Sets every connected speaker to exactly this volume.</summary>
    public int MasterVolume
    {
        get => _settings.MasterVolume;
        set
        {
            _settings.MasterVolume = Math.Clamp(value, 0, 100);
            foreach (var vm in Speakers.Where(s => s.State is LinkState.Playing or LinkState.Connecting))
                vm.Volume = _settings.MasterVolume;
            Raise();
            Raise(nameof(MasterVolumeText));
            ScheduleSave();
        }
    }

    public string MasterVolumeText => $"{_settings.MasterVolume}%";

    public string? CaptureDevice => _settings.CaptureDevice;

    /// <summary>True when the source is an input (a jack or microphone) rather than the PC's own sound.</summary>
    public bool InputSelected => Devices.Any(d => d.IsInput && d.Id == _settings.CaptureDevice);

    public const int MaxInputBoost = 24;

    public int InputBoost
    {
        get => _settings.InputBoost;
        set
        {
            _settings.InputBoost = Math.Clamp(value, 0, MaxInputBoost);
            ApplyBoost();
            Raise();
            Raise(nameof(InputBoostText));
            ScheduleSave();
        }
    }

    public string InputBoostText => $"+{_settings.InputBoost} dB";

    private void ApplyBoost()
    {
        if (_capture != null) _capture.Gain = InputSelected ? (float)Math.Pow(10, _settings.InputBoost / 20.0) : 1;
    }

    public void Log(string message)
    {
        if (!_ui.CheckAccess())
        {
            _ui.BeginInvoke(() => Log(message));
            return;
        }
        LogLine?.Invoke($"{DateTime.Now:HH:mm:ss}  {message}");
    }

    public void Start()
    {
        Devices.Add(new DeviceChoice(null, "Default output (follows Windows)"));
        RefreshDevices();
        Raise(nameof(InputSelected));
        Speakers.CollectionChanged += (_, _) => Raise(nameof(HasSpeakers));
        _healthTimer.Start();
        _ = DiscoveryLoop();
        _ = ReconnectLoop();
        _ = CheckFirewallAsync();
    }

    public void RefreshDevices()
    {
        try
        {
            var devices = LoopbackCapture.Devices();
            for (int i = Devices.Count - 1; i >= 1; i--)
                if (devices.All(d => d.Id != Devices[i].Id)) Devices.RemoveAt(i);
            foreach (var device in devices)
                if (Devices.All(d => d.Id != device.Id))
                    Devices.Add(new DeviceChoice(device.Id, device.IsInput ? $"Input: {device.Name}" : device.Name, device.IsInput));
        }
        catch (Exception e)
        {
            Log($"could not list audio devices: {e.Message}");
        }
    }

    public void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    // ---- discovery -------------------------------------------------------------------------

    public async Task RescanAsync()
    {
        Status = "Looking for HomePods…";
        await ScanOnce();
    }

    private async Task DiscoveryLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            await ScanOnce();
            try { await Task.Delay(TimeSpan.FromSeconds(6), _cts.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ScanOnce()
    {
        List<SpeakerInfo> found;
        try { found = await Task.Run(() => Discovery.BrowseAsync(TimeSpan.FromSeconds(2.5), _cts.Token)); }
        catch (OperationCanceledException) { return; }

        var now = DateTime.UtcNow;
        foreach (var info in found.Where(s => s.IsHomePod && !s.NeedsPassword))
        {
            var vm = Speakers.FirstOrDefault(s => s.Id == info.Id);
            if (vm == null) vm = AddSpeaker(info);
            else vm.Info = info;
            vm.LastSeen = now;
            if (vm.Image == null) _ = LoadPictureAsync(vm);
        }

        // Only HomePods that are on the network are listed.
        foreach (var vm in Speakers.ToList())
            if (now - vm.LastSeen > TimeSpan.FromSeconds(30) && !vm.Busy && vm.State != LinkState.Playing)
                Speakers.Remove(vm);

        EmptyText = "No HomePods found. Make sure they are powered on and on the same network as this PC.";
        UpdateStatus();
        await StopEngineIfIdle();
    }

    private SpeakerVM AddSpeaker(SpeakerInfo info)
    {
        _settings.Speakers.TryGetValue(info.Id, out var pref);

        // Version 1.0 stored a baseline that was scaled by the master; keep what was audible then.
        int volume = pref?.Level
                     ?? (pref?.Volume is double old
                         ? (int)Math.Round(Math.Clamp(old * _settings.MasterVolume / 100.0, 0, 100))
                         : 30);

        var vm = new SpeakerVM(info, pref, volume);
        vm.EnabledChanged += OnEnabledChanged;
        vm.VolumeChanged += s => { _volumeDirty.Add(s.Id); _volumeTimer.Start(); };
        vm.PreferencesChanged += StorePreference;
        if (vm.Enabled) vm.State = LinkState.Waiting;   // on last time, so reconnect

        int at = 0;
        while (at < Speakers.Count && string.Compare(Speakers[at].Name, info.Name, StringComparison.CurrentCultureIgnoreCase) < 0) at++;
        Speakers.Insert(at, vm);
        if (pref != null) StorePreference(vm);
        Log($"found {info.Name} ({info.ModelName}, colour code {info.Color})");
        return vm;
    }

    private void StorePreference(SpeakerVM vm)
    {
        _settings.Speakers[vm.Id] = vm.ToPreference();
        ScheduleSave();
    }

    private async Task LoadPictureAsync(SpeakerVM vm)
    {
        var finish = vm.Finish;
        var image = await HomePodImages.LoadAsync(finish);
        if (image != null)
        {
            if (vm.Finish == finish) vm.Image = image;
        }
        else if (!_pictureWarningLogged)
        {
            _pictureWarningLogged = true;
            Log("could not download HomePod pictures from Apple yet; will keep trying");
        }
    }

    public async Task ChooseFinishAsync(SpeakerVM vm, Finish finish)
    {
        vm.ChosenFinish = finish.Key;
        vm.Finish = finish;
        StorePreference(vm);
        await LoadPictureAsync(vm);
    }

    // ---- connecting ------------------------------------------------------------------------

    private async Task ReconnectLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            foreach (var vm in Speakers.ToList())
            {
                if (vm.Enabled && !vm.Busy && vm.State is LinkState.Waiting && DateTime.UtcNow >= vm.RetryAt)
                    _ = ConnectAsync(vm);
            }
            try { await Task.Delay(1500, _cts.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async void OnEnabledChanged(SpeakerVM vm)
    {
        if (vm.Enabled)
        {
            vm.Failures = 0;
            vm.RetryAt = DateTime.MinValue;
            vm.Detail = null;
            await ConnectAsync(vm);
        }
        else
        {
            vm.State = LinkState.Off;
            vm.Detail = null;
            if (_engine != null) await Task.Run(() => _engine.RemoveAsync(vm.Id));
            await StopEngineIfIdle();
        }
        UpdateStatus();
    }

    private StreamEngine EnsureEngine()
    {
        if (_engine != null) return _engine;
        var capture = _capture = new LoopbackCapture(_settings.CaptureDevice, Log);
        ApplyBoost();
        _source = new SwitchSource(capture);
        var engine = new StreamEngine(_source, Log) { LatencyMs = LatencyMs };
        engine.SpeakerLost += (speaker, why) => _ui.BeginInvoke(() =>
        {
            var vm = Speakers.FirstOrDefault(s => s.Id == speaker.Id);
            if (vm == null) return;
            vm.State = vm.Enabled ? LinkState.Waiting : LinkState.Off;
            vm.Detail = "Disconnected: " + why;
            vm.RetryAt = DateTime.UtcNow.AddSeconds(3);
            UpdateStatus();
        });
        _engine = engine;
        return engine;
    }

    private async Task ConnectAsync(SpeakerVM vm)
    {
        if (vm.Busy) return;
        vm.Busy = true;
        vm.State = LinkState.Connecting;
        UpdateStatus();
        try
        {
            var engine = EnsureEngine();
            var info = vm.Info;
            await Task.Run(() => engine.AddAsync(info, vm.Settings));
            if (!vm.Enabled)
            {
                await Task.Run(() => engine.RemoveAsync(vm.Id));
                vm.State = LinkState.Off;
            }
            else
            {
                vm.State = LinkState.Playing;
                vm.Detail = null;
                vm.Failures = 0;
                vm.ResendsReported = 0;
                _volumeDirty.Add(vm.Id);      // in case a slider moved while connecting
                _volumeTimer.Start();
            }
        }
        catch (Exception e)
        {
            vm.Failures++;
            vm.State = vm.Enabled ? LinkState.Waiting : LinkState.Off;
            vm.Detail = e.Message;
            vm.RetryAt = DateTime.UtcNow.AddSeconds(Math.Min(30, 3 * vm.Failures));
            Log($"{vm.Name}: {e.Message}");
            if (e.Message.Contains("Firewall", StringComparison.OrdinalIgnoreCase)) FirewallProblem = true;
        }
        finally
        {
            vm.Busy = false;
            await StopEngineIfIdle();
            UpdateStatus();
        }
    }

    private async Task StopEngineIfIdle()
    {
        if (_engine == null || Speakers.Any(s => s.Enabled || s.Busy)) return;
        var engine = _engine;
        _engine = null;
        _source = null;
        await Task.Run(async () => await engine.DisposeAsync());
    }

    private void FlushVolumes()
    {
        _volumeTimer.Stop();
        var engine = _engine;
        var ids = _volumeDirty.ToList();
        _volumeDirty.Clear();
        if (engine == null) return;
        foreach (var id in ids)
            _ = Task.Run(async () =>
            {
                try { await engine.ApplyVolumeAsync(id); }
                catch (Exception e) { Log($"volume: {e.Message}"); }
            });
    }

    /// <summary>Notes anything that could be heard as a pop or gap, so the Details log can explain it.</summary>
    private void ReportHealth()
    {
        if (_engine == null) return;

        if (_capture?.TakeDropouts() is (> 0 and var dropouts, var reserve))
            Log($"audio from Windows arrived late {dropouts} time(s); now holding {reserve} ms in reserve");
        int late = _engine.TakeWorstDelayMs();
        if (late > 30) Log($"this PC was {late} ms late sending audio");

        foreach (var vm in Speakers.Where(s => s.State == LinkState.Playing))
        {
            int total = _engine.Statistics(vm.Id).Retransmits;
            if (total > vm.ResendsReported) Log($"{vm.Name}: {total - vm.ResendsReported} audio packets had to be re-sent");
            vm.ResendsReported = total;
        }
    }

    private void UpdateStatus()
    {
        int playing = Speakers.Count(s => s.State == LinkState.Playing);
        int connecting = Speakers.Count(s => s.State == LinkState.Connecting);
        Status = playing > 0 ? $"Playing on {playing} HomePod{(playing == 1 ? "" : "s")}"
            : connecting > 0 ? "Connecting…"
            : Speakers.Count == 0 ? "Looking for HomePods…"
            : "Switch a HomePod on to start";
        Raise(nameof(AnyPlaying));
        Raise(nameof(CanChime));
    }

    // ---- user actions ----------------------------------------------------------------------

    public async Task ChangeCaptureDeviceAsync(string? id)
    {
        if (_settings.CaptureDevice == id) return;
        _settings.CaptureDevice = id;
        ScheduleSave();
        Raise(nameof(InputSelected));
        if (_engine == null) return;

        var engine = _engine;
        _engine = null;
        _source = null;
        foreach (var vm in Speakers.Where(s => s.State is LinkState.Playing or LinkState.Connecting))
        {
            vm.State = vm.Enabled ? LinkState.Waiting : LinkState.Off;
            vm.RetryAt = DateTime.MinValue;
        }
        await Task.Run(async () => await engine.DisposeAsync());
        UpdateStatus();
    }

    public async Task PlayChimeAsync()
    {
        var source = _source;
        if (source == null || _chimePlaying) return;
        _chimePlaying = true;
        Raise(nameof(CanChime));
        source.Override = new ChimeSource();
        try { await Task.Delay(TimeSpan.FromSeconds(6)); }
        finally
        {
            source.Override = null;
            _chimePlaying = false;
            Raise(nameof(CanChime));
        }
    }

    public async Task FixFirewallAsync()
    {
        if (await Firewall.AddRuleAsync())
        {
            FirewallProblem = false;
            foreach (var vm in Speakers.Where(s => s.Enabled && s.State == LinkState.Waiting)) vm.RetryAt = DateTime.MinValue;
            Log("firewall rule added");
        }
        else
        {
            Log("firewall rule was not added (UAC declined or failed)");
        }
    }

    private async Task CheckFirewallAsync()
    {
        if (!await Firewall.HasRuleAsync()) Log("no Windows Firewall rule for PodBridge yet; Windows may ask to allow it");
    }

    public void SetStartWithWindows(bool on)
    {
        _settings.StartWithWindows = on;
        ScheduleSave();
        if (AppSettings.HomeOverride != null) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (on) key?.SetValue("PodBridge", $"\"{Firewall.ExePath}\" --minimized");
            else key?.DeleteValue("PodBridge", throwOnMissingValue: false);
        }
        catch (Exception e)
        {
            Log($"could not change startup setting: {e.Message}");
        }
    }

    public void SetStartMinimized(bool on)
    {
        _settings.StartMinimized = on;
        ScheduleSave();
    }

    public void SetLightTheme(bool light)
    {
        _settings.LightTheme = light;
        ScheduleSave();
    }

    public async Task ShutdownAsync()
    {
        _cts.Cancel();
        _healthTimer.Stop();
        _settings.Save();
        var engine = _engine;
        _engine = null;
        if (engine != null)
            await Task.WhenAny(Task.Run(async () => await engine.DisposeAsync()), Task.Delay(3000));
    }
}
