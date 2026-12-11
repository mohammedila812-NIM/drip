using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DynamicIsland;

public class AlertItem
{
    public string Label { get; set; } = "Alarm";
    public DateTime At { get; set; }
    public bool Daily { get; set; }

    [JsonIgnore]
    public string Display => (Daily ? "Daily " + At.ToString("HH:mm") : At.ToString("ddd HH:mm")) + "   " + Label;
}

public class Settings
{
    public string Accent { get; set; } = "#7C5CFF";
    public string IslandColor { get; set; } = "#000000";
    public double Scale { get; set; } = 1.0;
    public double Opacity { get; set; } = 1.0;
    public double Radius { get; set; } = 220;     // how far away the liquid starts reacting to the mouse
    public double TopGap { get; set; } = 6;       // gap between screen edge and floating pill
    public bool LyricsCompact { get; set; } = true;
    public bool Liquid { get; set; } = true;
    public bool Clock24 { get; set; } = false;
    public bool Seconds { get; set; } = false;
    public bool AutoCollapse { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public bool Adaptive { get; set; } = true;        // colours follow the album art
    public bool HideFullscreen { get; set; } = true;  // hide over fullscreen apps / games
    public bool ClipHistory { get; set; } = true;     // kept in memory only, never saved
    public string City { get; set; } = "Kolkata";     // for the weather card
    public string Notes { get; set; } = "";
    public ObservableCollection<AlertItem> Alerts { get; set; } = new();

    static string FilePath => Path.Combine(AppContext.BaseDirectory, "settings.json");

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings(); }
        catch { return new Settings(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
