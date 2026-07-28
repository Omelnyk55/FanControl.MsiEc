using System.Runtime.InteropServices;
using FanControl.Plugins;

namespace FanControl.MsiEc;

/// <summary>
/// Minimal-contact MSI EC fan control.
///
/// The Windows ACPI driver owns the same EC and cannot be locked out, so every
/// transaction we make is a chance to collide with the kernel's battery and
/// thermal traffic. This plugin therefore treats EC access as a scarce
/// resource: temperatures for fan curves are expected to come from
/// LibreHardwareMonitor (CPU MSRs — a different bus entirely), and the EC is
/// touched only to write a fan speed that actually changed, plus an optional
/// slow sensor poll.
/// </summary>
public class MsiEcPlugin : IPlugin2
{
    /// <summary>EC firmware families verified to use the standard MSI register layout.</summary>
    private static readonly string[] KnownGoodFirmwarePrefixes = ["14B3EMS1"];

    private const int ModeCheckSeconds = 300;
    private const int FailuresBeforeGivingUp = 5;
    private const int FailuresBeforeBackoff = 3;
    private const int BackoffInitialMs = 15_000;
    private const int BackoffMaxMs = 120_000;

    // Cooler Boost anti-flapping (only relevant when the user enables boost).
    private const int BoostOffHysteresis = 10;
    private const int BoostMinToggleMs = 60_000;
    private const int BoostMinOnMs = 180_000;

    // Sleep/resume is when the kernel talks to the EC the most.
    private const int WakeGapSeconds = 10;
    private const int WakeGraceSeconds = 45;
    private const int ResumeDetectToleranceMs = 5_000;

    // Boot is the other high-contention moment: firmware and the ACPI driver
    // enumerate the EC while the service (and this plugin) is already starting.
    private const int BootGraceMs = 60_000;

    // Process-wide state. FanControl re-creates the plugin object (e.g. after
    // resume, when the UI reconnects to the service), so a fresh instance must
    // inherit what the previous one learned — otherwise every re-init repeats
    // the full startup burst at the worst possible moment.
    private static readonly object s_processLock = new();
    private static DateTime s_ecQuietUntilUtc = DateTime.MinValue;
    private static string? s_verifiedFirmware;
    private static bool? s_gpuPresent;
    private static long s_lastSleptMs = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);

    // EC health: repeated anomalies suspend ALL writes for a long cool-down.
    private const int AnomalyWindowMs = 600_000;
    private const int AnomalySuspendThreshold = 2;
    private const int WriteSuspendMs = 900_000;

    private const float MaxPlausibleCpuTemp = 110f;
    private const float MaxPlausibleRpm = 7500f;

    private readonly IPluginLogger? _logger;
    private readonly IPluginDialog? _dialog;
    private readonly object _lock = new();

    private AcpiEcIo? _ec;
    private MsiEc? _msi;
    private bool _compatible;
    private string _firmware = "";

    private PluginConfig _config = new();
    private Channel? _cpu;
    private Channel? _gpu;

    private byte _factoryFanMode = MsiEc.FanModeAuto;
    private byte? _boostBase;
    private bool _boostActive;
    private DateTime _lastBoostToggleUtc = DateTime.MinValue;

    private bool _modeKnownAdvanced;
    private bool _snapshotPending;
    private DateTime _lastModeCheckUtc = DateTime.MinValue;
    private DateTime _lastSensorPollUtc = DateTime.MinValue;
    private DateTime _lastUpdateUtc = DateTime.MinValue;
    private DateTime _suspendedUntilUtc = DateTime.MinValue;
    private DateTime _writesSuspendedUntilUtc = DateTime.MinValue;
    private bool _wakeReassertPending;

    private int _consecutiveFailures;
    private int _backoffMs = BackoffInitialMs;
    private readonly List<DateTime> _recentAnomalies = [];

    public MsiEcPlugin(IPluginLogger logger, IPluginDialog dialog)
    {
        _logger = logger;
        _dialog = dialog;
    }

    public string Name => "MSI Laptop EC";

    public void Initialize()
    {
        lock (_lock)
        {
            if (_ec is not null)
                return;

            _config = PluginConfig.Load(Log);
            try
            {
                var quietUntil = RefreshQuietWindow();

                _ec = new AcpiEcIo();
                _msi = new MsiEc(_ec);

                // A verified firmware string is process-wide knowledge: re-checking
                // it on every re-init would mean 12 EC reads right after resume,
                // exactly when the kernel is busiest with the same controller.
                if (s_verifiedFirmware is string cached)
                {
                    _firmware = cached;
                    _compatible = true;
                    Log($"Reusing verified EC firmware '{cached}' (no EC access needed to re-identify)");
                }
                else
                {
                    _firmware = _msi.ReadFirmwareVersion();
                    var supported = KnownGoodFirmwarePrefixes
                        .Concat(_config.AdditionalFirmwarePrefixes)
                        .Any(p => !string.IsNullOrWhiteSpace(p) && _firmware.StartsWith(p.Trim(), StringComparison.OrdinalIgnoreCase));

                    Log($"EC firmware '{_firmware}', PawnIOLib {FormatVersion(_ec.LibVersion)}, supported: {supported}");

                    if (!supported)
                    {
                        _ = _dialog?.ShowMessageDialog(
                            $"FanControl.MsiEc: EC firmware '{_firmware}' is not in the verified list yet, " +
                            "so the plugin disabled itself to avoid writing to an unknown EC.\n\n" +
                            "If you are sure your MSI laptop uses the standard EC layout, create " +
                            $"\"{PluginConfig.ConfigPath}\" with:\n" +
                            "{ \"additionalFirmwarePrefixes\": [\"" + (_firmware.Length >= 8 ? _firmware[..8] : _firmware) + "\"] }\n\n" +
                            "Please also report your model so it can be added to the verified list.");
                        DisposeEc();
                        return;
                    }

                    _compatible = true;
                    lock (s_processLock)
                        s_verifiedFirmware = _firmware;
                }

                _cpu = new Channel(MsiEc.Cpu, "CPU");
                _gpu = DetectGpuChannel(quietUntil);

                // The factory snapshot is a bulk read, so it waits out any boot or
                // resume grace period. Until it exists the plugin writes nothing
                // and the fan simply follows MSI's own curve.
                if (DateTime.UtcNow < quietUntil)
                {
                    _snapshotPending = true;
                    _suspendedUntilUtc = quietUntil;
                    Log($"Boot/resume in progress — deferring the factory snapshot for {(quietUntil - DateTime.UtcNow).TotalSeconds:F0}s to stay off the EC bus");
                }
                else
                {
                    CaptureFactorySnapshot();
                }

                if (!_config.EcSensorsEnabled)
                    Log("EC sensors disabled — use a LibreHardwareMonitor CPU temperature as the curve source; " +
                        "the plugin will only write fan speed. Note: FanControl reports \"missing sensors\" if a " +
                        "saved config still references MsiEc/*/Temp or MsiEc/*/FanRpm — clear those references " +
                        "(curve source, control pairing, tray icons) or set ecSensors back to \"slow\".");
            }
            catch (DllNotFoundException)
            {
                Log("PawnIOLib.dll not found — PawnIO is not installed");
                _ = _dialog?.ShowMessageDialog(
                    "FanControl.MsiEc requires the PawnIO driver.\n\n" +
                    "Install it from https://pawnio.eu (or let FanControl install it: " +
                    "Settings → Install PawnIO), then restart FanControl.");
                DisposeEc();
            }
            catch (Exception e)
            {
                Log("Initialize failed: " + e.Message);
                DisposeEc();
            }
        }
    }

    private Channel? DetectGpuChannel(DateTime quietUntil)
    {
        switch (_config.GpuFan.Trim().ToLowerInvariant())
        {
            case "off":
                return null;
            case "on":
                return new Channel(MsiEc.Gpu, "GPU");
            default:
                // Auto-detection costs EC reads; with sensors off the caller has
                // opted into minimal contact, so require an explicit "on".
                if (!_config.EcSensorsEnabled)
                    return null;
                lock (s_processLock)
                {
                    if (s_gpuPresent is bool known)
                        return known ? new Channel(MsiEc.Gpu, "GPU") : null;
                }

                if (DateTime.UtcNow < quietUntil)
                    return null; // never probe during boot/resume; decided on a later start

                var status = _msi!.ReadStatus(MsiEc.Gpu);
                var present = status.Temp > 0 || status.Rpm > 0 || status.Percent > 0;
                lock (s_processLock)
                    s_gpuPresent = present;
                return present ? new Channel(MsiEc.Gpu, "GPU") : null;
        }
    }

    /// <summary>Reads the factory fan configuration that Reset/Close restore.</summary>
    private void CaptureFactorySnapshot()
    {
        _factoryFanMode = _msi!.ReadFanMode();
        _modeKnownAdvanced = _factoryFanMode == MsiEc.FanModeAdvanced;
        _cpu!.FactoryCurve = _msi.ReadCurve(MsiEc.Cpu);
        if (_gpu is not null)
            _gpu.FactoryCurve = _msi.ReadCurve(MsiEc.Gpu);
        if (_config.CoolerBoostAtDuty is >= 1 and <= 100)
            _boostBase = _msi.ReadCoolerBoostBase();

        _snapshotPending = false;
        Log($"Factory CPU curve [{string.Join(",", _cpu.FactoryCurve!)}], mode 0x{_factoryFanMode:X2}" +
            (_gpu?.FactoryCurve is null ? "" : $", GPU curve [{string.Join(",", _gpu.FactoryCurve)}]") +
            (_boostBase is null ? ", Cooler Boost disabled" : $", boost base 0x{_boostBase:X2}"));
    }

    /// <summary>
    /// Detects the two moments when the kernel hammers the EC — early boot and
    /// resume from sleep — and publishes a process-wide "stay off the bus"
    /// deadline that survives the plugin object being re-created.
    /// Resume detection compares wall-clock uptime (which includes sleep) with
    /// unbiased interrupt time (which does not): a jump in the difference means
    /// the machine has just woken up.
    /// </summary>
    private DateTime RefreshQuietWindow()
    {
        var now = DateTime.UtcNow;
        lock (s_processLock)
        {
            if (QueryUnbiasedInterruptTime(out var unbiased))
            {
                var sleptMs = Environment.TickCount64 - (long)(unbiased / 10_000);
                if (s_lastSleptMs >= 0 && sleptMs - s_lastSleptMs > ResumeDetectToleranceMs)
                {
                    var quiet = now.AddSeconds(WakeGraceSeconds);
                    if (quiet > s_ecQuietUntilUtc)
                        s_ecQuietUntilUtc = quiet;
                }

                s_lastSleptMs = sleptMs;
            }

            var sinceBootMs = Environment.TickCount64;
            if (sinceBootMs < BootGraceMs)
            {
                var quiet = now.AddMilliseconds(BootGraceMs - sinceBootMs);
                if (quiet > s_ecQuietUntilUtc)
                    s_ecQuietUntilUtc = quiet;
            }

            return s_ecQuietUntilUtc;
        }
    }

    private static void PublishQuietWindow(DateTime until)
    {
        lock (s_processLock)
        {
            if (until > s_ecQuietUntilUtc)
                s_ecQuietUntilUtc = until;
        }
    }

    public void Load(IPluginSensorsContainer container)
    {
        lock (_lock)
        {
            if (!_compatible)
                return;

            foreach (var channel in ActiveChannels())
            {
                if (_config.EcSensorsEnabled)
                {
                    container.TempSensors.Add(new DelegateSensor(
                        $"MsiEc/{channel.Regs.Key}/Temp", $"{channel.Name} (MSI EC)", () => Locked(() => channel.Temp)));
                    container.FanSensors.Add(new DelegateSensor(
                        $"MsiEc/{channel.Regs.Key}/FanRpm", $"{channel.Name} Fan (MSI EC)", () => Locked(() => channel.Rpm)));
                    container.ControlSensors.Add(new PairedFanControlSensor(this, channel));
                }
                else
                {
                    container.ControlSensors.Add(new FanControlSensor(this, channel));
                }
            }
        }
    }

    public void Update()
    {
        lock (_lock)
        {
            if (_msi is null || !_compatible)
                return;

            var now = DateTime.UtcNow;
            if (_lastUpdateUtc != DateTime.MinValue && (now - _lastUpdateUtc).TotalSeconds > WakeGapSeconds)
            {
                Log($"Update gap of {(now - _lastUpdateUtc).TotalSeconds:F0}s (sleep/resume?) — staying off the EC bus for {WakeGraceSeconds}s");
                _suspendedUntilUtc = now.AddSeconds(WakeGraceSeconds);
                PublishQuietWindow(_suspendedUntilUtc); // a re-created plugin instance must inherit this
                _wakeReassertPending = true;
                _modeKnownAdvanced = false;
            }

            _lastUpdateUtc = now;
            if (now < _suspendedUntilUtc)
                return;

            try
            {
                if (_snapshotPending)
                    CaptureFactorySnapshot();

                if (_wakeReassertPending)
                {
                    _wakeReassertPending = false;
                    ReassertAfterWake();
                }

                if (now >= _writesSuspendedUntilUtc)
                {
                    foreach (var channel in ActiveChannels())
                    {
                        if (!_snapshotPending && channel.PendingDuty is int pending && IsWriteDue(channel, pending))
                            ApplyDuty(channel, pending);
                    }
                }

                if (_config.EcSensorsEnabled && (now - _lastSensorPollUtc).TotalSeconds >= _config.SensorIntervalSeconds)
                {
                    _lastSensorPollUtc = now;
                    PollSensors();
                }

                if (AnyControlActive() && now >= _writesSuspendedUntilUtc
                    && (now - _lastModeCheckUtc).TotalSeconds >= ModeCheckSeconds)
                {
                    _lastModeCheckUtc = now;
                    VerifyModeStillOurs();
                }

                _consecutiveFailures = 0;
                _backoffMs = BackoffInitialMs;
            }
            catch (Exception e) when (e is IOException or TimeoutException)
            {
                RegisterFailure(e);
            }
        }
    }

    private void PollSensors()
    {
        foreach (var channel in ActiveChannels())
        {
            var status = _msi!.ReadStatus(channel.Regs);

            // A colliding transaction yields garbage bytes; never let garbage
            // reach the sensors (and through them, the user's fan curves).
            var implausible = channel.Regs.Key == "Cpu"
                ? status.Temp is < 1 or > MaxPlausibleCpuTemp || status.Rpm > MaxPlausibleRpm
                : status.Temp > MaxPlausibleCpuTemp || status.Rpm > MaxPlausibleRpm;
            if (implausible)
            {
                Log($"Implausible EC reading for {channel.Name} (temp={status.Temp}, rpm={status.Rpm}) — sample discarded");
                NoteAnomaly();
                continue;
            }

            channel.Temp = status.Temp;
            channel.Percent = status.Percent;
            channel.Rpm = status.Rpm;
        }
    }

    /// <summary>
    /// The EC can fall back to auto mode on its own (seen after resume). Checked
    /// rarely — a wrong mode only means the fan follows MSI's own curve, which
    /// is safe, so this does not need to be caught quickly.
    /// </summary>
    private void VerifyModeStillOurs()
    {
        if (_msi!.ReadFanMode() == MsiEc.FanModeAdvanced)
        {
            _modeKnownAdvanced = true;
            return;
        }

        Log("Fan mode drifted back to auto, re-applying manual duty");
        _modeKnownAdvanced = false;
        foreach (var channel in ActiveChannels())
        {
            if (channel.ControlActive && channel.LastApplied is int duty)
            {
                channel.LastWrittenCurve = null; // force a full table rewrite
                ApplyDuty(channel, duty);
            }
        }
    }

    private void ReassertAfterWake()
    {
        if (DateTime.UtcNow < _writesSuspendedUntilUtc || !AnyControlActive())
            return;

        _lastModeCheckUtc = DateTime.UtcNow;
        VerifyModeStillOurs();

        if (_boostActive && _boostBase is byte boostBase && !_msi!.ReadCoolerBoost())
        {
            _msi.SetCoolerBoost(true, boostBase);
            _lastBoostToggleUtc = DateTime.UtcNow;
        }
    }

    public void Close()
    {
        lock (_lock)
        {
            try
            {
                if (_msi is not null && AnyControlActive())
                {
                    RestoreEverything();
                    Log("Restored factory fan configuration on close");
                }
            }
            catch (Exception e)
            {
                Log("Restore on close failed: " + e.Message);
            }

            _cpu = null;
            _gpu = null;
            DisposeEc();
        }
    }

    internal void SetFan(Channel channel, float value)
    {
        lock (_lock)
        {
            if (_msi is null || !_compatible)
                return;

            // Quantize before anything else: a curve creeping 61→62→63 % must not
            // become three EC transactions. The EC ramps ~1 %/s, so rounding to
            // the configured step is inaudible.
            var raw = Math.Clamp(value, 0f, 100f);
            var duty = (int)(Math.Round(raw / _config.DutyStep) * _config.DutyStep);
            duty = Math.Clamp(duty, 0, 100);

            if (channel.ControlActive && channel.LastApplied == duty)
            {
                channel.PendingDuty = null;
                return;
            }

            var now = DateTime.UtcNow;
            if (_snapshotPending || now < _suspendedUntilUtc || now < _writesSuspendedUntilUtc
                || !IsWriteDue(channel, duty))
            {
                channel.PendingDuty = duty; // flushed by Update() when due
                return;
            }

            try
            {
                ApplyDuty(channel, duty);
                _consecutiveFailures = 0;
                _backoffMs = BackoffInitialMs;
            }
            catch (Exception e) when (e is IOException or TimeoutException)
            {
                channel.PendingDuty = duty; // retry via Update() after backoff
                Log($"Set {channel.Name} ({duty}%) failed: " + e.Message);
                RegisterFailure(e, quiet: true);
            }
        }
    }

    private bool IsWriteDue(Channel channel, int duty) =>
        channel.LastApplied != duty
        && (!channel.ControlActive
            || (DateTime.UtcNow - channel.LastWriteUtc).TotalSeconds >= _config.MinWriteIntervalSeconds);

    private void ApplyDuty(Channel channel, int duty)
    {
        if (!_modeKnownAdvanced)
        {
            _msi!.SetFanMode(MsiEc.FanModeAdvanced);
            _modeKnownAdvanced = true;
            _lastModeCheckUtc = DateTime.UtcNow;
        }

        var desired = MsiEc.BuildFlatTable(duty);
        var written = _msi!.WriteCurveDelta(channel.Regs, desired, channel.LastWrittenCurve);
        channel.LastWrittenCurve = desired;

        if (!channel.ControlActive)
            Log($"Taking over {channel.Name} fan control, duty {duty}%");
        channel.ControlActive = true;
        channel.LastApplied = duty;
        channel.PendingDuty = null;
        channel.LastWriteUtc = DateTime.UtcNow;

        if (written > 0)
            UpdateCoolerBoost();
    }

    /// <summary>
    /// Cooler Boost bypasses the EC's ~1 %/s PWM ramp (max RPM in ~2 s), so it
    /// backs any control asked for ≥ threshold duty. Off by default; when on,
    /// it toggles at most once a minute with a wide hysteresis, because each
    /// toggle is another write to a shared EC register.
    /// </summary>
    private void UpdateCoolerBoost()
    {
        if (_msi is null || _boostBase is not byte boostBase || _config.CoolerBoostAtDuty is < 1 or > 100)
            return;

        var now = DateTime.UtcNow;
        if (now < _writesSuspendedUntilUtc)
            return;

        var controlled = ActiveChannels().Where(c => c.ControlActive && c.LastApplied is not null).ToList();
        var wantOn = controlled.Any(c => c.LastApplied >= _config.CoolerBoostAtDuty);
        var allBelowHysteresis = controlled.All(c => c.LastApplied < _config.CoolerBoostAtDuty - BoostOffHysteresis);

        var toggleOn = wantOn && !_boostActive;
        var toggleOff = _boostActive && (allBelowHysteresis || controlled.Count == 0);
        if (!toggleOn && !toggleOff)
            return;

        // Boost that switches every minute is both annoying and extra EC writes:
        // once engaged it stays on for a while before it may be released.
        var sinceToggleMs = (now - _lastBoostToggleUtc).TotalMilliseconds;
        if (sinceToggleMs < (toggleOff ? BoostMinOnMs : BoostMinToggleMs))
            return; // defer; re-evaluated on the next duty change

        _msi.SetCoolerBoost(toggleOn, boostBase);
        _boostActive = toggleOn;
        _lastBoostToggleUtc = now;
        Log(toggleOn ? "Cooler Boost ON (instant max fan)" : "Cooler Boost OFF");
    }

    private void RegisterFailure(Exception e, bool quiet = false)
    {
        _consecutiveFailures++;
        NoteAnomaly();

        if (_consecutiveFailures == FailuresBeforeGivingUp)
        {
            Log("EC access keeps failing: " + e.Message);
            foreach (var channel in ActiveChannels())
                channel.Temp = channel.Percent = channel.Rpm = null;
        }

        if (_consecutiveFailures >= FailuresBeforeBackoff)
        {
            _suspendedUntilUtc = DateTime.UtcNow.AddMilliseconds(_backoffMs);
            if (!quiet)
                Log($"Backing off EC access for {_backoffMs / 1000}s (letting the ACPI driver recover)");
            _backoffMs = Math.Min(_backoffMs * 2, BackoffMaxMs);
        }
    }

    /// <summary>
    /// Health tracking: every anomaly (failed/rejected write, timeout,
    /// implausible read) is evidence of bus contention. Two within ten minutes
    /// mean the EC channel is unstable — stop writing for a long cool-down so
    /// the kernel's ACPI traffic (battery, thermal) is never contended.
    /// </summary>
    private void NoteAnomaly()
    {
        var now = DateTime.UtcNow;
        _recentAnomalies.Add(now);
        _recentAnomalies.RemoveAll(t => (now - t).TotalMilliseconds > AnomalyWindowMs);

        if (_recentAnomalies.Count >= AnomalySuspendThreshold && now >= _writesSuspendedUntilUtc)
        {
            _writesSuspendedUntilUtc = now.AddMilliseconds(WriteSuspendMs);
            Log($"EC channel looks unstable ({_recentAnomalies.Count} anomalies in {AnomalyWindowMs / 60000} min) — " +
                $"suspending all EC writes for {WriteSuspendMs / 60000} min. The fan keeps its current speed; " +
                "the EC-side thermal failsafe stays active.");
        }
    }

    internal void ResetFan(Channel channel)
    {
        lock (_lock)
        {
            channel.PendingDuty = null;
            if (!channel.ControlActive || _msi is null)
                return;

            try
            {
                if (_boostActive && _boostBase is byte boostBase)
                {
                    _msi.SetCoolerBoost(false, boostBase);
                    _boostActive = false;
                    Log("Cooler Boost OFF");
                }

                if (channel.FactoryCurve is byte[] factory)
                    _msi.RestoreCurve(channel.Regs, factory);
                channel.ControlActive = false;
                channel.LastApplied = null;
                channel.LastWrittenCurve = null;

                if (!AnyControlActive())
                {
                    _msi.SetFanMode(_factoryFanMode);
                    _modeKnownAdvanced = _factoryFanMode == MsiEc.FanModeAdvanced;
                }

                Log($"{channel.Name} fan control released" + (AnyControlActive() ? "" : ", factory mode restored"));
            }
            catch (Exception e)
            {
                Log($"Reset {channel.Name} failed: " + e.Message);
            }
        }
    }

    internal float? GetControlValue(Channel channel)
    {
        lock (_lock)
            return channel.ControlActive ? (channel.PendingDuty ?? channel.LastApplied) : channel.Percent;
    }

    private void RestoreEverything()
    {
        if (_boostActive && _boostBase is byte boostBase)
        {
            _msi!.SetCoolerBoost(false, boostBase);
            _boostActive = false;
        }

        foreach (var channel in ActiveChannels())
        {
            if (channel.ControlActive && channel.FactoryCurve is byte[] factory)
            {
                _msi!.RestoreCurve(channel.Regs, factory);
                channel.ControlActive = false;
                channel.LastApplied = null;
                channel.LastWrittenCurve = null;
            }
        }

        _msi!.SetFanMode(_factoryFanMode);
    }

    private IEnumerable<Channel> ActiveChannels()
    {
        if (_cpu is not null) yield return _cpu;
        if (_gpu is not null) yield return _gpu;
    }

    private bool AnyControlActive() => ActiveChannels().Any(c => c.ControlActive);

    private T Locked<T>(Func<T> get)
    {
        lock (_lock)
            return get();
    }

    private void DisposeEc()
    {
        _ec?.Dispose();
        _ec = null;
        _msi = null;
        _compatible = false;
    }

    private void Log(string message) => _logger?.Log("[MsiEc] " + message);

    private static string FormatVersion(uint v) => $"{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}.{v & 0xFF}";

    internal sealed class Channel(MsiEc.FanRegs regs, string name)
    {
        public MsiEc.FanRegs Regs { get; } = regs;
        public string Name { get; } = name;
        public byte[]? FactoryCurve;
        public byte[]? LastWrittenCurve;
        public float? Temp;
        public float? Percent;
        public float? Rpm;
        public bool ControlActive;
        public int? LastApplied;
        public int? PendingDuty;
        public DateTime LastWriteUtc = DateTime.MinValue;
    }

    private sealed class DelegateSensor(string id, string name, Func<float?> read) : IPluginSensor
    {
        public string Id => id;
        public string Name => name;
        public float? Value => read();
        public void Update() { }
    }

    /// <summary>Control without an EC RPM sensor to pair with (sensors disabled).</summary>
    private class FanControlSensor(MsiEcPlugin owner, Channel channel) : IPluginControlSensor
    {
        protected Channel Channel { get; } = channel;
        public string Id => $"MsiEc/{Channel.Regs.Key}/Control";
        public string Name => $"{Channel.Name} Fan (MSI EC)";
        public float? Value => owner.GetControlValue(Channel);
        public void Update() { }
        public void Set(float val) => owner.SetFan(Channel, val);
        public void Reset() => owner.ResetFan(Channel);
    }

    private sealed class PairedFanControlSensor(MsiEcPlugin owner, Channel channel)
        : FanControlSensor(owner, channel), IPluginControlSensor2
    {
        public string PairedFanSensorId => $"MsiEc/{Channel.Regs.Key}/FanRpm";
    }
}
