using System;
using System.Globalization;
using System.Text;
using HectorBravo.Nvidia.Contracts;

namespace HectorBravo.Nvidia.Test;

/// <summary>
/// Renders a <see cref="SystemSnapshot"/> plus the machine's physical-RAM and committed-memory
/// readings as an nvidia-smi-style, monospaced, column-aligned text table for headless /
/// CLI consumption. When useColor is set, pressure metrics (utilisation %, temperature,
/// memory used) are wrapped in ANSI SGR codes — white/yellow/orange/red by load band.
/// </summary>
public static class SmiFormatter
{
    // Column widths: each is max(header part length, longest possible value).
    // This guarantees headers and dashes are perfectly aligned. Headers may span
    // two lines (see the header block in Format): long labels wrap onto line 2,
    // short ones sit on line 2 alone so line 1 stays blank above them.
    private const int WIdx     = 2;   // "Id"         | values: 0,1,2
    private const int WName    = 24;  // "Name"       | longest GPU name
    private const int WUtil    = 4;   // "GPU" /      | "100%" ("use")
    private const int WMemUtil = 4;   // "Mem" /      | "100%" ("use")
    private const int WSm      = 4;   // "SM"         | "100%"
    private const int WTemp    = 4;   // "Temp"       | "100°C"
    private const int WPower   = 8;   // "Power"      | "1000/1000W" (int watts)
    private const int WMemory  = 17;  // "VRAM"/      | "96% 23784/24576MB" ("Memory") — pct + used/total MB
    private const int WMemClk  = 8;   // "Mem" /      | "10000MHz" ("Clock") — exact fit for a clock above 10000 MHz, one space of padding for the usual 4-digit clocks
    private const int WFan     = 4;   // "Fan"        | "100%"
    private const int WSysRam  = 13;  // "System RAM" | "100% 83/128GB" (fits one line)
    private const int WCommit  = 14;  // "Commit SysMem" | "98% 188/191GB" (commit charge vs commit limit)
    private const int WPcie    = 13;  // "PCIe"       | "4.0x16/32GB/s"
    private const int Sep      = 1;   // single space between columns (compact table)

    // ANSI SGR pressure colours (reset after each). White ≤50, yellow 51-75, orange 76-90, red 91-100.
    private const string CWhite  = "\u001b[97m";
    private const string CYellow = "\u001b[93m";
    private const string COrange = "\u001b[38;5;208m";
    private const string CRed    = "\u001b[91m";
    private const string CReset  = "\u001b[0m";

    /// <summary>
    /// Renders a <see cref="SystemSnapshot"/> plus the machine's physical-RAM and committed-memory
    /// readings as an nvidia-smi-style, monospaced, column-aligned text table for headless / CLI
    /// consumption. <paramref name="buildTag"/> is this binary's release identity (e.g.
    /// "cli/20261121_1344"); empty = dev build. <paramref name="useColor"/> wraps pressure metrics
    /// in ANSI colour; pass false for redirected output or when VT is unavailable.
    /// </summary>
    public static string Format(SystemSnapshot s, long ramUsedBytes, long ramTotalBytes,
        long committedBytes, long commitLimitBytes, string buildTag, bool useColor)
    {
        var sb = new StringBuilder();

        // Header lines: system-level version info (nvidia-smi style banner), this
        // binary's release identity (mirrors the GUI header's "[Latest release: …]")
        // and the labelled snapshot time.
        sb.Append("Driver: ").Append(NonEmpty(s.DriverVersion));
        sb.Append("  CUDA: ").Append(NonEmpty(s.CudaDriverVersion));
        sb.Append("  NVML: ").Append(NonEmpty(s.NvmlVersion));
        sb.AppendLine();
        sb.Append("Build: ").AppendLine(string.IsNullOrWhiteSpace(buildTag) ? "dev build" : buildTag);
        sb.Append("Current time: ").Append(s.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
        sb.AppendLine();
        sb.AppendLine();

        if (s.GpuCount == 0)
        {
            sb.AppendLine("No GPUs found.");
            return sb.ToString();
        }

        // Header rows. The wrapped labels put their first word on line 1 ("GPU"/"use",
        // "Mem"/"use", "VRAM"/"Memory", "Mem"/"Clock"); every other label sits on line 2 only
        // (blank padding above it), so line 2 carries the full header and pads the last column.
        sb.Append(Spaces(WIdx)).Append(Spaces(Sep));
        sb.Append(Spaces(WName)).Append(Spaces(Sep));
        sb.Append(PadL("GPU", WUtil)).Append(Spaces(Sep));
        sb.Append(PadL("Mem", WMemUtil)).Append(Spaces(Sep));
        sb.Append(Spaces(WSm)).Append(Spaces(Sep));
        sb.Append(Spaces(WTemp)).Append(Spaces(Sep));
        sb.Append(Spaces(WPower)).Append(Spaces(Sep));
        sb.Append(PadL("VRAM", WMemory)).Append(Spaces(Sep));
        sb.Append(PadL("Mem", WMemClk)).Append(Spaces(Sep));
        sb.Append(Spaces(WFan)).Append(Spaces(Sep));
        sb.Append(Spaces(WSysRam)).Append(Spaces(Sep));
        sb.Append(Spaces(WCommit)).Append(Spaces(Sep));
        sb.Append(Spaces(WPcie));
        sb.AppendLine();

        sb.Append(Pad("Id", WIdx)).Append(Spaces(Sep));
        sb.Append(Pad("Name", WName)).Append(Spaces(Sep));
        sb.Append(PadL("use", WUtil)).Append(Spaces(Sep));
        sb.Append(PadL("use", WMemUtil)).Append(Spaces(Sep));
        sb.Append(PadL("SM", WSm)).Append(Spaces(Sep));
        sb.Append(PadL("Temp", WTemp)).Append(Spaces(Sep));
        sb.Append(PadL("Power", WPower)).Append(Spaces(Sep));
        sb.Append(PadL("Memory", WMemory)).Append(Spaces(Sep));
        sb.Append(PadL("Clock", WMemClk)).Append(Spaces(Sep));
        sb.Append(PadL("Fan", WFan)).Append(Spaces(Sep));
        sb.Append(PadL("System RAM", WSysRam)).Append(Spaces(Sep));
        sb.Append(PadL("Commit SysMem", WCommit)).Append(Spaces(Sep));
        sb.Append(PadL("PCIe", WPcie));
        sb.AppendLine();

        // Separator row (dashes).
        sb.Append(Dash(WIdx)).Append(Spaces(Sep));
        sb.Append(Dash(WName)).Append(Spaces(Sep));
        sb.Append(Dash(WUtil)).Append(Spaces(Sep));
        sb.Append(Dash(WMemUtil)).Append(Spaces(Sep));
        sb.Append(Dash(WSm)).Append(Spaces(Sep));
        sb.Append(Dash(WTemp)).Append(Spaces(Sep));
        sb.Append(Dash(WPower)).Append(Spaces(Sep));
        sb.Append(Dash(WMemory)).Append(Spaces(Sep));
        sb.Append(Dash(WMemClk)).Append(Spaces(Sep));
        sb.Append(Dash(WFan)).Append(Spaces(Sep));
        sb.Append(Dash(WSysRam)).Append(Spaces(Sep));
        sb.Append(Dash(WCommit)).Append(Spaces(Sep));
        sb.Append(Dash(WPcie));
        sb.AppendLine();

        // System RAM and committed memory are machine-wide, not per-GPU: the same reading
        // repeats on every row so the table stays rectangular (the user asked for columns).
        var sysRam = SysRam(ramUsedBytes, ramTotalBytes, useColor);
        var commit = Commit(committedBytes, commitLimitBytes, useColor);

        foreach (var g in s.Gpus)
        {
            sb.Append(Pad(g.Index.ToString(CultureInfo.InvariantCulture), WIdx)).Append(Spaces(Sep));
            sb.Append(Pad(g.Name, WName)).Append(Spaces(Sep));
            sb.Append(ColorPctL(g.GpuUtilizationPct, WUtil, useColor)).Append(Spaces(Sep));
            sb.Append(ColorPctL(g.MemoryUtilizationPct, WMemUtil, useColor)).Append(Spaces(Sep));
            sb.Append(ColorPctL(g.SmUtilizationPct, WSm, useColor)).Append(Spaces(Sep));
            sb.Append(PadL(ColorTemp(g.TemperatureGpu, useColor), WTemp)).Append(Spaces(Sep));
            sb.Append(PadL(Power(g.PowerMw, g.EnforcedPowerLimitMw), WPower)).Append(Spaces(Sep));
            sb.Append(PadL(VramMemory(g.MemoryUsedBytes, g.MemoryTotalBytes, useColor), WMemory)).Append(Spaces(Sep));
            sb.Append(PadL(MemClkVal(g.MemoryClockMhz), WMemClk)).Append(Spaces(Sep));
            sb.Append(ColorPctL(g.FanSpeedPct, WFan, useColor)).Append(Spaces(Sep));
            sb.Append(PadL(sysRam, WSysRam)).Append(Spaces(Sep));
            sb.Append(PadL(commit, WCommit)).Append(Spaces(Sep));
            sb.Append(PadL(Pcie(g), WPcie));
            sb.AppendLine();
        }

        return sb.ToString();
    }

    // ── helpers ─────────────────────────────────────────────────

    private static string NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? "N/A" : s!;

    private static string Pad(string? s, int width) =>
        (s ?? "N/A").PadRight(width);

    private static string PadL(string? s, int width) =>
        (s ?? "N/A").PadLeft(width);

    private static string Dash(int width) => new string('-', width);

    private static string Spaces(int n) => new string(' ', n);

    /// <summary>Pressure colour for a 0-100 load value: white ≤50, yellow 51-75, orange 76-90,
    /// red 91-100. Values outside 0-100 clamp to the nearest band.</summary>
    private static string BandColor(double pct) =>
        pct <= 50 ? CWhite : pct <= 75 ? CYellow : pct <= 90 ? COrange : CRed;

    /// <summary>Wrap <paramref name="text"/> in a pressure colour (by <paramref name="pct"/>) when
    /// <paramref name="useColor"/>, else return it unchanged. A negative pct sentinel stays plain.</summary>
    private static string ColorBy(string text, double pct, bool useColor) =>
        !useColor || pct < 0 ? text : BandColor(pct) + text + CReset;

    /// <summary>A percentage cell (e.g. "42%") padded left to <paramref name="width"/>, coloured by
    /// its own value when <paramref name="useColor"/>. The padding sits outside the colour so column
    /// alignment is unaffected and the cell-diff sees blank cells as uncoloured.</summary>
    private static string ColorPctL(int v, int width, bool useColor)
    {
        var text = Pct(v);
        if (!useColor || v < 0) return text.PadLeft(width);
        return BandColor(v) + text.PadLeft(width) + CReset;
    }

    /// <summary>Temperature cell ("30°C") coloured by its own °C value on the 0-100 pressure scale.</summary>
    private static string ColorTemp(int v, bool useColor)
    {
        var text = TempVal(v);
        return ColorBy(text, v, useColor);
    }

    /// <summary>Percentage: "34%" or N/A for negative sentinel.</summary>
    private static string Pct(int v) => v < 0 ? "N/A" : $"{v}%";

    /// <summary>Temperature: "30°C" or N/A for negative sentinel.</summary>
    private static string TempVal(int v) => v < 0 ? "N/A" : $"{v}\u00B0C";

    /// <summary>Memory clock: "9501MHz" — no thousands separator (invariant culture), so a
    /// clock above 10000 MHz renders as "10000MHz". N/A for negative sentinel.</summary>
    private static string MemClkVal(int v) => v < 0 ? "N/A" : v.ToString(CultureInfo.InvariantCulture) + "MHz";

    /// <summary>Power: "usage / cap W" in whole watts; a negative usage sentinel renders N/A.</summary>
    private static string Power(int usageMw, int capMw) =>
        usageMw < 0 ? "N/A" : $"{Watts(usageMw)}/{Watts(capMw)}W";

    /// <summary>
    /// mW → whole watts (rounded): 14600 → "15", a valid 0 → "0"; a negative sentinel renders N/A.
    /// Invariant culture so no thousands separator is ever emitted.
    /// </summary>
    private static string Watts(int mw) =>
        mw < 0 ? "N/A" : ((int)Math.Round(mw / 1000.0, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// VRAM memory: "96% 23784/24576MB" — the used share of this card's framebuffer plus the
    /// actual used / total in whole MB. When useColor, the leading percentage and the used figure
    /// are coloured by pressure; the "/totalMB" denominator stays plain. 0 total renders as N/A.
    /// </summary>
    private static string VramMemory(long usedBytes, long totalBytes, bool useColor)
    {
        if (totalBytes <= 0) return "N/A";
        int pct = (int)Math.Round(usedBytes * 100.0 / totalBytes);
        var used = Mb(usedBytes);
        var total = Mb(totalBytes);
        if (!useColor) return $"{pct}% {used}/{total}MB";
        // Colour the "NN% used" pressure portion; leave "/totalMB" uncoloured.
        return BandColor(pct) + $"{pct}% {used}" + CReset + $"/{total}MB";
    }

    /// <summary>Bytes → MB (integer). Invariant culture so no thousands/comma separator is ever emitted.</summary>
    private static string Mb(long bytes) => (bytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// System RAM: "63% 41/64GB" — the used share of physical memory plus the actual used / total
    /// values in whole GB (GiB, 1024³ rounded — the same numbers Task Manager shows). When useColor,
    /// the leading percentage and the used figure are coloured by pressure; the "/totalGB" stays
    /// plain. A non-positive total (OS read failed) renders N/A; never divides by zero.
    /// </summary>
    private static string SysRam(long usedBytes, long totalBytes, bool useColor)
    {
        if (totalBytes <= 0) return "N/A";
        int pct = (int)Math.Round(usedBytes * 100.0 / totalBytes);
        var used = Gb(usedBytes);
        var total = Gb(totalBytes);
        if (!useColor) return $"{pct}% {used}/{total}GB";
        return BandColor(pct) + $"{pct}% {used}" + CReset + $"/{total}GB";
    }

    /// <summary>
    /// Committed memory: "98% 188/191GB" — the commit charge (what has been promised, physical +
    /// paged) as a share of the commit limit (RAM + page file), plus both figures in whole GB. Same
    /// colouring rule as <see cref="SysRam"/>: percentage and used are coloured, the limit is plain.
    /// A non-positive limit renders N/A; never divides by zero.
    /// </summary>
    private static string Commit(long committedBytes, long commitLimitBytes, bool useColor)
    {
        if (commitLimitBytes <= 0) return "N/A";
        int pct = (int)Math.Round(committedBytes * 100.0 / commitLimitBytes);
        var used = Gb(committedBytes);
        var limit = Gb(commitLimitBytes);
        if (!useColor) return $"{pct}% {used}/{limit}GB";
        return BandColor(pct) + $"{pct}% {used}" + CReset + $"/{limit}GB";
    }

    /// <summary>
    /// Bytes → whole GB (GiB, 1024³, rounded away from zero): 83.1 → "83", 127.8 → "128".
    /// Invariant culture (no comma separator).
    /// </summary>
    private static string Gb(long bytes) =>
        ((long)Math.Round(bytes / (1024.0 * 1024 * 1024), MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// PCIe: "{gen}.0x{width}/{bandwidth}GB/s" — mirrors the GUI's PCIe values:
    /// the link config from <see cref="GpuSnapshot.PcieLabel"/> (the overview
    /// grid cell) plus the theoretical bandwidth in GB/s from
    /// <see cref="GpuSnapshot.PcieBandwidthGbps"/> (the charted "PCIe Bandwidth"
    /// card). "N/A" when NVML reports no link (gen or width == 0).
    /// </summary>
    private static string Pcie(GpuSnapshot g) =>
        g.PcieBandwidthGbps > 0
            ? $"{g.PcieLabel.Replace(" ", string.Empty, StringComparison.Ordinal)}/{g.PcieBandwidthGbps.ToString("0.##", CultureInfo.InvariantCulture)}GB/s"
            : "N/A";
}