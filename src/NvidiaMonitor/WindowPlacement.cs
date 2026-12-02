using System;
using System.IO;
using System.Text.Json;

namespace HectorBravo.Nvidia.Monitor;

/// <summary>
/// Remembers the dashboard window's last placement (position + size + whether it was
/// maximised) so it reopens exactly where the user left it — including on a non-primary
/// monitor — instead of being centred on the main screen every launch. Stored as a small
/// JSON file under %LOCALAPPDATA%\NvidiaMonitor\. All reads/writes are best-effort; any
/// failure falls back to the normal startup behaviour.
/// </summary>
internal sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }

    private static readonly string Dir =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NvidiaMonitor");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    /// <summary>Loads the saved placement, or null if absent/invalid (never throws).</summary>
    public static WindowPlacement? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var p = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(FilePath));
            if (p == null || p.Width <= 0 || p.Height <= 0) return null; // nonsense → ignore
            return p;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Persists the placement; best-effort, never throws.</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(FilePath, json);
        }
        catch
        {
            // best effort — placement memory must never crash or annoy the app.
        }
    }
}
