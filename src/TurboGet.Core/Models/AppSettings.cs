using System.Globalization;
using System.Text.Json;

namespace TurboGet.Core.Models;

public class AppSettings
{
    public string DownloadDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "TurboGet");
    public bool CategorizeFiles { get; set; } = true;
    public int Connections { get; set; } = 16;
    public int MaxConcurrent { get; set; } = 3;
    /// <summary>Global speed limit in KB/s. 0 = unlimited.</summary>
    public int SpeedLimitKBps { get; set; }

    public bool ScheduleEnabled { get; set; }
    public string ScheduleStart { get; set; } = "02:00";
    public string ScheduleEnd { get; set; } = "07:00";

    public int ServerPort { get; set; } = 19876;
    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool AutoStartNewDownloads { get; set; } = true;

    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TurboGet");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load(string? dataDir = null)
    {
        var path = Path.Combine(dataDir ?? DataDir, "settings.json");
        // The .tmp is a complete copy if a previous Save() died between writing it and moving it into place.
        foreach (var p in new[] { path, path + ".tmp" })
        {
            try
            {
                if (File.Exists(p) && JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(p)) is { } s)
                    return s;
            }
            catch { /* corrupted: try the next candidate, then fall back to defaults */ }
        }
        return new AppSettings();
    }

    public void Save(string? dataDir = null)
    {
        var dir = dataDir ?? DataDir;
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, true);
    }

    private static readonly string[] ClockFormats = { @"hh\:mm", @"h\:mm", @"hh\:mm\:ss", @"h\:mm\:ss" };

    /// <summary>
    /// Parses a time of day such as "02:30". Unlike <see cref="TimeSpan.TryParse(string?, out TimeSpan)"/>,
    /// a bare "2" is rejected instead of meaning two days, and the result is always within one day.
    /// </summary>
    public static bool TryParseClock(string? text, out TimeSpan time) =>
        TimeSpan.TryParseExact((text ?? "").Trim(), ClockFormats, CultureInfo.InvariantCulture, out time);

    public bool TryGetWindow(out TimeSpan start, out TimeSpan end)
    {
        end = default;
        return TryParseClock(ScheduleStart, out start) && TryParseClock(ScheduleEnd, out end);
    }
}
