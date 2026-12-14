using GHelper.Linux.Helpers;
using GHelper.Linux.I18n;
using GHelper.Linux.Platform.Linux;

namespace GHelper.Linux.Fan;

/// <summary>
/// Experimental manual fan control, port of the Windows g-helper experimental
/// build. On models with no writable fan curve it can also use the kernel's
/// basic ASUS PWM mode switch, forcing full speed at a CPU threshold and
/// returning to firmware auto below a hysteresis threshold. Fans go back to
/// firmware control on stop, app exit, helper death or when CPU temp is lost.
/// </summary>
public static class ManualFanService
{
    public const string ConfigKey = "fan_manual";

    private const int TickMs = 1000;
    private const int MaxHelperErrors = 5;
    private const int TempCpuDevId = 0x00120094;
    private const int TempGpuDevId = 0x00120097;
    private const int SimpleFanOnTempDefault = 70;
    private const int SimpleFanOffTempDefault = 68;

    private static readonly object _lock = new();
    private static System.Timers.Timer? _timer;
    private static bool _busy;
    private static bool _unsupported; // probe failed once, do not respawn on every mode change
    private static EcFanChannel? _channel;
    private static ManualFanPolicy _policy = new();
    private static int _fans;
    private static int _errors;
    private static bool _simplePwmMode;
    private static bool _simpleFanBoost;

    public static bool Enabled => AppConfig.Is(ConfigKey);
    public static bool Running { get; private set; }
    public static string CurrentStatus { get; private set; } = "";

    /// <summary>Fans window text: duties while running, the reason when it
    /// could not start, "" when stopped.</summary>
    public static event Action<string>? StatusChanged;

    /// <summary>Match the follower to config. Called on every mode apply and
    /// on user toggles. interactive allows a pkexec prompt; mode changes only
    /// try sudo -n so no dialog pops at boot. Legacy PWM mode is independent
    /// of per-mode curve auto-apply.</summary>
    public static void Sync(bool interactive = false)
    {
        lock (_lock)
        {
            if (interactive)
                _unsupported = false;
            bool simplePwmAvailable = App.Wmi is LinuxAsusWmi simpleWmi && simpleWmi.SupportsSimpleFanMode;
            if (!Enabled || (!simplePwmAvailable && !AppConfig.IsMode("auto_apply_fans")))
            {
                Stop();
                return;
            }
            if (_unsupported)
                return;
            if (!Start(interactive) && interactive)
                AppConfig.Set(ConfigKey, 0);
        }
    }

    // caller holds _lock
    private static bool Start(bool interactive)
    {
        if (Running)
            return true;
        if (App.Wmi is not LinuxAsusWmi wmi)
            return Fail(unsupported: true);

        // Prefer the validated EC HealthyTable channel when it responds and
        // its tach agrees with hwmon. That path supports per-temperature fan
        // duties. If this model/firmware does not expose it, retain the safe
        // pwm_enable full-speed/firmware-auto threshold fallback.
        var channel = EcFanChannel.Open(interactive, wmi.GetFanRpm(0), out bool authFailed);
        if (channel != null)
        {
            _channel = channel;
            _fans = channel.Probe.Fans;
            _policy = new ManualFanPolicy();
            _errors = 0;
            _simplePwmMode = false;
            StartTimer();
            Running = true;
            Logger.WriteLine($"ManualFan: EC fan curve started, {_fans} fans, {channel.Probe.Link} link, table {channel.Probe.Version}");
            return true;
        }

        if (wmi.SupportsSimpleFanMode)
        {
            // Basic PWM mode supports only full-speed or firmware automatic.
            if (!wmi.SetSimpleFanMode(fullSpeed: false, interactive: interactive))
                return Fail(unsupported: !interactive || authFailed);

            _simplePwmMode = true;
            _simpleFanBoost = false;
            _errors = 0;
            StartTimer();
            Running = true;
            int onTemp = SimpleFanOnTemp;
            int offTemp = GetSimpleFanOffTemp(onTemp);
            Status(Labels.Format("manual_fan_simple_auto", "—", onTemp, offTemp));
            Logger.WriteLine($"ManualFan: EC curve unavailable; basic ASUS PWM mode started, full speed at {onTemp}°C, auto at {offTemp}°C");
            return true;
        }

        return Fail(unsupported: !authFailed);
    }

    private static void StartTimer()
    {
        _timer?.Stop();
        _timer?.Dispose();
        _timer = new System.Timers.Timer(TickMs);
        _timer.Elapsed += (_, _) => Tick();
        _timer.Start();
    }

    private static bool Fail(bool unsupported)
    {
        _unsupported = unsupported;
        Status(Labels.Get(unsupported ? "manual_fan_unsupported" : "sysfiles_auth_cancelled"));
        return false;
    }

    /// <summary>Stop and hand the fans back to the BIOS.</summary>
    public static void Stop()
    {
        lock (_lock)
        {
            if (!Running)
                return;
            Running = false;
            _timer?.Stop();
            _timer?.Dispose();
            _timer = null;
            if (_simplePwmMode && App.Wmi is LinuxAsusWmi simpleWmi)
            {
                if (!simpleWmi.SetSimpleFanMode(fullSpeed: false))
                    Logger.WriteLine("ManualFan: failed to restore ASUS firmware fan mode");
                _simplePwmMode = false;
                _simpleFanBoost = false;
            }
            else
            {
                _channel?.Dispose();
                _channel = null;
            }
            Status("");
            Logger.WriteLine("ManualFan: stopped");
        }
    }

    private static void Status(string text)
    {
        CurrentStatus = text;
        StatusChanged?.Invoke(text);
    }

    private static void Tick()
    {
        if (_busy || !Running)
            return;
        _busy = true;
        try
        {
            // hold the lock so Stop cannot release the EC mid-write
            lock (_lock)
            {
                if (Running)
                    TickCore();
            }
        }
        catch (Exception e)
        {
            Logger.WriteLine($"ManualFan: tick error: {e.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    private static void TickCore()
    {
        if (App.Wmi is not LinuxAsusWmi wmi)
            return;

        if (_simplePwmMode)
        {
            TickSimpleFanMode(wmi);
            return;
        }

        var channel = _channel;
        if (channel == null)
            return;

        bool wasHot = _policy.Overheat;
        var blend = new FanBlend(AppConfig.Get("fan_hysteresis", 6), AppConfig.Get("fan_shift", 50), AppConfig.Get("fan_avg", -1));
        var step = _policy.Next(wmi.DeviceGet(TempCpuDevId), wmi.DeviceGet(TempGpuDevId), _fans, blend, Curve);
        if (_policy.Overheat != wasHot)
            Logger.WriteLine($"ManualFan: overheat {(_policy.Overheat ? "on, full speed" : "off")}");

        if (step.GiveBack)
        {
            // no CPU temp = flying blind, give the fans back
            Logger.WriteLine("ManualFan: CPU temp unavailable, stopping");
            Task.Run(Stop);
            return;
        }
        if (step.Duty == null)
            return;

        if (!channel.Set(step.Duty.Select(ManualFanMath.ToDuty255).ToArray()))
        {
            if (!channel.Alive || ++_errors >= MaxHelperErrors)
            {
                Logger.WriteLine("ManualFan: EC not answering, stopping");
                Task.Run(Stop);
            }
            return;
        }
        _errors = 0;
        Status(string.Join("  ", step.Duty.Select((d, fan) => $"{(fan == 0 ? "CPU" : fan == 1 ? "GPU" : "Mid")} {d}%")));
    }

    private static void TickSimpleFanMode(LinuxAsusWmi wmi)
    {
        int onTemp = SimpleFanOnTemp;
        int offTemp = GetSimpleFanOffTemp(onTemp);
        int cpuTemp = wmi.DeviceGet(TempCpuDevId);

        if (cpuTemp < 0)
        {
            if (_simpleFanBoost && !wmi.SetSimpleFanMode(fullSpeed: false))
            {
                Logger.WriteLine("ManualFan: CPU temperature lost and ASUS auto fan mode could not be restored");
                Task.Run(Stop);
                return;
            }
            _simpleFanBoost = false;
            Status(Labels.Get("manual_fan_simple_no_temp"));
            return;
        }

        if (!_simpleFanBoost && cpuTemp >= onTemp)
        {
            if (!wmi.SetSimpleFanMode(fullSpeed: true))
            {
                Logger.WriteLine("ManualFan: ASUS full-speed fan write failed");
                Task.Run(Stop);
                return;
            }
            _simpleFanBoost = true;
            Logger.WriteLine($"ManualFan: CPU {cpuTemp}°C, ASUS fan forced to full speed");
        }
        else if (_simpleFanBoost && cpuTemp <= offTemp)
        {
            if (!wmi.SetSimpleFanMode(fullSpeed: false))
            {
                Logger.WriteLine("ManualFan: ASUS firmware fan restore failed");
                Task.Run(Stop);
                return;
            }
            _simpleFanBoost = false;
            Logger.WriteLine($"ManualFan: CPU {cpuTemp}°C, ASUS fan returned to firmware auto");
        }

        Status(_simpleFanBoost
            ? Labels.Format("manual_fan_simple_fullspeed", cpuTemp, offTemp)
            : Labels.Format("manual_fan_simple_auto", cpuTemp, onTemp, offTemp));
    }

    public static int SimpleFanOnTemp
        => Math.Clamp(AppConfig.Get("fan_manual_on_temp", SimpleFanOnTempDefault), 50, 110);

    public static int SimpleFanOffTemp
        => GetSimpleFanOffTemp(SimpleFanOnTemp);

    private static int GetSimpleFanOffTemp(int onTemp)
        => Math.Clamp(AppConfig.Get("fan_manual_off_temp", SimpleFanOffTempDefault), 40, onTemp - 1);

    private static byte[] Curve(int fan)
    {
        byte[] curve = AppConfig.GetFanConfig(fan);
        return curve.Length == 16 ? curve : AppConfig.GetDefaultCurve(fan);
    }
}
