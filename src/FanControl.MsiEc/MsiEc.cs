namespace FanControl.MsiEc;

/// <summary>
/// MSI laptop EC register map and high-level operations.
/// Standard MSI layout, confirmed live on 14B3EMS1.102 (PS42 Modern 8MO):
/// the firmware string is readable at 0xA0 and all values below decode sanely.
/// </summary>
internal sealed class MsiEc(AcpiEcIo ec)
{
    public const byte RegFwVersion = 0xA0;      // 12 ASCII chars, e.g. "14B3EMS1.102"
    public const int FwVersionLength = 12;

    public const byte RegFanMode = 0xF4;
    public const byte FanModeAuto = 0x0D;
    public const byte FanModeAdvanced = 0x8D;   // EC follows the curve tables verbatim

    // Cooler Boost: MSI's "fans to max NOW" switch. Unlike curve-table writes,
    // it bypasses the EC's ~1 %/s internal PWM slew (measured: 3000→6200 RPM
    // in 2 s vs 56 s through the table path on 14B3EMS1.102).
    public const byte RegCoolerBoost = 0x98;
    private const byte CoolerBoostBit = 0x80;

    public const int RpmDivisor = 478000;
    public const int CurvePoints = 7;

    // Safety floors for the two hottest curve bands (≈ >80 °C and >95..100 °C):
    // even with a low flat curve, an overheating component always gets airflow.
    private const int HotBandMinDuty = 80;
    private const int HotBandIndex = 5;
    private const int MaxBandIndex = 6;

    /// <summary>Per-fan register block. Key is used in sensor ids — keep stable.</summary>
    public sealed record FanRegs(string Key, byte Temp, byte Percent, byte RpmHi, byte RpmLo, byte CurveBase);

    public static readonly FanRegs Cpu = new("Cpu", Temp: 0x68, Percent: 0x71, RpmHi: 0xCC, RpmLo: 0xCD, CurveBase: 0x72);
    public static readonly FanRegs Gpu = new("Gpu", Temp: 0x80, Percent: 0x89, RpmHi: 0xCA, RpmLo: 0xCB, CurveBase: 0x8A);

    public readonly record struct FanStatus(float Temp, float Percent, float Rpm);

    public string ReadFirmwareVersion()
    {
        var addresses = new byte[FwVersionLength];
        for (var i = 0; i < addresses.Length; i++)
            addresses[i] = (byte)(RegFwVersion + i);

        var bytes = ec.ReadBytes(addresses);
        var chars = bytes.Select(b => b is >= 32 and <= 126 ? (char)b : '?').ToArray();
        return new string(chars);
    }

    public FanStatus ReadStatus(FanRegs fan)
    {
        var b = ec.ReadBytes(fan.Temp, fan.Percent, fan.RpmHi, fan.RpmLo);
        var raw = (b[2] << 8) | b[3];
        var rpm = raw == 0 ? 0f : (float)Math.Round((double)RpmDivisor / raw);
        return new FanStatus(b[0], b[1], rpm);
    }

    public byte ReadFanMode() => ec.ReadByte(RegFanMode);

    public byte[] ReadCurve(FanRegs fan)
    {
        var addresses = new byte[CurvePoints];
        for (var i = 0; i < CurvePoints; i++)
            addresses[i] = (byte)(fan.CurveBase + i);
        return ec.ReadBytes(addresses);
    }

    /// <summary>Boost register's non-boost bits — captured once while healthy.</summary>
    public byte ReadCoolerBoostBase() => (byte)(ec.ReadByte(RegCoolerBoost) & ~CoolerBoostBit);

    public bool ReadCoolerBoost() => (ec.ReadByte(RegCoolerBoost) & CoolerBoostBit) != 0;

    public void SetFanMode(byte mode) => ec.WriteBytes([(RegFanMode, mode)], verify: true);

    /// <summary>
    /// The flat duty table the EC needs for a requested speed: the value applies
    /// across every temperature band except the two hottest, which keep their
    /// safety floors.
    /// </summary>
    public static byte[] BuildFlatTable(int percent)
    {
        var duty = (byte)Math.Clamp(percent, 0, 100);
        var table = new byte[CurvePoints];
        for (var i = 0; i < HotBandIndex; i++)
            table[i] = duty;
        table[HotBandIndex] = Math.Max(duty, (byte)HotBandMinDuty);
        table[MaxBandIndex] = 100;
        return table;
    }

    /// <summary>
    /// Writes only the table bytes that differ from what was written last time
    /// (a flat-curve change usually touches 5 of 7 registers, and repeats touch
    /// none). Returns the number of bytes actually written.
    /// </summary>
    public int WriteCurveDelta(FanRegs fan, byte[] desired, byte[]? last)
    {
        var writes = new List<(byte Address, byte Value)>(CurvePoints);
        for (var i = 0; i < CurvePoints; i++)
        {
            if (last is null || last[i] != desired[i])
                writes.Add(((byte)(fan.CurveBase + i), desired[i]));
        }

        if (writes.Count == 0)
            return 0;

        for (var attempt = 0; ; attempt++)
        {
            ec.WriteBytes(writes);

            // One canary read-back instead of verifying every byte: a dropped
            // batch shows up here at a fraction of the EC traffic.
            var (address, value) = writes[0];
            if (ec.ReadByte(address) == value)
                return writes.Count;
            if (attempt >= 1)
                throw new IOException($"EC did not accept curve write @0x{address:X2}");
            Thread.Sleep(100);
        }
    }

    /// <summary>Restores one fan's curve table captured at startup (verified).</summary>
    public void RestoreCurve(FanRegs fan, byte[] speeds)
    {
        var writes = new List<(byte, byte)>(CurvePoints);
        for (var i = 0; i < CurvePoints; i++)
            writes.Add(((byte)(fan.CurveBase + i), speeds[i]));
        ec.WriteBytes(writes, verify: true);
    }

    /// <summary>
    /// Writes an absolute boost register value composed from the known-good base
    /// bits captured at startup. Never read-modify-write: a corrupted live read
    /// must not be amplified into a corrupted write.
    /// </summary>
    public void SetCoolerBoost(bool on, byte baseBits) =>
        ec.WriteBytes([(RegCoolerBoost, (byte)(on ? baseBits | CoolerBoostBit : baseBits))]);
}
