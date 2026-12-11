using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Media.Control;

namespace DynamicIsland;

/// <summary>Reads whatever is playing (Spotify, browser, VLC...) through Windows' media session API.</summary>
public class MediaService
{
    GlobalSystemMediaTransportControlsSessionManager mgr;
    GlobalSystemMediaTransportControlsSession ses;
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(8) };
    int gen;
    TimeSpan tlPos, tlEnd;
    DateTimeOffset tlStamp = DateTimeOffset.UtcNow;

    public string Title = "", Artist = "";
    public bool Playing, LyricsLoading;
    public BitmapImage Art;
    public Color? ArtColor;        // dominant colour of the album art
    public double LyricOffset;     // seconds; user-adjustable lyric sync
    public List<(TimeSpan T, string Line)> Lyrics = new();
    public event Action Changed;

    public bool HasTrack => Title.Length > 0;
    public TimeSpan Duration => tlEnd;

    public TimeSpan Position
    {
        get
        {
            if (!Playing) return tlPos;
            var p = tlPos + (DateTimeOffset.UtcNow - tlStamp);
            return tlEnd > TimeSpan.Zero && p > tlEnd ? tlEnd : p;
        }
    }

    public async Task StartAsync()
    {
        try
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("DynamicIslandWindows/1.0");
            mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            mgr.CurrentSessionChanged += (_, _) => Attach();
            Attach();
        }
        catch { }
    }

    void Attach()
    {
        if (ses != null)
        {
            ses.MediaPropertiesChanged -= OnProps;
            ses.PlaybackInfoChanged -= OnPlayback;
            ses.TimelinePropertiesChanged -= OnTimeline;
        }
        ses = mgr.GetCurrentSession();
        if (ses == null)
        {
            Title = Artist = ""; Playing = false; Art = null; Lyrics = new();
            Changed?.Invoke();
            return;
        }
        ses.MediaPropertiesChanged += OnProps;
        ses.PlaybackInfoChanged += OnPlayback;
        ses.TimelinePropertiesChanged += OnTimeline;
        _ = RefreshProps();
    }

    void OnProps(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs a) => _ = RefreshProps();
    void OnPlayback(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs a) { ReadPlayback(); ReadTimeline(); Changed?.Invoke(); }
    void OnTimeline(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs a) { ReadTimeline(); }

    void ReadPlayback()
    {
        try
        {
            Playing = ses?.GetPlaybackInfo()?.PlaybackStatus ==
                      GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch { }
    }

    void ReadTimeline()
    {
        try
        {
            var t = ses.GetTimelineProperties();
            tlPos = t.Position; tlEnd = t.EndTime; tlStamp = t.LastUpdatedTime;
            if (Math.Abs((DateTimeOffset.UtcNow - tlStamp).TotalHours) > 12) tlStamp = DateTimeOffset.UtcNow;
        }
        catch { }
    }

    async Task RefreshProps()
    {
        var s = ses;
        if (s == null) return;
        try
        {
            var p = await s.TryGetMediaPropertiesAsync();
            string title = p.Title ?? "";
            string artist = (p.Artist ?? "").Replace(" - Topic", "");
            if (artist.Length == 0) artist = p.AlbumArtist ?? "";
            bool isNew = title != Title || artist != Artist;

            Title = title; Artist = artist;
            ReadPlayback(); ReadTimeline();
            if (isNew) { Lyrics = new(); LyricsLoading = title.Length > 0; LyricOffset = 0; }
            Art = p.Thumbnail != null ? await LoadArt(p.Thumbnail) : null;
            ArtColor = Art != null ? Dominant(Art) : null;
            Changed?.Invoke();
            if (isNew && title.Length > 0) _ = LoadLyrics(title, artist);
        }
        catch { }
    }

    static async Task<BitmapImage> LoadArt(Windows.Storage.Streams.IRandomAccessStreamReference r)
    {
        try
        {
            using var rs = await r.OpenReadAsync();
            using var s = rs.AsStreamForRead();
            var ms = new MemoryStream();
            await s.CopyToAsync(ms);
            ms.Position = 0;
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.DecodePixelWidth = 200;
            bi.StreamSource = ms;
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    /// <summary>Vivid average colour of the album art (null for grey art, so the user's accent is kept).</summary>
    static Color? Dominant(BitmapSource b)
    {
        try
        {
            var f = new FormatConvertedBitmap(b, PixelFormats.Bgra32, null, 0);
            int w = f.PixelWidth, h = f.PixelHeight, stride = w * 4;
            var px = new byte[stride * h];
            f.CopyPixels(px, stride, 0);
            double r = 0, g = 0, bl = 0, n = 0;
            for (int y = 0; y < h; y += 4)
                for (int x = 0; x < w; x += 4)
                {
                    int i = y * stride + x * 4;
                    double B = px[i], G = px[i + 1], R = px[i + 2];
                    double mx = Math.Max(R, Math.Max(G, B)), mn = Math.Min(R, Math.Min(G, B));
                    double sat = mx == 0 ? 0 : (mx - mn) / mx;
                    double wt = 0.1 + sat * sat * 4;           // favour colourful pixels
                    r += R * wt; g += G * wt; bl += B * wt; n += wt;
                }
            if (n == 0) return null;
            r /= n; g /= n; bl /= n;
            double m = Math.Max(r, Math.Max(g, bl)), lo = Math.Min(r, Math.Min(g, bl));
            if (m < 1 || (m - lo) / m < 0.15) return null;
            double k = 235 / m;                                // brighten so it reads on black
            return Color.FromRgb((byte)Math.Min(255, r * k), (byte)Math.Min(255, g * k), (byte)Math.Min(255, bl * k));
        }
        catch { return null; }
    }

    // ---------- lyrics (LRCLIB, free, timestamped) ----------
    static readonly Regex Stamp = new(@"\[(\d+):(\d+(?:\.\d+)?)\]");

    async Task LoadLyrics(string title, string artist)
    {
        int my = ++gen;
        try
        {
            string clean = Regex.Replace(title, @"\s*[\(\[].*?[\)\]]", "").Trim();
            string url = "https://lrclib.net/api/search?track_name=" + Uri.EscapeDataString(clean) +
                         (artist.Length > 0 ? "&artist_name=" + Uri.EscapeDataString(artist) : "");
            using var doc = JsonDocument.Parse(await http.GetStringAsync(url));

            double dur = tlEnd.TotalSeconds, bestD = double.MaxValue;
            string best = null;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (!e.TryGetProperty("syncedLyrics", out var sl) || sl.ValueKind != JsonValueKind.String) continue;
                double d = e.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number
                    ? Math.Abs(du.GetDouble() - dur) : 5;
                if (d < bestD) { bestD = d; best = sl.GetString(); }
            }
            if (my == gen) Lyrics = Parse(best);
        }
        catch { }
        finally
        {
            if (my == gen) { LyricsLoading = false; Changed?.Invoke(); }
        }
    }

    static List<(TimeSpan T, string Line)> Parse(string lrc)
    {
        var list = new List<(TimeSpan T, string Line)>();
        if (string.IsNullOrEmpty(lrc)) return list;
        foreach (var raw in lrc.Split('\n'))
        {
            var ms = Stamp.Matches(raw);
            if (ms.Count == 0) continue;
            string text = Stamp.Replace(raw, "").Trim();
            foreach (Match m in ms)
                list.Add((TimeSpan.FromSeconds(int.Parse(m.Groups[1].Value) * 60 +
                          double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)), text));
        }
        list.Sort((a, b) => a.T.CompareTo(b.T));
        return list;
    }

    /// <summary>Lyric line at the given playback position (off = -1 previous, +1 next). Null if none.</summary>
    public string Line(TimeSpan p, int off = 0)
    {
        var l = Lyrics;
        p += TimeSpan.FromSeconds(LyricOffset);
        int i = -1;
        for (int k = 0; k < l.Count; k++) { if (l[k].T <= p) i = k; else break; }
        int idx = i + off;
        return idx >= 0 && idx < l.Count ? l[idx].Line : null;
    }

    // ---------- controls ----------
    public void PlayPause() => ses?.TryTogglePlayPauseAsync();
    public void Next() => ses?.TrySkipNextAsync();
    public void Prev() => ses?.TrySkipPreviousAsync();
    public void Seek(double ratio)
    {
        if (ses == null || tlEnd <= TimeSpan.Zero) return;
        ratio = Math.Clamp(ratio, 0, 1);
        tlPos = TimeSpan.FromTicks((long)(tlEnd.Ticks * ratio)); tlStamp = DateTimeOffset.UtcNow;
        ses.TryChangePlaybackPositionAsync(tlPos.Ticks);
    }
}
