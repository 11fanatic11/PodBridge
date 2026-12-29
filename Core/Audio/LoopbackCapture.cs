using System.Runtime.InteropServices;

namespace PodBridge.Core.Audio;

public sealed record CaptureSource(string Id, string Name, bool IsInput);

/// <summary>
/// Captures from a Windows audio device, converted by Windows to 44.1 kHz stereo: either whatever is
/// playing on an output (WASAPI loopback) or what is coming into an input, such as a line-in jack.
/// With no device id it follows the current default output.
/// </summary>
public sealed class LoopbackCapture : IAudioSource
{
    private readonly AudioBuffer _buffer = new();
    private readonly string? _deviceId;
    private readonly Action<string> _log;
    private readonly Thread _thread;
    private volatile bool _running = true;
    private RealTime.Ticker? _ticker;
    private bool _noRaw;
    private volatile float _gain = 1;

    /// <summary>Multiplies the captured sound, for quiet inputs. 1 leaves it as it is.</summary>
    public float Gain { get => _gain; set => _gain = value; }

    public LoopbackCapture(string? deviceId = null, Action<string>? log = null)
    {
        _deviceId = deviceId;
        _log = log ?? (_ => { });
        _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Loopback capture" };
        _thread.Start();
    }

    /// <summary>Total frames captured; stays flat while nothing is playing.</summary>
    public long FramesCaptured { get; private set; }

    public void Read(short[] stereo) => _buffer.Read(stereo);

    /// <summary>Times the audio ran out mid-sound since the last call, and how much is now held in reserve.</summary>
    public (int Dropouts, int ReserveMs) TakeDropouts() => (_buffer.TakeDropouts(), _buffer.ReserveMs);

    /// <summary>Every active output, then every active input.</summary>
    public static List<CaptureSource> Devices()
    {
        var result = new List<CaptureSource>();
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        foreach (int flow in new[] { Render, Recording })
        {
            Check(enumerator.EnumAudioEndpoints(flow, 1 /* active */, out var collection));
            Check(collection.GetCount(out int count));
            for (int i = 0; i < count; i++)
            {
                Check(collection.Item(i, out var device));
                Check(device.GetId(out var id));
                result.Add(new CaptureSource(id, FriendlyName(device), flow == Recording));
                Marshal.ReleaseComObject(device);
            }
            Marshal.ReleaseComObject(collection);
        }
        Marshal.ReleaseComObject(enumerator);
        return result;
    }

    private const int Render = 0;
    private const int Recording = 1;

    private static bool IsInput(IMMDevice device)
    {
        Check(((IMMEndpoint)device).GetDataFlow(out int flow));
        return flow == Recording;
    }

    /// <summary>
    /// Asks for an input's sound as it arrives, without the noise suppression and level changes Windows
    /// applies for voice. Not every driver offers this; returns false and changes nothing if so.
    /// </summary>
    private static bool TryRequestRaw(IAudioClient client)
    {
        if (client is not IAudioClient2 client2) return false;
        var properties = new ClientProperties { Size = Marshal.SizeOf<ClientProperties>(), Options = 1 /* RAW */ };
        return client2.SetClientProperties(ref properties) >= 0;
    }

    private static string FriendlyName(IMMDevice device)
    {
        Check(device.OpenPropertyStore(0, out var store));
        var key = new PropertyKey { Format = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 };
        Check(store.GetValue(ref key, out var value));
        string name = value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) ?? "" : "";
        PropVariantClear(ref value);
        Marshal.ReleaseComObject(store);
        return name;
    }

    private static string? DefaultId(IMMDeviceEnumerator enumerator)
    {
        if (enumerator.GetDefaultAudioEndpoint(0, 0, out var device) < 0) return null;
        device.GetId(out var id);
        Marshal.ReleaseComObject(device);
        return id;
    }

    private void Run()
    {
        using var ticker = RealTime.Enter();
        _ticker = ticker;
        string? lastError = null;
        while (_running)
        {
            try
            {
                Capture();
                lastError = null;
            }
            catch (Exception e) when (e is COMException or InvalidCastException or UnauthorizedAccessException or ArgumentException)
            {
                if (e.Message != lastError) _log($"audio capture: {e.Message} (retrying)");
                lastError = e.Message;
                Thread.Sleep(1000);
            }
        }
    }

    private void Capture()
    {
        const int Loopback = 0x00020000;
        const int AutoConvert = unchecked((int)0x80000000);
        const int DefaultQualitySrc = 0x08000000;

        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        var format = IntPtr.Zero;
        try
        {
            if (_deviceId == null) Check(enumerator.GetDefaultAudioEndpoint(0, 0, out device));
            else Check(enumerator.GetDevice(_deviceId, out device));
            Check(device.GetId(out var openedId));
            bool input = IsInput(device);

            var clientId = typeof(IAudioClient).GUID;
            Check(device.Activate(ref clientId, 23, IntPtr.Zero, out var activated));
            client = (IAudioClient)activated;
            bool raw = input && !_noRaw && TryRequestRaw(client);

            var wave = new WaveFormat
            {
                FormatTag = 3,                 // IEEE float
                Channels = 2,
                SamplesPerSecond = 44100,
                BitsPerSample = 32,
                BlockAlign = 8,
                AverageBytesPerSecond = 44100 * 8,
            };
            format = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormat>());
            Marshal.StructureToPtr(wave, format, false);
            int flags0 = AutoConvert | DefaultQualitySrc | (input ? 0 : Loopback);
            int initialized = client.Initialize(0, flags0, 2_000_000, 0, format, IntPtr.Zero);
            if (initialized < 0 && raw)
            {
                _noRaw = true;            // this driver will not convert raw audio; reopen with processing
                return;
            }
            Check(initialized);

            var captureId = typeof(IAudioCaptureClient).GUID;
            Check(client.GetService(ref captureId, out var service));
            capture = (IAudioCaptureClient)service;
            Check(client.Start());
            _log($"capturing {(input ? "input" : "output")} \"{FriendlyName(device)}\"{(raw ? " (unprocessed)" : "")}");

            var samples = new float[44100];
            long nextDeviceCheck = Environment.TickCount64 + 1000;
            while (_running)
            {
                Check(capture.GetNextPacketSize(out int pending));
                while (pending > 0)
                {
                    Check(capture.GetBuffer(out var data, out int frames, out int flags, out _, out _));
                    int count = Math.Min(frames * 2, samples.Length);
                    if ((flags & 2) != 0) Array.Clear(samples, 0, count);
                    else Marshal.Copy(data, samples, 0, count);
                    Check(capture.ReleaseBuffer(frames));
                    float gain = _gain;
                    if (gain != 1)
                        for (int i = 0; i < count; i++) samples[i] *= gain;
                    _buffer.Write(samples.AsSpan(0, count));
                    FramesCaptured += frames;
                    Check(capture.GetNextPacketSize(out pending));
                }

                if (_deviceId == null && Environment.TickCount64 >= nextDeviceCheck)
                {
                    nextDeviceCheck = Environment.TickCount64 + 1000;
                    var current = DefaultId(enumerator);
                    if (current != null && current != openedId) return;   // reopen on the new default
                }
                _ticker!.Wait();
            }
            client.Stop();
        }
        finally
        {
            if (format != IntPtr.Zero) Marshal.FreeHGlobal(format);
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            if (device != null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(enumerator);
        }
    }

    public void Dispose()
    {
        _running = false;
        _thread.Join(2000);
    }

    private static void Check(int result)
    {
        if (result < 0) Marshal.ThrowExceptionForHR(result);
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort FormatTag;
        public ushort Channels;
        public int SamplesPerSecond;
        public int AverageBytesPerSecond;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public int Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public IntPtr Pointer;
        public IntPtr Extra;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int flags, long bufferDuration, long periodicity, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out int frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out int frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientProperties
    {
        public int Size;
        public int IsOffload;
        public int Category;
        public int Options;
    }

    /// <summary>IAudioClient2: the IAudioClient methods have to be listed first to keep the order.</summary>
    [ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient2
    {
        [PreserveSig] int Initialize(int shareMode, int flags, long bufferDuration, long periodicity, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out int frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out int frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        [PreserveSig] int IsOffloadCapable(int category, out int capable);
        [PreserveSig] int SetClientProperties(ref ClientProperties properties);
    }

    [ComImport, Guid("1BE09788-6894-4089-8586-9A2A6C265AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMEndpoint
    {
        [PreserveSig] int GetDataFlow(out int dataFlow);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out int frames, out int flags, out long devicePosition, out long qpcPosition);
        [PreserveSig] int ReleaseBuffer(int frames);
        [PreserveSig] int GetNextPacketSize(out int frames);
    }
}
