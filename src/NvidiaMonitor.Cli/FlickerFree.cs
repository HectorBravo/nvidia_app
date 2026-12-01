using System.Runtime.InteropServices;
using System.Text;

namespace HectorBravo.Nvidia.Test;

/// <summary>
/// Flicker-free redraw for the CLI <c>--watch</c> feed. The previous frame is kept
/// in memory as a fixed-width grid and repaints ONLY the glyphs (at their exact
/// row+column) whose value actually changed — the rest of the screen is left
/// untouched, so the live feed flickers minimally. Requires VT processing, which
/// <see cref="TryEnableVt"/> turns on for classic conhost.
/// </summary>
public static class FlickerFree
{
    private const string Esc         = "\u001b";
    private const string HideCursor  = Esc + "[?25l";
    private const string ShowCursor  = Esc + "[?25h";
    private const string ClearScreen = Esc + "[2J" + Esc + "[H"; // clear + home (top-left anchor)

    // ── VT mode (so classic conhost interprets the escapes above) ────────────
    private const int STD_OUTPUT_HANDLE = -11;
    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(nint hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(nint hConsoleHandle, uint dwMode);

    private static bool _vtTried;
    private static bool _vtEnabled;

    /// <summary>
    /// Turn on ENABLE_VIRTUAL_TERMINAL_PROCESSING on stdout so the redraw escapes
    /// render instead of printing as literal junk. Safe to call many times; no-op
    /// when there is no console (redirected output) or VT is unsupported.
    /// </summary>
    public static bool TryEnableVt()
    {
        if (_vtTried) return _vtEnabled;
        _vtTried = true;
        try
        {
            var h = GetStdHandle(STD_OUTPUT_HANDLE);
            if (h == nint.Zero || h == -1) return false; // no console
            if (!GetConsoleMode(h, out var mode)) return false;
            _vtEnabled = SetConsoleMode(h, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
        }
        catch { _vtEnabled = false; }
        return _vtEnabled;
    }

    /// <summary>Split the frame into clean physical lines. SmiFormatter builds with
    /// AppendLine() ("\r\n"); normalising CRLF/CR → LF first prevents a trailing
    /// '\r' from corrupting a padded line later (it would return to column 1 and let
    /// padding spaces overwrite the text).</summary>
    private static string[] SplitLines(string frame) =>
        frame.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    /// <summary>Clamp a line to the visible width so it never auto-wraps (wrap =
    /// extra physical rows that break row math and cause scroll flicker).</summary>
    private static string ClampWidth(string line)
    {
        int max;
        try { max = Console.WindowWidth - 1; } catch { max = line.Length; }
        if (max < 1) max = 1;
        return line.Length <= max ? line : line[..max];
    }

    // Retained grid for the cell diff.
    private static string[] _cellPrev = Array.Empty<string>();
    private static bool _cellStarted;

    /// <summary>Hide the cursor for the live feed so no caret rests on the redrawn
    /// area; restored by <see cref="Reset"/> on exit. No-op without VT.</summary>
    public static void HideCursorLive() => Console.Write(HideCursor);

    /// <summary>
    /// Cell-level dirty diff: compare the new frame to the retained previous grid and
    /// rewrite only runs of characters whose value changed, at their exact row+column
    /// (CUP). The grid is kept at a fixed width = max(current, previous) and both sides
    /// are padded to it, so shrinking values ("100%" → "0%", "1000MB" → "5MB") blank
    /// every column the wider value used. Absolute CUP is safe because the watch loop
    /// clears once to anchor the block at the top and this method never emits newlines
    /// after the first frame, so the buffer cannot scroll and a row index always maps
    /// to the same screen line.
    /// </summary>
    public static void DrawCells(string frame)
    {
        var rawLines = SplitLines(frame).Select(ClampWidth).ToList();
        var curMax = rawLines.Count > 0 ? rawLines.Max(l => l.Length) : 0;
        var prevMax = _cellStarted && _cellPrev.Length > 0 ? _cellPrev.Max(l => l.Length) : 0;
        var maxLen = Math.Max(curMax, prevMax);
        if (maxLen == 0) return;

        var lines = rawLines.Select(l => l.PadRight(maxLen)).ToList();

        var sb = new StringBuilder();
        sb.Append(HideCursor);

        if (!_cellStarted)
        {
            // First frame: clear + home to the true top-left, then lay every row at
            // its ABSOLUTE screen row, so the first paint and every later diff share
            // one coordinate system and cannot drift off by one.
            sb.Append(ClearScreen);
            for (var r = 0; r < lines.Count; r++)
            {
                sb.Append(Esc + "[" + (r + 1) + ";1H");
                sb.Append(lines[r]);
            }
            _cellPrev = lines.ToArray();
            _cellStarted = true;
            Console.Write(sb.ToString());
            return;
        }

        var rows = Math.Max(lines.Count, _cellPrev.Length);
        for (var r = 0; r < rows; r++)
        {
            // Both sides padded to the shared maxLen so columns a wider value used but
            // the narrower one no longer fills are compared (digit vs ' ') and erased.
            var oldLine = (r < _cellPrev.Length ? _cellPrev[r] : string.Empty).PadRight(maxLen);
            var newLine = (r < lines.Count ? lines[r] : string.Empty).PadRight(maxLen);
            if (oldLine == newLine) continue; // identical row — touch nothing

            var c = 0;
            while (c < maxLen)
            {
                while (c < maxLen && oldLine[c] == newLine[c]) c++; // skip equal cells
                if (c >= maxLen) break;
                var start = c;
                while (c < maxLen && oldLine[c] != newLine[c]) c++; // grow changed run
                sb.Append(Esc + "[" + (r + 1) + ";" + (start + 1) + "H"); // CUP to run
                sb.Append(newLine.Substring(start, c - start));            // only the run
            }
        }

        _cellPrev = lines.ToArray();
        Console.Write(sb.ToString());
    }

    /// <summary>Restore the console on exit (cursor visible) and forget the retained
    /// frame so a later run starts fresh.</summary>
    public static void Reset()
    {
        _cellStarted = false;
        _cellPrev = Array.Empty<string>();
        try { Console.Write(ShowCursor); } catch { }
    }
}
