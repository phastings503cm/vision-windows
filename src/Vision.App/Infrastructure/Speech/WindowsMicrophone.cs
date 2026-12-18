using System.Runtime.InteropServices;
using Vision.Core;
using Windows.Media.Devices;

namespace Vision.App.Infrastructure.Speech;

// MARK: - The microphone: is there one, how loud is it, did it change
//
// The listening bar's meter reads the default recording device's own peak meter (Core Audio's IAudioMeterInformation)
// rather than opening a second audio stream: the recognizer is already capturing, so the endpoint meter is live whichever
// engine listens, and nothing else touches the sound. It reads about fifteen times a second on a timer thread, as Vision for
// macOS measures every 0.066 s; the level is put on the meter's scale here and smoothed by the controller. A headset plugged
// in or taken away is Windows.Media.Devices' DefaultAudioCaptureDeviceChanged (Vision for macOS: its audio engine's
// configuration change).

public sealed class WindowsMicrophone : IDictationAudio
{
    public static WindowsMicrophone Shared { get; } = new();

    private readonly Lock _lock = new();
    private Timer? _timer;
    private IAudioMeterInformation? _meter;
    private IMMDevice? _device;
    private Action? _changed;
    /// <summary>Counts starts and stops, so a meter still being set up when it is stopped (or started again) never runs.</summary>
    private int _generation;

    private const int Capture = 1;      // eCapture
    private const int ConsoleRole = 0;  // eConsole
    private const int AllContexts = 23; // CLSCTX_ALL
    private const int NotFound = unchecked((int)0x80070490);
    private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(66);

    public bool HasMicrophone()
    {
        try
        {
            var enumerator = Enumerator();
            try
            {
                var found = enumerator.GetDefaultAudioEndpoint(Capture, ConsoleRole, out var device);
                if (found == 0 && device is not null) Marshal.ReleaseComObject(device);
                return found == 0;
            }
            finally
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
        catch (Exception error) when (error is COMException or InvalidCastException or PlatformNotSupportedException)
        {
            // No Core Audio to ask: let the recognizer find out for itself.
            return error.HResult != NotFound;
        }
    }

    public void StartMeter(Action<double> onLevel)
    {
        StopMeter();
        int generation;
        lock (_lock) generation = _generation;
        // COM off the UI thread, on the thread pool like the timer that reads it.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var enumerator = Enumerator();
                IMMDevice? device = null;
                try
                {
                    if (enumerator.GetDefaultAudioEndpoint(Capture, ConsoleRole, out device) != 0 || device is null) return;
                    var iid = typeof(IAudioMeterInformation).GUID;
                    if (device.Activate(ref iid, AllContexts, IntPtr.Zero, out var activated) != 0 || activated is not IAudioMeterInformation meter)
                    {
                        Marshal.ReleaseComObject(device);
                        return;
                    }
                    lock (_lock)
                    {
                        if (generation != _generation)
                        {
                            Marshal.ReleaseComObject(meter);
                            Marshal.ReleaseComObject(device);
                            return;
                        }
                        _device = device;
                        _meter = meter;
                        _timer = new Timer(_ => Read(onLevel), null, Every, Every);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(enumerator);
                }
            }
            catch (Exception error) when (error is COMException or InvalidCastException or PlatformNotSupportedException)
            {
                // No meter: the bar's bars stay low; listening goes on.
            }
        });
    }

    private void Read(Action<double> onLevel)
    {
        float peak;
        lock (_lock)
        {
            if (_meter is not { } meter) return;
            try
            {
                if (meter.GetPeakValue(out peak) != 0) return;
            }
            catch (COMException)
            {
                return;
            }
        }
        onLevel(DictationMeter.Level(peak));
    }

    public void StopMeter()
    {
        Timer? timer;
        IAudioMeterInformation? meter;
        IMMDevice? device;
        lock (_lock)
        {
            _generation++;
            (timer, meter, device) = (_timer, _meter, _device);
            (_timer, _meter, _device) = (null, null, null);
        }
        timer?.Dispose();
        if (meter is not null) Marshal.ReleaseComObject(meter);
        if (device is not null) Marshal.ReleaseComObject(device);
    }

    public event Action? DefaultMicrophoneChanged
    {
        add
        {
            lock (_lock)
            {
                if (_changed is null) MediaDevice.DefaultAudioCaptureDeviceChanged += OnDefaultChanged;
                _changed += value;
            }
        }
        remove
        {
            lock (_lock)
            {
                _changed -= value;
                if (_changed is null) MediaDevice.DefaultAudioCaptureDeviceChanged -= OnDefaultChanged;
            }
        }
    }

    private void OnDefaultChanged(object? sender, DefaultAudioCaptureDeviceChangedEventArgs args)
    {
        if (args.Role != AudioDeviceRole.Default) return;
        Action? changed;
        lock (_lock) changed = _changed;
        changed?.Invoke();
    }

    private static IMMDeviceEnumerator Enumerator() => (IMMDeviceEnumerator)new MMDeviceEnumerator();

    // MARK: Core Audio

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? instance);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }
}
