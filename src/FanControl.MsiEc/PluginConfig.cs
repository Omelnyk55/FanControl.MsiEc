using System.Text.Json;

namespace FanControl.MsiEc;

/// <summary>
/// Optional user configuration, read from "FanControl.MsiEc.json" next to the
/// plugin dll. Missing file or unreadable content means defaults.
/// </summary>
internal sealed class PluginConfig
{
    /// <summary>
    /// Extra EC firmware prefixes to treat as supported, e.g. ["1552EMS1"].
    /// Only for users who verified their MSI laptop uses the standard EC layout.
    /// </summary>
    public string[] AdditionalFirmwarePrefixes { get; set; } = [];

    /// <summary>"auto" (detect at startup), "on", or "off".</summary>
    public string GpuFan { get; set; } = "auto";

    /// <summary>
    /// EC sensor polling: "off" (no EC sensors at all — use LibreHardwareMonitor's
    /// CPU temperature for curves and let the plugin only write fan speed),
    /// "slow" (default, every 30 s) or "normal" (every 5 s). Every poll is EC
    /// bus traffic shared with the Windows ACPI driver, so less is safer.
    /// </summary>
    public string EcSensors { get; set; } = "slow";

    /// <summary>
    /// Engage MSI Cooler Boost when a control is asked for at least this duty
    /// (1..100). Boost bypasses the EC's slow internal ramp — fans hit max in
    /// ~2 s instead of ~1 %/s — but it is an extra write to a shared EC
    /// register, so it is disabled by default. 0 disables the feature.
    /// </summary>
    public int CoolerBoostAtDuty { get; set; } = 0;

    /// <summary>
    /// Fan duty is rounded to this step before writing (1..25). Larger steps
    /// mean fewer EC writes; the EC ramps ~1 %/s anyway, so 5 % is inaudible.
    /// </summary>
    public int DutyStep { get; set; } = 5;

    /// <summary>Minimum seconds between fan-speed writes (0..120).</summary>
    public int MinWriteIntervalSeconds { get; set; } = 10;

    public int SensorIntervalSeconds => EcSensors.Trim().ToLowerInvariant() switch
    {
        "off" => 0,
        "normal" => 5,
        _ => 30,
    };

    public bool EcSensorsEnabled => SensorIntervalSeconds > 0;

    public static string ConfigPath =>
        Path.Combine(Path.GetDirectoryName(typeof(PluginConfig).Assembly.Location) ?? ".", "FanControl.MsiEc.json");

    public static PluginConfig Load(Action<string>? log)
    {
        try
        {
            if (!File.Exists(ConfigPath))
                return new PluginConfig();

            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            };
            var config = JsonSerializer.Deserialize<PluginConfig>(File.ReadAllText(ConfigPath), options);
            if (config is not null)
            {
                config.DutyStep = Math.Clamp(config.DutyStep, 1, 25);
                config.MinWriteIntervalSeconds = Math.Clamp(config.MinWriteIntervalSeconds, 0, 120);
                log?.Invoke($"Config: ecSensors={config.EcSensors}, gpuFan={config.GpuFan}, " +
                            $"coolerBoostAtDuty={config.CoolerBoostAtDuty}, dutyStep={config.DutyStep}, " +
                            $"minWriteInterval={config.MinWriteIntervalSeconds}s, " +
                            $"extra firmware prefixes=[{string.Join(",", config.AdditionalFirmwarePrefixes)}]");
                return config;
            }
        }
        catch (Exception e)
        {
            log?.Invoke($"Failed to read {ConfigPath}: {e.Message} — using defaults");
        }

        return new PluginConfig();
    }
}
