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

    /// <summary>Number of visible columns in a line (escape sequences excluded).</summary>
    private static int VisibleLength(string s)
    {
        int n = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\u001b')
            {
                int j = i + 1;
                if (j < s.Length && s[j] == '[')
                {
                    j++;
                    while (j < s.Length && !(s[j] >= 'm' && s[j] <= '~')) j++; // scan to final byte
                    if (j < s.Length && s[j] == 'm') { i = j; continue; }       // SGR — not visible
                }
            }
            n++;
        }
        return n;
    }

    /// <summary>Clamp a line to the console's visible width so it never auto-wraps (wrap =
    /// extra physical rows that break row math and cause scroll flicker). Keeps every SGR
    /// sequence intact and truncates only visible cells.</summary>
    private static string ClampWidth(string line)
    {
        int max;
        try { max = Console.WindowWidth - 1; } catch { max = VisibleLength(line); }
        if (max < 1) max = 1;

        var sb = new StringBuilder(line.Length);
        int vis = 0;
        for (int i = 0; i < line.Length && vis < max;)
        {
            if (line[i] == '\u001b')
            {
                int j = i + 1;
                bool isSgr = j < line.Length && line[j] == '[';
                if (isSgr)
                {
                    j++;
                    while (j < line.Length && !(line[j] >= 'm' && line[j] <= '~')) j++;
                    if (j < line.Length && line[j] == 'm')
                    {
                        sb.Append(line, i, j - i + 1); // emit the whole escape, no visible cost
                        i = j + 1;
                        continue;
                    }
                }
            }
            sb.Append(line[i]);
            vis++;
            i++;
        }
        return sb.ToString();
    }

    /// <summary>Right-pad a line with blank cells to the target VISIBLE width, leaving any
    /// trailing SGR codes in place (they cost no columns).</summary>
    private static string PadVisible(string s, int visibleWidth)
    {
        int pad = visibleWidth - VisibleLength(s);
        return pad <= 0 ? s : s + new string(' ', pad);
    }

    // Retained grid for the cell diff (raw, escape-inclusive lines).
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
        var curMax = rawLines.Count > 0 ? rawLines.Max(VisibleLength) : 0;
        var prevMax = _cellStarted && _cellPrev.Length > 0 ? _cellPrev.Max(VisibleLength) : 0;
        var maxLen = Math.Max(curMax, prevMax);
        if (maxLen == 0) return;

        var lines = rawLines.Select(l => PadVisible(l, maxLen)).ToList();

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
            // Both sides padded to the shared visible width so columns a wider value used
            // but the narrower one no longer fills are compared (digit vs ' ') and erased.
            var oldLine = PadVisible(r < _cellPrev.Length ? _cellPrev[r] : string.Empty, maxLen);
            var newLine = PadVisible(r < lines.Count ? lines[r] : string.Empty, maxLen);

            // Walk both lines in lock-step over visible cells. A run of differing visible
            // glyphs is emitted as the raw substring (escapes included) that produced it,
            // addressed by its VISIBLE column so colour-length changes never mis-target CUP.
            int visCol = 0;
            int iOld = 0, iNew = 0;
            int runStartVis = -1;      // visible column where the current changed run began
            int runRawStart = -1;      // index into newLine where that run's raw bytes began

            while (visCol < maxLen)
            {
                var (oldGlyph, oldEsc, iOldNext) = ReadCell(oldLine, iOld);
                var (newGlyph, newEsc, iNewNext) = ReadCell(newLine, iNew);

                bool same = oldGlyph == newGlyph && oldEsc == newEsc;
                if (!same)
                {
                    if (runStartVis < 0)
                    {
                        runStartVis = visCol;
                        runRawStart = iNew - newEsc.Length; // include the escape that opens this cell
                    }
                }
                else if (runStartVis >= 0)
                {
                    FlushRun(sb, r, runStartVis, newLine.Substring(runRawStart, iNew - runRawStart));
                    runStartVis = -1;
                }

                visCol++;
                iOld = iOldNext;
                iNew = iNewNext;
            }

            if (runStartVis >= 0)
                FlushRun(sb, r, runStartVis, newLine.Substring(runRawStart, iNew - runRawStart));
        }

        _cellPrev = lines.ToArray();
        Console.Write(sb.ToString());
    }

    private static void FlushRun(StringBuilder sb, int row, int visCol, string raw) =>
        sb.Append(Esc + "[" + (row + 1) + ";" + (visCol + 1) + "H").Append(raw);

    /// <summary>Read one visible cell starting at <paramref name="i"/>: consume any leading
    /// SGR sequences, then the single visible glyph. Returns the glyph char, the raw escape
    /// text that preceded it, and the index just past the glyph.</summary>
    private static (char glyph, string esc, int next) ReadCell(string s, int i)
    {
        var esc = new StringBuilder();
        while (i < s.Length && s[i] == '\u001b')
        {
            int j = i + 1;
            if (j < s.Length && s[j] == '[')
            {
                j++;
                while (j < s.Length && !(s[j] >= 'm' && s[j] <= '~')) j++;
                if (j < s.Length && s[j] == 'm')
                {
                    esc.Append(s, i, j - i + 1);
                    i = j + 1;
                    continue;
                }
            }
            break; // not a well-formed SGR: treat the ESC as a visible glyph below
        }

        if (i < s.Length)
            return (s[i], esc.ToString(), i + 1);
        return ('\0', esc.ToString(), i); // ran past the end (shouldn't happen after padding)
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
