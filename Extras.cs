using System.Globalization;
using System.Management;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Shape = System.Windows.Shapes;

namespace DynamicIsland;

/// <summary>Laptop screen brightness through WMI (desktop monitors don't support this).</summary>
public static class ScreenBrightness
{
    public static int Get()
    {
        try
        {
            using var s = new ManagementObjectSearcher(@"root\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (ManagementObject o in s.Get()) return Convert.ToInt32(o["CurrentBrightness"]);
        }
        catch { }
        return -1;
    }

    public static void Set(int v)
    {
        try
        {
            using var s = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            foreach (ManagementObject o in s.Get())
                o.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)Math.Clamp(v, 0, 100) });
        }
        catch { }
    }
}

/// <summary>Weather from Open-Meteo (free, no API key).</summary>
public class WeatherService
{
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(8) };
    double lat, lon;
    string lastCity = "";

    public bool Ok;
    public double Temp, Hi, Lo;
    public string Desc = "", City = "", Icon = "";

    public async Task RefreshAsync(string city)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(city)) { Ok = false; return; }
            if (city != lastCity)
            {
                using var g = JsonDocument.Parse(await http.GetStringAsync(
                    "https://geocoding-api.open-meteo.com/v1/search?count=1&name=" + Uri.EscapeDataString(city)));
                var r = g.RootElement.GetProperty("results")[0];
                lat = r.GetProperty("latitude").GetDouble();
                lon = r.GetProperty("longitude").GetDouble();
                City = r.GetProperty("name").GetString() ?? city;
                lastCity = city;
            }
            string u = "https://api.open-meteo.com/v1/forecast?latitude=" + lat.ToString(CultureInfo.InvariantCulture) +
                       "&longitude=" + lon.ToString(CultureInfo.InvariantCulture) +
                       "&current=temperature_2m,weather_code&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1";
            using var f = JsonDocument.Parse(await http.GetStringAsync(u));
            var cur = f.RootElement.GetProperty("current");
            var day = f.RootElement.GetProperty("daily");
            Temp = cur.GetProperty("temperature_2m").GetDouble();
            Hi = day.GetProperty("temperature_2m_max")[0].GetDouble();
            Lo = day.GetProperty("temperature_2m_min")[0].GetDouble();
            (Desc, Icon) = Describe(cur.GetProperty("weather_code").GetInt32());
            Ok = true;
        }
        catch { }   // keep the last good values if the network drops
    }

    static (string, string) Describe(int c) => c switch
    {
        0 => ("Clear", "☀"),
        1 or 2 => ("Partly cloudy", "⛅"),
        3 => ("Overcast", "☁"),
        45 or 48 => ("Fog", "〰"),
        >= 51 and <= 57 => ("Drizzle", "☂"),
        >= 61 and <= 67 => ("Rain", "☂"),
        >= 71 and <= 77 => ("Snow", "❄"),
        >= 80 and <= 82 => ("Showers", "☂"),
        >= 95 => ("Thunderstorm", "⚡"),
        _ => ("Cloudy", "☁")
    };
}

public class ClipItem
{
    public string Text { get; set; } = "";
    public string Preview
    {
        get
        {
            var t = Text.Replace("\r", " ").Replace("\n", " ").Trim();
            return t.Length > 40 ? t[..40] + "…" : t;
        }
    }
}

/// <summary>Apple-Watch style activity ring with a value in the middle.</summary>
public class Gauge
{
    public StackPanel Root = new() { HorizontalAlignment = HorizontalAlignment.Center };
    readonly Shape.Path arc = new() { StrokeThickness = 9, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    readonly TextBlock val = new() { FontSize = 20, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    public Gauge(string label, string color)
    {
        arc.Stroke = (SolidColorBrush)new BrushConverter().ConvertFromString(color);
        var ring = new Canvas { Width = 92, Height = 92 };
        var track = new Shape.Ellipse { Width = 76, Height = 76, StrokeThickness = 9, Stroke = new SolidColorBrush(Color.FromArgb(0x26, 255, 255, 255)) };
        Canvas.SetLeft(track, 8); Canvas.SetTop(track, 8);
        ring.Children.Add(track);
        ring.Children.Add(arc);

        var holder = new Grid { Width = 92, Height = 92 };
        holder.Children.Add(ring);
        holder.Children.Add(val);
        Root.Children.Add(holder);
        Root.Children.Add(new TextBlock { Text = label, FontSize = 12, Opacity = 0.65, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) });
        Set(0, "–");
    }

    public void Set(double pct, string text)
    {
        pct = Math.Clamp(pct, 0, 100);
        double th = Math.Max(0.5, pct * 3.5999) * Math.PI / 180;
        var end = new Point(46 + 38 * Math.Sin(th), 46 - 38 * Math.Cos(th));
        var fig = new PathFigure { StartPoint = new Point(46, 8) };
        fig.Segments.Add(new ArcSegment(end, new Size(38, 38), 0, th > Math.PI, SweepDirection.Clockwise, true));
        arc.Data = new PathGeometry(new[] { fig });
        val.Text = text;
    }
}
