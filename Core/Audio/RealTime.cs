using System.Runtime.InteropServices;

namespace PodBridge.Core.Audio;

/// <summary>
/// Keeps the audio threads on time. Windows 11 stops honouring <c>timeBeginPeriod</c> once an app's window is
/// minimised or covered, so a 2 ms sleep then takes about 16 ms and the sound starts to crackle.
/// </summary>
public static class RealTime
{
    /// <summary>Asks Windows not to slow this program down while it is in the background.</summary>
    public static void OptOutOfThrottling()
    {
        var state = new PowerThrottling
        {
            Version = 1,
            ControlMask = 0x1 | 0x4,        // execution speed, timer resolution
            StateMask = 0,                  // off for both
        };
        SetProcessInformation(GetCurrentProcess(), 4 /* ProcessPowerThrottling */, ref state, Marshal.SizeOf<PowerThrottling>());
    }

    /// <summary>
    /// Call on an audio thread: schedules it as audio work and returns a short, accurate wait to use in its loop.
    /// </summary>
    public static Ticker Enter() => new();

    public sealed class Ticker : IDisposable
    {
        private readonly IntPtr _timer;
        private readonly IntPtr _task;

        internal Ticker()
        {
            int index = 0;
            _task = AvSetMmThreadCharacteristicsW("Pro Audio", ref index);
            // A high resolution timer keeps its precision whatever the window is doing.
            _timer = CreateWaitableTimerExW(IntPtr.Zero, null, 0x2 /* HIGH_RESOLUTION */, 0x1F0003);
        }

        /// <summary>Waits about two milliseconds.</summary>
        public void Wait()
        {
            long due = -20_000;             // relative, in 100 ns units
            if (_timer != IntPtr.Zero && SetWaitableTimer(_timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                WaitForSingleObject(_timer, 100);
            else
                Thread.Sleep(2);
        }

        public void Dispose()
        {
            if (_timer != IntPtr.Zero) CloseHandle(_timer);
            if (_task != IntPtr.Zero) AvRevertMmThreadCharacteristics(_task);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottling
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool SetProcessInformation(IntPtr process, int kind, ref PowerThrottling info, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll")] private static extern bool SetWaitableTimer(IntPtr timer, ref long due, int period, IntPtr routine, IntPtr argument, bool resume);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("avrt.dll", CharSet = CharSet.Unicode)] private static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref int index);
    [DllImport("avrt.dll")] private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);
}
