using System.Text.RegularExpressions;
using GHelper.Linux.Helpers;

namespace GHelper.Linux.Platform.Linux;

/// <summary>
/// Raw ACPI/WMI access via the asus-nb-wmi kernel debugfs interface.
///
/// The kernel's asus-wmi driver exposes DSTS (device status) and DEVS (device set)
/// methods via debugfs at /sys/kernel/debug/asus-nb-wmi/. This bypasses the sysfs
/// presence-bit check that prevents some 2020-2021 models from exposing dgpu_disable
/// despite the firmware supporting GPUEco (device 0x00090020).
///
/// Requires root - all calls use pkexec. Must be explicitly enabled via "raw_wmi" config.
///
/// ACPI device IDs (from linux/platform_data/x86/asus-wmi.h + Windows g-helper):
///   0x00090020 - dGPU disable / GPUEco (ROG/TUF)
///   0x00090120 - dGPU disable / GPUEco (Vivobook/Zenbook)
///   0x00090016 - GPU MUX switch (ROG/TUF)
///   0x00090026 - GPU MUX switch (Vivobook)
///   0x00090018 - eGPU connected (read-only)
///   0x00090019 - eGPU enable/disable
///   0x00120099 - dGPU base TGP watts (read-only)
/// </summary>
public static class AsusWmiDebugfs
{
    // GPU-related ACPI device IDs
    public const uint DEVID_DGPU = 0x00090020;
    public const uint DEVID_DGPU_VIVO = 0x00090120;
    public const uint DEVID_GPU_MUX = 0x00090016;
    public const uint DEVID_GPU_MUX_VIVO = 0x00090026;
    public const uint DEVID_EGPU_CONNECTED = 0x00090018;
    public const uint DEVID_EGPU = 0x00090019;
    public const uint DEVID_DGPU_BASE_TGP = 0x00120099;

    // All probed device IDs (order matters - matches output parsing)
    private static readonly uint[] ProbeIds =
    {
        DEVID_DGPU, DEVID_DGPU_VIVO, DEVID_GPU_MUX, DEVID_GPU_MUX_VIVO,
        DEVID_EGPU_CONNECTED, DEVID_EGPU, DEVID_DGPU_BASE_TGP
    };
    private static readonly string[] ProbeLabels =
    {
        "GPUEco", "GPUEco Vivo", "GPU MUX", "GPU MUX Vivo",
        "eGPU Connected", "eGPU Enable", "dGPU Base TGP"
    };

    // DSTS response: bit 16 = device present, bit 0 = current state
    private const uint PRESENCE_BIT = 0x00010000;

    private static readonly Regex ResultRegex = new(@"=\s*0x([0-9A-Fa-f]+)", RegexOptions.Compiled);
    private static readonly object KeyboardBrightnessLock = new();
    private static int _cachedKeyboardBrightness = -1;
    private static DateTime _keyboardBrightnessReadAt = DateTime.MinValue;
    private static bool _keyboardBrightnessWasSet;

    // Probe cache - populated by ProbeAll(), used by IsDevicePresent() and LogProbeResults()
    private static Dictionary<uint, uint?>? _probeCache;

    /// <summary>
    /// True if asus-nb-wmi module is loaded (guarantees debugfs dir exists).
    /// We check the module sysfs instead of debugfs dir because debugfs is
    /// root-only (0700) and Directory.Exists() fails for non-root users.
    /// </summary>
    public static bool IsAvailable() => Directory.Exists("/sys/module/asus_nb_wmi");

    // Startup probe (single pkexec call)

    /// <summary>
    /// Probe all GPU-related ACPI device IDs in a single pkexec call.
    /// Results are cached for IsDevicePresent() and LogProbeResults().
    /// Call once at startup when raw_wmi is enabled.
    /// </summary>
    public static void ProbeAll()
    {
        _probeCache = new Dictionary<uint, uint?>();

        // One privileged gpu-helper call probes all whitelisted IDs (order
        // matches ProbeIds), one DSTS line each.
        if (!Gpu.NVidia.NvidiaProcessScanner.EnsureHelper())
        {
            Logger.WriteLine("Raw WMI: ProbeAll skipped (gpu-helper unavailable)");
            return;
        }
        string? output = SysfsHelper.RunSudoOrPkexec(SysfsHelper.GpuHelperPath, new[] { "wmi-probe" });

        if (output == null)
        {
            Logger.WriteLine("Raw WMI: ProbeAll failed (gpu-helper returned null)");
            return;
        }

        // Parse output - exactly one line per ID in ProbeIds order (wmi-probe
        // emits an empty line for absent IDs, so keep empty entries to preserve
        // positional alignment).
        var lines = output.Split('\n');
        for (int i = 0; i < ProbeIds.Length; i++)
            _probeCache[ProbeIds[i]] = i < lines.Length ? ParseResult(lines[i]) : null;
    }

    /// <summary>
    /// Log cached probe results. Call after ProbeAll().
    /// No pkexec - reads from cache only.
    /// </summary>
    public static void LogProbeResults()
    {
        if (_probeCache == null)
            return;

        for (int i = 0; i < ProbeIds.Length; i++)
        {
            uint id = ProbeIds[i];
            string label = ProbeLabels[i];

            if (!_probeCache.TryGetValue(id, out var result) || result == null)
            {
                Logger.WriteLine($"  Raw WMI DSTS(0x{id:X8}) {label}: not supported");
                continue;
            }

            bool present = (result.Value & PRESENCE_BIT) != 0;
            int state = (int)(result.Value & 0x01);
            Logger.WriteLine($"  Raw WMI DSTS(0x{id:X8}) {label}: 0x{result.Value:X} (present={present}, state={state})");
        }
    }

    // Presence check (cached)

    /// <summary>
    /// True if DSTS for this device ID returned with the presence bit set.
    /// Uses cache from ProbeAll() if available - no pkexec call.
    /// Falls back to a live DSTS call (1 pkexec) if cache is not populated.
    /// </summary>
    public static bool IsDevicePresent(uint deviceId)
    {
        if (_probeCache != null && _probeCache.TryGetValue(deviceId, out var cached))
            return cached.HasValue && (cached.Value & PRESENCE_BIT) != 0;

        // Cache miss - live probe (1 pkexec)
        uint? r = Dsts(deviceId);
        return r.HasValue && (r.Value & PRESENCE_BIT) != 0;
    }

    // Live DSTS/DEVS calls (1 pkexec each)

    /// <summary>
    /// Call DSTS(deviceId) - read device status via debugfs.
    /// Returns the raw uint result, or null on failure. Requires 1 pkexec call.
    /// </summary>
    public static uint? Dsts(uint deviceId)
    {
        if (!Gpu.NVidia.NvidiaProcessScanner.EnsureHelper())
            return null;
        string? output = SysfsHelper.RunSudoOrPkexec(
            SysfsHelper.GpuHelperPath, new[] { "wmi-dsts", $"0x{deviceId:X8}" });
        return ParseResult(output);
    }

    /// <summary>
    /// Call DEVS(deviceId, ctrlParam) - set device state via debugfs.
    /// Returns the raw uint result, or null on failure. Requires 1 pkexec call.
    /// </summary>
    public static uint? Devs(uint deviceId, uint ctrlParam)
    {
        if (!Gpu.NVidia.NvidiaProcessScanner.EnsureHelper())
            return null;
        string? output = SysfsHelper.RunSudoOrPkexec(
            SysfsHelper.GpuHelperPath,
            new[] { "wmi-devs", $"0x{deviceId:X8}", ctrlParam.ToString() });
        return ParseResult(output);
    }

    /// <summary>
    /// User-friendly wrapper around <see cref="Devs"/> that gates on
    /// raw_wmi being enabled in the config and the asus-nb-wmi debugfs
    /// being mounted. Used by the XG Mobile RX 6850M fallback path
    /// (writes <c>0x101</c> to ACPI device <c>0x00090019</c>) - silently
    /// returns false if raw_wmi isn't available, callers shouldn't crash
    /// when the user hasn't enabled it.
    /// </summary>
    public static bool WriteRaw(uint deviceId, uint ctrlParam)
    {
        if (!IsAvailable())
        {
            Logger.WriteLine($"Raw WMI WriteRaw(0x{deviceId:X8}, 0x{ctrlParam:X}): asus-nb-wmi module not loaded");
            return false;
        }
        if (!AppConfig.Is("raw_wmi"))
        {
            Logger.WriteLine($"Raw WMI WriteRaw(0x{deviceId:X8}, 0x{ctrlParam:X}): raw_wmi config disabled - skipping");
            return false;
        }

        var result = Devs(deviceId, ctrlParam);
        if (result == null)
        {
            Logger.WriteLine($"Raw WMI WriteRaw(0x{deviceId:X8}, 0x{ctrlParam:X}): pkexec/parse failed");
            return false;
        }

        Logger.WriteLine($"Raw WMI WriteRaw(0x{deviceId:X8}, 0x{ctrlParam:X}) = 0x{result.Value:X}");
        return true;
    }

    /// <summary>Read the single-zone ASUS keyboard brightness through DSTS.
    /// This is a fallback for older Vivobooks that do not expose the standard
    /// /sys/class/leds/asus::kbd_backlight node.</summary>
    public static int GetKeyboardBrightness()
    {
        lock (KeyboardBrightnessLock)
        {
            // This Vivobook's DSTS value does not track the keyboard level.
            // Once we have successfully written a level, keep that known value
            // instead of letting the stale DSTS response turn the UI back off.
            if (_keyboardBrightnessWasSet)
                return _cachedKeyboardBrightness;

            if ((DateTime.UtcNow - _keyboardBrightnessReadAt).TotalMilliseconds < 1500)
                return _cachedKeyboardBrightness;

            _keyboardBrightnessReadAt = DateTime.UtcNow;
            if (!Gpu.NVidia.NvidiaProcessScanner.EnsureHelper())
                return _cachedKeyboardBrightness;

            string? output = SysfsHelper.RunSudoOrPkexec(
                SysfsHelper.GpuHelperPath, new[] { "kbd-brightness", "get" }, allowPkexec: false);
            uint? raw = ParseResult(output);
            if (raw.HasValue)
            {
                int brightness = (int)(raw.Value & 0xFF);
                if (brightness is >= 0 and <= 3)
                    _cachedKeyboardBrightness = brightness;
            }
            return _cachedKeyboardBrightness;
        }
    }

    /// <summary>Set ASUS single-zone keyboard brightness through the fixed,
    /// validated WMI device and level range used by the laptop's firmware.</summary>
    public static bool SetKeyboardBrightness(int level)
    {
        if (level is < 0 or > 3 || !Gpu.NVidia.NvidiaProcessScanner.EnsureHelper())
            return false;

        string? output = SysfsHelper.RunSudoOrPkexec(
            SysfsHelper.GpuHelperPath, new[] { "kbd-brightness", "set", level.ToString() }, allowPkexec: false);
        if (output == null)
            return false;

        lock (KeyboardBrightnessLock)
        {
            _cachedKeyboardBrightness = level;
            _keyboardBrightnessReadAt = DateTime.UtcNow;
            _keyboardBrightnessWasSet = true;
        }
        return true;
    }

    // Diagnostics (no pkexec)

    /// <summary>
    /// Return diagnostic info about debugfs availability and raw_wmi config.
    /// Does NOT call pkexec - safe to include in diagnostics report.
    /// </summary>
    public static string GetDiagnostics()
    {
        var lines = new List<string>();
        lines.Add($"  asus-nb-wmi module: {(IsAvailable() ? "loaded" : "not found")}");
        lines.Add($"  raw_wmi config: {(AppConfig.Is("raw_wmi") ? "enabled" : "disabled")}");
        return string.Join("\n", lines);
    }

    // Parsing

    /// <summary>Parse "DSTS(0xNNNNN) = 0xNNNNN" or "DEVS(0xN, 0xN) = 0xN" output.</summary>
    private static uint? ParseResult(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;
        var match = ResultRegex.Match(output);
        if (!match.Success)
            return null;
        try
        { return Convert.ToUInt32(match.Groups[1].Value, 16); }
        catch { return null; }
    }
}
