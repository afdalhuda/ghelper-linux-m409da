using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GHelper.Linux.Input;

/// <summary>Observes physical keyboard, mouse and touchpad activity without
/// grabbing or consuming input. Devices are re-scanned periodically for hotplug.</summary>
public sealed class KeyboardActivityMonitor : IDisposable
{
    private const ushort EV_REL = 0x02;
    private const ushort EV_MAX = 0x1f;
    private const int PollIntervalMs = 1000;
    private const int RescanMs = 5000;
    private volatile bool _running;
    private Thread? _thread;
    private int _lastDeviceCount = -1;

    public event Action? Activity;

    public void Start()
    {
        if (_running)
            return;
        _running = true;
        _thread = new Thread(EventLoop)
        {
            Name = "KeyboardActivityMonitor",
            IsBackground = true
        };
        _thread.Start();
    }

    private void EventLoop()
    {
        while (_running)
        {
            var devices = DiscoverDevices();
            if (devices.Count != _lastDeviceCount)
            {
                _lastDeviceCount = devices.Count;
                Helpers.Logger.WriteLine($"KeyboardActivityMonitor: tracking {devices.Count} keyboard/mouse/touchpad input devices");
            }
            if (devices.Count == 0)
            {
                Thread.Sleep(PollIntervalMs);
                continue;
            }

            long rescanAt = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * RescanMs / 1000.0);
            try
            {
                var poll = devices.Select(d => new EvdevInterop.Pollfd
                {
                    fd = d.Fd,
                    events = EvdevInterop.POLLIN
                }).ToArray();
                IntPtr buffer = Marshal.AllocHGlobal(EvdevInterop.InputEventSize);
                try
                {
                    while (_running)
                    {
                        long leftTicks = rescanAt - Stopwatch.GetTimestamp();
                        if (leftTicks <= 0)
                            break;
                        int waitMs = Math.Min(PollIntervalMs,
                            Math.Max(1, (int)(leftTicks * 1000 / Stopwatch.Frequency)));
                        int rc = EvdevInterop.poll(poll, (ulong)poll.Length, waitMs);
                        if (rc < 0)
                        {
                            if (Marshal.GetLastWin32Error() == 4) // EINTR
                                continue;
                            break;
                        }
                        if (rc == 0)
                            continue;

                        for (int i = 0; i < poll.Length; i++)
                        {
                            if ((poll[i].revents & (EvdevInterop.POLLERR | EvdevInterop.POLLHUP | EvdevInterop.POLLNVAL)) != 0)
                            {
                                rescanAt = 0;
                                break;
                            }
                            if ((poll[i].revents & EvdevInterop.POLLIN) == 0)
                                continue;
                            DrainDevice(devices[i], buffer);
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch (Exception ex)
            {
                Helpers.Logger.WriteLine($"KeyboardActivityMonitor: {ex.Message}");
            }
            finally
            {
                foreach (var device in devices)
                    EvdevInterop.close(device.Fd);
            }
        }
    }

    private void DrainDevice(InputDevice device, IntPtr buffer)
    {
        while (_running)
        {
            long count = EvdevInterop.read(device.Fd, buffer, EvdevInterop.InputEventSize);
            if (count != EvdevInterop.InputEventSize)
                return;

            var ev = Marshal.PtrToStructure<EvdevInterop.InputEvent>(buffer);
            bool activity = ev.type switch
            {
                EvdevInterop.EV_KEY => ev.value == 1 || (device.Keyboard && ev.value == 2),
                EV_REL => device.Mouse,
                EvdevInterop.EV_ABS => device.Touchpad,
                _ => false
            };
            if (activity)
                Activity?.Invoke();
        }
    }

    private static List<InputDevice> DiscoverDevices()
    {
        var devices = new List<InputDevice>();
        if (!Directory.Exists("/dev/input"))
            return devices;

        foreach (string path in Directory.EnumerateFiles("/dev/input", "event*"))
        {
            int fd = EvdevInterop.open(path,
                EvdevInterop.O_RDONLY | EvdevInterop.O_NONBLOCK | EvdevInterop.O_CLOEXEC);
            if (fd < 0)
                continue;

            try
            {
                byte[] eventTypes = ReadBits(fd, EvdevInterop.EVIOCGBIT(0, (EV_MAX / 8) + 1), (EV_MAX / 8) + 1);
                byte[] keys = ReadBits(fd, EvdevInterop.EVIOCGBIT(EvdevInterop.EV_KEY, 96), 96);
                byte[] rel = ReadBits(fd, EvdevInterop.EVIOCGBIT(EV_REL, 16), 16);
                byte[] abs = ReadBits(fd, EvdevInterop.EVIOCGBIT(EvdevInterop.EV_ABS, 8), 8);

                bool hasKey = HasBit(eventTypes, EvdevInterop.EV_KEY);
                bool hasRel = HasBit(eventTypes, EV_REL) && HasBit(rel, 0x00); // REL_X
                bool hasAbs = HasBit(eventTypes, EvdevInterop.EV_ABS);
                bool keyboard = hasKey && (HasBit(keys, 30) || HasBit(keys, 16)); // KEY_A / KEY_Q
                bool mouse = hasRel;
                bool touchpad = hasAbs && (HasBit(keys, 0x14a) || HasBit(keys, 0x145)
                    || HasBit(abs, 0x35)); // BTN_TOUCH / BTN_TOOL_FINGER / ABS_MT_POSITION_X

                if (keyboard || mouse || touchpad)
                    devices.Add(new InputDevice(fd, keyboard, mouse, touchpad));
                else
                    EvdevInterop.close(fd);
            }
            catch
            {
                EvdevInterop.close(fd);
            }
        }
        return devices;
    }

    private static byte[] ReadBits(int fd, ulong request, int size)
    {
        var bytes = new byte[size];
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (int i = 0; i < size; i++)
                Marshal.WriteByte(buffer, i, 0);
            if (EvdevInterop.ioctl_buf(fd, request, buffer) >= 0)
                Marshal.Copy(buffer, bytes, 0, size);
            return bytes;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool HasBit(byte[] bits, int code)
    {
        int index = code / 8;
        return index >= 0 && index < bits.Length && (bits[index] & (1 << (code % 8))) != 0;
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(1500);
        _thread = null;
    }

    private readonly record struct InputDevice(int Fd, bool Keyboard, bool Mouse, bool Touchpad);
}
