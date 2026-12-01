using System.Runtime.InteropServices;
using System.Text;

namespace HectorBravo.Nvidia.Test;

/// <summary>
/// Console redraw strategies for the <c>--watch</c> loop, designed to eliminate
/// the blank-flash "flicker" that a naive <c>Console.Clear()</c> + reprint causes.
/// Each option is a self-contained draw method so a user can pick the one that
/// looks best in their terminal.
///
/// IMPORTANT: every ANSI escape below only renders if VT (virtual terminal)
/// processing is enabled on the output handle. Modern Windows Terminal does this
/// automatically; classic conhost under PowerShell 5.1 does NOT — without it the
/// raw bytes are printed literally ("[H", "[2K", "[?25l" …). Call
/// <see cref="TryEnableVt"/> once before the first Draw so the sequences work in
/// both hosts. Options 2/3 need no VT but are still clamped + single-written.
/// </summary>
public static class FlickerFree
{
    // ANSI escape codes — all work in Windows Terminal, VS Code, PowerShell 7+,
    // and classic conhost on Windows 10 1511+ once VT mode is enabled.
    private const string Esc    = "\u001b";
    private const string HideCursor  = Esc + "[?25l";
    private const string ShowCursor  = Esc + "[?25h";
    private const string HomeCursor  = Esc + "[H";      // cursor to row 1, col 1
    private const string EraseLine   = Esc + "[2K";     // clear current line
    private const string ClearBelow = Esc + "[J";       // clear from cursor to end of screen
    private const string EnterAlt    = Esc + "[?1049h";
    private const string LeaveAlt    = Esc + "[?1049l";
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
    /// Turn on ENABLE_VIRTUAL_TERMINAL_PROCESSING on stdout so the ANSI escapes
    /// below render instead of printing as literal junk. Safe to call many times;
    /// no-ops when there is no console (redirected output) or VT is unsupported.
    /// Returns true when VT is active.
    /// </summary>
    public static bool TryEnableVt()
    {
        if (_vtTried) return _vtEnabled;
        _vtTried = true;
        try
        {
            var h = GetStdHandle(STD_OUTPUT_HANDLE);
            if (h == nint.Zero || h == -1) return false;   // no console
            if (!GetConsoleMode(h, out var mode)) return false;
            _vtEnabled = SetConsoleMode(h, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
        }
        catch
        {
            _vtEnabled = false; // P/Invoke unavailable (e.g. redirected stdout)
        }
        return _vtEnabled;
    }

    /// <summary>
    /// Split the frame into clean physical lines. SmiFormatter builds with
    /// AppendLine() = "\r\n", so a raw Split('\n') leaves a trailing '\r' on each
    /// line; when a changed line is later emitted as text + PadRight(spaces), that
    /// '\r' returns to column 1 and the padding spaces overwrite the text with
    /// blanks (short lines like Driver/Build vanish). Normalize CRLF/CR → LF first.
    /// </summary>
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

    // ─────────────────────────────────────────────────────────────────────────
    // Option 1 — ANSI: hide cursor, move home, clear each line, write new frame
    //
    // No blank screen at all: every line is erased and rewritten in the same
    // draw call, in order, so the display never shows an empty buffer.
    // ─────────────────────────────────────────────────────────────────────────
    public static void DrawAnsi(string frame)
    {
        var lines = SplitLines(frame);
        var sb = new StringBuilder();
        sb.Append(HideCursor);   // hide the blinking cursor while animating
        for (var i = 0; i < lines.Length; i++)
        {
            // Absolute cursor address: row i+1, col 1 (1-based). Single-string
            // build below means one write — the OS repaints once, no per-line gap.
            sb.Append(Esc + "[" + (i + 1) + ";1H");
            sb.Append(EraseLine);                            // clear the whole line
            sb.Append(ClampWidth(lines[i]));
        }
        sb.Append(ClearBelow);   // wipe any leftover rows from a taller previous frame
        Console.Write(sb.ToString());
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Option 2 — Full-buffer rewrite: cursor home, write new frame, clear tail
    //
    // The blank flash only appears when the new frame is shorter than the
    // previous one (fewer GPUs, no update notice). For equal or longer frames
    // there is zero flicker.
    // ─────────────────────────────────────────────────────────────────────────
    public static void DrawFullBuffer(string frame)
    {
        var lines = SplitLines(frame).Select(ClampWidth).ToList();
        var maxLineLen = lines.Max(l => l.Length);

        // Build the whole frame as ONE string and write it once. Pad every line to
        // the widest so a previously-wider line's tail is overwritten (no ghosts).
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            sb.Append(lines[i].PadRight(maxLineLen));
            if (i < lines.Count - 1) sb.Append('\n');
        }

        try
        {
            // Anchor at the top of the visible window (not buffer origin), so the
            // rewrite lands where the previous frame is — even after any scroll.
            Console.SetCursorPosition(0, Console.WindowTop);
            Console.Write(sb.ToString());

            // Clear any leftover lines from a previously-taller frame.
            Console.SetCursorPosition(0, Math.Min(Console.WindowTop + lines.Count, Console.WindowHeight - 1));
            Console.Clear();
        }
        catch (Exception)
        {
            // No console buffer (redirected output): just emit the frame plainly.
            Console.WriteLine(sb.ToString());
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Option 3 — Fixed-size frame: pad to a constant number of lines, then
    // rewrite in place. Because the frame is always the same height, a simple
    // cursor-home + write is sufficient — no Clear is ever needed.
    // ─────────────────────────────────────────────────────────────────────────
    private const int FixedFrameLines = 40;

    public static void DrawFixedSize(string frame)
    {
        var lines = SplitLines(frame).Select(ClampWidth).ToList();
        // Pad the frame to exactly FixedFrameLines rows (with blanks) so the height
        // is constant — the rewrite then always lands exactly over the old frame.
        while (lines.Count < FixedFrameLines)
            lines.Add(string.Empty);
        if (lines.Count > FixedFrameLines)
            lines = lines.Take(FixedFrameLines).ToList(); // never exceed

        var maxLineLen = lines.Max(l => l.Length);
        var sb = new StringBuilder();
        for (var i = 0; i < FixedFrameLines; i++)
        {
            // Overwrite in place. No Console.Clear — nothing ever goes blank.
            sb.Append(lines[i].PadRight(maxLineLen));
            if (i < FixedFrameLines - 1) sb.Append('\n');
        }
        try
        {
            Console.SetCursorPosition(0, Console.WindowTop);
            Console.Write(sb.ToString());
        }
        catch (Exception)
        {
            Console.Write(sb.ToString());
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Option 4 — Alternate screen buffer (enter/exit) + full-buffer rewrite
    //
    // Entering the alt screen gives a clean, scrollback-free canvas. Exiting
    // restores the original screen exactly. Combined with the full-buffer
    // rewrite (option 2 logic) this is the cleanest look in modern terminals.
    // ─────────────────────────────────────────────────────────────────────────
    public static void EnterAltScreen()  => Console.Write(EnterAlt);
    public static void LeaveAltScreen()  => Console.Write(LeaveAlt);

    /// <summary>
    /// Hide the cursor for the live feed so no caret rests on the redrawn area.
    /// The cursor is restored by <see cref="Reset"/> on exit. No-op without VT.
    /// </summary>
    public static void HideCursorLive() => Console.Write(HideCursor);

    public static void DrawAltScreen(string frame)
    {
        var lines = SplitLines(frame).Select(ClampWidth).ToList();
        var maxLineLen = lines.Max(l => l.Length);
        var sb = new StringBuilder();
        sb.Append(HideCursor);   // no caret resting on the canvas during the live feed
        for (var i = 0; i < lines.Count; i++)
        {
            sb.Append(lines[i].PadRight(maxLineLen));
            if (i < lines.Count - 1) sb.Append('\n');
        }
        sb.Append(ClearBelow); // wipe leftover rows from a taller previous frame
        try
        {
            Console.SetCursorPosition(0, 0);
            Console.Write(sb.ToString());
        }
        catch (Exception)
        {
            // No console buffer (e.g. redirected output): fall back to a plain write.
            Console.WriteLine(sb.ToString());
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Option 5 — Diff-based redraw: only emit a move + rewrite for lines whose
    // content changed since the last frame. Minimum ink, minimum flicker.
    // The caller must pass the previous frame's lines so we can compare.
    // Returns the new lines to be used as the "previous" next tick.
    // ─────────────────────────────────────────────────────────────────────────
    // Relative-cursor state for the main-buffer diff renderer (option 5).
    // We never use absolute ESC[H here: in the main (scrollback) buffer that
    // addresses the scrollback origin, which can be above the visible viewport,
    // pushing the top lines out of sight. Instead we keep the cursor inside the
    // frame block and move it relatively, so the buffer never grows and scrolls.
    private static bool _diffStarted;
    private static int _diffCursorRow; // 0-based frame row the cursor currently sits on

    public static string[] DrawDiff(string frame, string[] previousLines)
    {
        // Clamp before comparing/storing so what we diff equals what is on screen.
        var newLines = SplitLines(frame).Select(ClampWidth).ToArray();
        var maxLen = Math.Max(
            previousLines.Length > 0 ? previousLines.Max(l => l.Length) : 0,
            newLines.Length > 0 ? newLines.Max(l => l.Length) : 0);

        var sb = new StringBuilder();
        sb.Append(HideCursor);

        if (!_diffStarted)
        {
            // First frame: print the block downward from the current cursor (plain
            // newlines). No absolute moves, so nothing can land off-screen. The
            // cursor is left on the LAST frame row.
            for (var i = 0; i < newLines.Length; i++)
            {
                if (i > 0) sb.Append("\r\n"); // CRLF: guarantees column 1 for the next row
                sb.Append(newLines[i].PadRight(maxLen));
            }
            _diffCursorRow = Math.Max(0, newLines.Length - 1);
            _diffStarted = true;
        }
        else
        {
            // Return to the top of the frame block: up by the rows we are below it,
            // then to column 1. Moving up never scrolls, so the block stays put.
            if (_diffCursorRow > 0) sb.Append(Esc + "[" + _diffCursorRow + "A");
            sb.Append('\r');
            var cur = 0;

            // Manage the taller of old/new so rows that vanished get erased.
            var totalRows = Math.Max(newLines.Length, previousLines.Length);
            for (var i = 0; i < totalRows; i++)
            {
                // Move the cursor from its current frame row to row i (relative).
                if (i > cur) sb.Append(Esc + "[" + (i - cur) + "B");
                else if (i < cur) sb.Append(Esc + "[" + (cur - i) + "A");
                sb.Append('\r');
                cur = i;

                var oldLine = i < previousLines.Length ? previousLines[i] : string.Empty;
                var newLine = i < newLines.Length       ? newLines[i]       : string.Empty;

                if (oldLine == newLine)
                    continue; // unchanged — moved but wrote nothing, no flicker here

                sb.Append(EraseLine); // ESC[2K — clear this line only
                if (i < newLines.Length)
                    sb.Append(newLine.PadRight(maxLen)); // changed line
                // i >= newLines.Length → row that vanished: erased above, left blank.
            }
            _diffCursorRow = cur;
        }

        // Emit the whole update as ONE write — no per-line gap.
        Console.Write(sb.ToString());
        return newLines;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Option 6 — Cell-level dirty diff (retained grid).
    //
    // The previous frame is kept in memory as a fixed-width grid of lines. Each
    // new frame is compared cell by cell; only runs of *characters* whose value
    // actually changed are rewritten, at their exact row+column via a cursor
    // position (CUP) — the rest of every line is left untouched. So "51%"→"52%"
    // repaints a single glyph and the timestamp repaints only the seconds digits.
    //
    // Absolute CUP is safe here because the watch loop does a single Console.Clear
    // to anchor the block at the top, and this renderer never emits newlines after
    // the first frame, so the buffer cannot scroll and row N always maps to the
    // same screen line.
    // ─────────────────────────────────────────────────────────────────────────
    private static string[] _cellPrev = Array.Empty<string>();
    private static bool _cellStarted;

    public static void DrawCells(string frame)
    {
        // Clean + clamp each line. Use a SHARED width = max(current, previous) and
        // pad BOTH old and new to it. This is what makes shrinking values correct:
        // "100%" → "0%" (or "1000MB" → "5MB") must blank every column the wider
        // value used. If we only padded to the current width, a narrower frame
        // would leave stale glyphs in the columns between the old and new widths.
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
            // its ABSOLUTE screen row. Using absolute placement for the first frame
            // too (not just the diffs) keeps the first paint and every later diff in
            // the SAME coordinate system, so nothing can drift off by one.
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
            // Both sides padded to the shared maxLen, so columns a wider value used
            // but the narrower one no longer fills are compared (digit vs ' ') and
            // rewritten — guaranteeing the stale tail is erased.
            var oldLine = (r < _cellPrev.Length ? _cellPrev[r] : string.Empty).PadRight(maxLen);
            var newLine = (r < lines.Count ? lines[r] : string.Empty).PadRight(maxLen);
            if (oldLine == newLine) continue; // row identical — touch nothing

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

    // ─────────────────────────────────────────────────────────────────────────
    // Public dispatch — the watch loop in Program.cs calls this each tick.
    // ─────────────────────────────────────────────────────────────────────────
    /// <summary>Previous frame lines, maintained by the caller for option 5.</summary>
    public static string[] LastLines = Array.Empty<string>();

    public static void Draw(string frame, int option)
    {
        switch (option)
        {
            case 1: DrawAnsi(frame);
                     LastLines = frame.Split('\n');
                     break;
            case 2: DrawFullBuffer(frame);
                     LastLines = frame.Split('\n');
                     break;
            case 3: DrawFixedSize(frame);
                     LastLines = frame.Split('\n');
                     break;
            case 4: DrawAltScreen(frame);
                     LastLines = frame.Split('\n');
                     break;
            case 5: LastLines = DrawDiff(frame, LastLines);
                     break;
            case 6: DrawCells(frame);
                     break;
            default: // fall back to the original clear+reprint
                     try { Console.Clear(); } catch { }
                     Console.WriteLine(frame);
                     LastLines = frame.Split('\n');
                     break;
        }
    }

    /// <summary>Restore the console on exit (cursor visible, alt screen left).</summary>
    public static void Reset()
    {
        // Forget the diff renderer's position so a later run starts fresh.
        _diffStarted = false;
        _diffCursorRow = 0;
        // Forget the cell-grid renderer's retained frame too.
        _cellStarted = false;
        _cellPrev = Array.Empty<string>();
        LastLines = Array.Empty<string>();
        try { Console.Write(ShowCursor); } catch { }
        try { Console.Write(LeaveAlt);  } catch { }
    }
}
