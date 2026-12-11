using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DynamicIsland;

public partial class MainWindow : Window
{
    // Liquid = thin line / drip that follows the mouse (sketch stages 1-4)
    // Pill   = small floating island (stage 5; also the persistent lyrics / timer pill)
    // Panel  = expanded island with tabs
    enum Mode { Liquid, Pill, Panel }
    Mode mode = Mode.Liquid;

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    readonly Settings S = Settings.Load();
    readonly MediaService media = new();
    readonly SysMon sys = new();
    readonly WeatherService weather = new();
    readonly ObservableCollection<ClipItem> clips = new();

    readonly Spring sD = new(2.5), sTw = new(40), sBw = new(40), sOx = new(0), sLiq = new(1),
                    sW = new(16), sH = new(10), sTop = new(1), sR = new(5), sShow = new(0), sPanel = new(0);
    readonly Spring[] all;

    readonly DispatcherTimer anim = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
    readonly DispatcherTimer slow = new() { Interval = TimeSpan.FromMilliseconds(100) };
    readonly Stopwatch sw = new();
    readonly UIElement[] views;
    readonly RadioButton[] tabs;
    Gauge gCpu, gRam, gGpu, gDisk, gBat;

    IntPtr hwnd;
    Matrix toDip = Matrix.Identity;
    long last = Stopwatch.GetTimestamp();
    bool loading = true, dirty, forceDraw = true, brLoading, brightKnown, hiddenFs, acKnown, lastAc, lowWarned;
    int tick, tabIndex, calKey = -1, pendingBright = -1, sentBright = -1;
    string alertText = "", shownText = "";
    DateTime alertUntil, lastCollapse, outsideSince = DateTime.MaxValue;
    DateTime? timerEnd;
    double pillW = 110;

    static readonly string[] Accents = { "#7C5CFF", "#0A84FF", "#30D158", "#FF9F0A", "#FF453A", "#FF375F", "#FFFFFF" };
    static readonly string[] Islands = { "#000000", "#0B1020", "#1A1025", "#101A14", "#2A0F14", "#1C1C1E" };

    // keyframes of the liquid shape by "how close is the mouse" (0 far .. 1 touching)
    static readonly double[] KP = { 0, .15, .4, .7, .9, 1 };
    static readonly double[] KD = { 2.5, 8, 26, 44, 50, 50 };    // drip depth
    static readonly double[] KTw = { 40, 70, 62, 46, 40, 40 };   // width where it attaches to the screen edge
    static readonly double[] KBw = { 40, 36, 28, 16, 12, 12 };   // width of the drop itself

    bool Persistent => (media.Playing && media.HasTrack) || timerEnd != null || sw.IsRunning;

    public MainWindow()
    {
        InitializeComponent();
        all = new[] { sD, sTw, sBw, sOx, sLiq, sW, sH, sTop, sR, sShow, sPanel };
        views = new UIElement[] { V0, V1, V2, V3, V4, V5 };
        tabs = new[] { TabHome, TabMusic, TabTime, TabTools, TabSystem, TabSettings };

        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = 0;

        AlertList.ItemsSource = S.Alerts;
        ClipList.ItemsSource = clips;
        NotesBox.Text = S.Notes;

        gCpu = new Gauge("CPU", "#0A84FF"); gRam = new Gauge("Memory", "#64D2FF"); gGpu = new Gauge("GPU", "#FF9F0A");
        gDisk = new Gauge("Disk", "#BF5AF2"); gBat = new Gauge("Battery", "#30D158");
        foreach (var g in new[] { gCpu, gRam, gGpu, gDisk, gBat }) GaugeHost.Children.Add(g.Root);

        foreach (var h in Accents) Swatches.Children.Add(MakeSwatch(h, true));
        foreach (var h in Islands) IslandSwatches.Children.Add(MakeSwatch(h, false));

        SlScale.Value = S.Scale; SlOpacity.Value = S.Opacity; SlRadius.Value = S.Radius; SlGap.Value = S.TopGap;
        CkLyrics.IsChecked = S.LyricsCompact; CkLiquid.IsChecked = S.Liquid; CkAdapt.IsChecked = S.Adaptive;
        Ck24.IsChecked = S.Clock24; CkSec.IsChecked = S.Seconds; CkAuto.IsChecked = S.AutoCollapse;
        CkStart.IsChecked = S.StartWithWindows; CkFs.IsChecked = S.HideFullscreen; CkClip.IsChecked = S.ClipHistory;
        TxtCity.Text = S.City;
        loading = false;
        Apply();

        media.Changed += () => Dispatcher.BeginInvoke(new Action(OnMediaChanged));
        _ = media.StartAsync();
        _ = RefreshWeather();

        anim.Tick += Tick;
        slow.Tick += Slow;
        anim.Start();
        slow.Start();

        Closing += (_, _) =>
        {
            S.Save(); sys.Dispose();
            if (hwnd != IntPtr.Zero) { Native.UnregisterHotKey(hwnd, 1); Native.RemoveClipboardFormatListener(hwnd); }
        };
    }

    // ------------------------------------------------------------------ window plumbing
    void Win_SourceInitialized(object s, EventArgs e)
    {
        var src = (HwndSource)PresentationSource.FromVisual(this);
        toDip = src.CompositionTarget.TransformFromDevice;
        hwnd = src.Handle;
        NoActivate(true);
        src.AddHook(WndProc);
        Native.RegisterHotKey(hwnd, 1, 0x4003, 0x49);      // Ctrl+Alt+I (no auto-repeat)
        Native.AddClipboardFormatListener(hwnd);
    }

    IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == 0x0312 && w.ToInt32() == 1) { ToggleIsland(); handled = true; }   // WM_HOTKEY
        else if (msg == 0x031D) OnClipboard();                                       // WM_CLIPBOARDUPDATE
        return IntPtr.Zero;
    }

    // While collapsed the island never steals focus; while expanded it must (for typing)
    void NoActivate(bool on)
    {
        int ex = Native.GetWindowLong(hwnd, -20) | 0x80;        // WS_EX_TOOLWINDOW: hide from Alt+Tab
        ex = on ? ex | 0x08000000 : ex & ~0x08000000;           // WS_EX_NOACTIVATE
        Native.SetWindowLong(hwnd, -20, ex);
    }

    void Win_KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Escape) Collapse(); }
    void Win_Deactivated(object s, EventArgs e) { if (mode == Mode.Panel) Collapse(); }

    void Body_Click(object s, MouseButtonEventArgs e)
    {
        if (mode == Mode.Pill && (DateTime.Now - lastCollapse).TotalMilliseconds > 300) { Expand(); e.Handled = true; }
    }

    void Body_MouseDown(object s, MouseButtonEventArgs e)
    {
        if (mode == Mode.Pill && e.ChangedButton == MouseButton.Middle) { media.PlayPause(); e.Handled = true; }
    }

    void Body_Wheel(object s, MouseWheelEventArgs e)
    {
        if (mode != Mode.Pill) return;
        Native.Key(e.Delta > 0 ? (byte)0xAF : (byte)0xAE);       // volume up / down
        e.Handled = true;
    }

    void ToggleIsland()
    {
        if (mode == Mode.Panel) { Collapse(); return; }
        if (mode == Mode.Liquid) EnterPill();
        Expand();
    }

    void Expand()
    {
        mode = Mode.Panel;
        NoActivate(false);
        Activate();
        int t = media.Playing && media.HasTrack ? 1 : tabIndex;   // music playing -> open on Music
        tabs[t].IsChecked = true;
        ShowTab(t);
        outsideSince = DateTime.MaxValue;
    }

    void Collapse()
    {
        if (mode != Mode.Panel) return;
        mode = Mode.Pill;
        NoActivate(true);
        lastCollapse = DateTime.Now;
        Keyboard.ClearFocus();
    }

    void OpenSettings(object s, RoutedEventArgs e) { if (mode != Mode.Panel) Expand(); tabs[5].IsChecked = true; }
    void Quit(object s, RoutedEventArgs e) => Application.Current.Shutdown();

    // ------------------------------------------------------------------ animation loop
    void EnterPill()
    {
        if (mode == Mode.Liquid)
        {   // the drop "falls" out of the drip tip
            sW.V = Math.Max(10, sBw.V * 2); sH.V = 8; sTop.V = sD.V * 0.6; sR.V = 4;
        }
        mode = Mode.Pill;
    }

    bool Inside(Point c, double pad)
    {
        double k = S.Scale, cx = SystemParameters.PrimaryScreenWidth / 2;
        double half = sW.T * k / 2 + pad;
        return Math.Abs(c.X - cx) < half && c.Y < (sTop.T + sH.T) * k + pad;
    }

    static double Lerp(double p, double[] k)
    {
        for (int i = 1; i < KP.Length; i++)
            if (p <= KP[i]) return k[i - 1] + (k[i] - k[i - 1]) * (p - KP[i - 1]) / (KP[i] - KP[i - 1]);
        return k[^1];
    }

    void Tick(object s, EventArgs e)
    {
        long t = Stopwatch.GetTimestamp();
        double dt = Math.Min(0.05, (t - last) / (double)Stopwatch.Frequency);
        last = t;

        Native.GetCursorPos(out var p);
        var c = toDip.Transform(new Point(p.X, p.Y));
        double cx = SystemParameters.PrimaryScreenWidth / 2;
        double dist = Math.Sqrt((c.X - cx) * (c.X - cx) + c.Y * c.Y);
        bool rest = Persistent, alert = DateTime.Now < alertUntil;

        // ---- state transitions
        switch (mode)
        {
            case Mode.Liquid:
                if (dist < 45 || rest || alert) EnterPill();
                break;
            case Mode.Pill:
                if (!rest && !alert && !Inside(c, 45)) mode = Mode.Liquid;
                break;
            case Mode.Panel:
                if (S.AutoCollapse && !Body.IsKeyboardFocusWithin && !Inside(c, 60))
                {
                    if (outsideSince == DateTime.MaxValue) outsideSince = DateTime.Now;
                    else if ((DateTime.Now - outsideSince).TotalSeconds > 1.2) Collapse();
                }
                else outsideSince = DateTime.MaxValue;
                break;
        }

        // ---- spring targets for the current state
        switch (mode)
        {
            case Mode.Liquid:
                double pr = S.Liquid ? Math.Clamp(1 - dist / S.Radius, 0, 1) : 0;
                sD.T = Lerp(pr, KD); sTw.T = Lerp(pr, KTw); sBw.T = Lerp(pr, KBw);
                sOx.T = Math.Clamp((c.X - cx) * 0.3, -24, 24) * pr;
                sLiq.T = S.Liquid ? 1 : 0; sShow.T = 0; sPanel.T = 0;
                sW.T = 16; sH.T = 10; sTop.T = sD.T * 0.5; sR.T = 5;
                break;
            case Mode.Pill:
                sLiq.T = 0; sShow.T = 1; sPanel.T = 0;
                sW.T = pillW; sH.T = 34; sTop.T = S.TopGap; sR.T = 17;
                break;
            case Mode.Panel:
                sLiq.T = 0; sShow.T = 1; sPanel.T = 1;
                sW.T = 560; sH.T = 380; sTop.T = S.TopGap; sR.T = 32;
                break;
        }

        bool moving = false;
        foreach (var sp in all) { sp.Step(dt); moving |= !sp.Settled; }
        if (moving || forceDraw) { Render(); forceDraw = false; }

        // idle = very low CPU: poll slowly while nothing is moving
        double iv = moving ? 16 : 40;
        if (anim.Interval.TotalMilliseconds != iv) anim.Interval = TimeSpan.FromMilliseconds(iv);
    }

    void Render()
    {
        double cx = Root.Width / 2, D = Math.Max(0.6, sD.V), tw = Math.Max(2, sTw.V), bw = Math.Max(1, sBw.V), ox = sOx.V;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            double k = D * 0.55, r = D * 0.45;
            ctx.BeginFigure(new Point(cx - tw, 0), true, true);
            ctx.BezierTo(new Point(cx - tw * .4, 0), new Point(cx + ox - bw, D * .15), new Point(cx + ox - bw, k), true, false);
            ctx.BezierTo(new Point(cx + ox - bw, k + r * .55), new Point(cx + ox - bw * .55, D), new Point(cx + ox, D), true, false);
            ctx.BezierTo(new Point(cx + ox + bw * .55, D), new Point(cx + ox + bw, k + r * .55), new Point(cx + ox + bw, k), true, false);
            ctx.BezierTo(new Point(cx + ox + bw, D * .15), new Point(cx + tw * .4, 0), new Point(cx + tw, 0), true, false);
        }
        g.Freeze();
        Liquid.Data = g;
        Liquid.Opacity = Math.Clamp(sLiq.V, 0, 1);

        double show = Math.Clamp(sShow.V, 0, 1);
        Body.Opacity = show;
        Body.Visibility = show > 0.01 ? Visibility.Visible : Visibility.Collapsed;
        Body.IsHitTestVisible = mode != Mode.Liquid;
        double w = Math.Max(2, sW.V), h = Math.Max(2, sH.V);
        Body.Width = w; Body.Height = h;
        Body.CornerRadius = new CornerRadius(Math.Max(0, Math.Min(sR.V, Math.Min(w, h) / 2)));
        Canvas.SetLeft(Body, (Root.Width - w) / 2);
        Canvas.SetTop(Body, sTop.V);

        double pn = Math.Clamp(sPanel.V, 0, 1);
        CompactView.Opacity = Math.Clamp(1 - pn * 2, 0, 1);
        PanelView.Opacity = Math.Clamp(pn * 2 - 1, 0, 1);
        PanelView.Visibility = PanelView.Opacity > 0.01 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ 10x per second
    void Slow(object s, EventArgs e)
    {
        tick++;
        var now = DateTime.Now;

        double L = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        if (Math.Abs(Left - L) > 1) Left = L;
        if (Top != 0) Top = 0;

        UpdateCompact(now);

        if (pendingBright >= 0 && pendingBright != sentBright)
        {
            int v = pendingBright; sentBright = v;
            Task.Run(() => ScreenBrightness.Set(v));
        }
        if (tick % 10 == 0) { CheckAlerts(now); if (dirty) { S.Save(); dirty = false; } }
        if (tick % 20 == 0) CheckPower();
        if (tick % 10 == 5 && S.HideFullscreen) CheckFullscreen();
        if (tick % 18000 == 0) _ = RefreshWeather();          // every 30 minutes
        if (mode == Mode.Panel) UpdatePanel(now);

        if (CBars.Visibility == Visibility.Visible)
        {
            double t = tick * 0.35;
            Bar1.Height = 4 + 9 * Math.Abs(Math.Sin(t));
            Bar2.Height = 4 + 9 * Math.Abs(Math.Sin(t * 1.3 + 1));
            Bar3.Height = 4 + 9 * Math.Abs(Math.Sin(t * 0.8 + 2));
        }
    }

    void CheckFullscreen()
    {
        bool fs = Native.SHQueryUserNotificationState(out int st) == 0 && (st == 2 || st == 3 || st == 4);
        if (fs == hiddenFs) return;
        hiddenFs = fs;
        Root.Visibility = fs ? Visibility.Collapsed : Visibility.Visible;
    }

    void CheckPower()
    {
        if (!Native.GetSystemPowerStatus(out var pw)) return;
        bool ac = pw.Ac == 1;
        if (acKnown && ac != lastAc) Notify(ac ? "⚡ Charging" + (pw.Percent != 255 ? " " + pw.Percent + "%" : "") : "Unplugged", false);
        acKnown = true; lastAc = ac;
        if (!ac && pw.Percent != 255 && pw.Percent <= 15 && !lowWarned) { lowWarned = true; Notify("Battery low " + pw.Percent + "%", true); }
        if (ac || pw.Percent > 20) lowWarned = false;
    }

    // ------------------------------------------------------------------ the pill
    string TimeString(DateTime n)
    {
        string f = S.Clock24 ? (S.Seconds ? "HH:mm:ss" : "HH:mm") : (S.Seconds ? "h:mm:ss tt" : "h:mm tt");
        return n.ToString(f, Inv);
    }

    double Measure(string t) => new FormattedText(t, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
        new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
        13, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip).Width;

    void AnimateText()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        CTextT.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        CText.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)));
    }

    // What the pill shows: alert > lyrics / track (music) > running timer / stopwatch > clock
    void UpdateCompact(DateTime now)
    {
        bool alert = now < alertUntil;
        bool music = media.Playing && media.HasTrack && !alert;
        bool live = !alert && !music && (timerEnd != null || sw.IsRunning);
        string txt;

        if (alert) txt = alertText;
        else if (music)
        {
            string line = media.Line(media.Position);
            if (S.LyricsCompact && line != null) txt = line.Length > 0 ? line : "♪";
            else txt = media.Artist.Length > 0 ? media.Title + " — " + media.Artist : media.Title;
        }
        else if (live)
        {
            if (timerEnd != null)
            {
                var left = timerEnd.Value - now;
                txt = "⏳ " + Fmt(left < TimeSpan.Zero ? TimeSpan.Zero : left, false);
            }
            else txt = "⏱ " + Fmt(sw.Elapsed, false);
        }
        else txt = TimeString(now);

        CArt.Visibility = CBars.Visibility = music ? Visibility.Visible : Visibility.Collapsed;

        if (txt != shownText)
        {
            shownText = txt;
            CText.Text = txt;
            if (music || alert) AnimateText();
            double basis = live ? Measure("⏳ 88:88") : Measure(txt);
            pillW = Math.Clamp(basis + (music ? 100 : 44), 110, 460);
        }
    }

    void Notify(string t, bool sound)
    {
        alertText = t;
        alertUntil = DateTime.Now.AddSeconds(sound ? 8 : 4);
        shownText = "";
        if (sound) SystemSounds.Exclamation.Play();
    }

    void Ring(string t) => Notify("⏰ " + t, true);

    // ------------------------------------------------------------------ panel tabs
    void Tab_Checked(object s, RoutedEventArgs e)
    {
        if (views == null) return;
        ShowTab(int.Parse((string)((RadioButton)s).Tag));
    }

    void ShowTab(int i)
    {
        tabIndex = i;
        for (int k = 0; k < views.Length; k++) views[k].Visibility = k == i ? Visibility.Visible : Visibility.Collapsed;
        views[i].BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        UpdatePanel(DateTime.Now);
        if (i == 3) LoadBrightness();
        if (i == 4) UpdateSystem();
    }

    static string Fmt(TimeSpan t, bool cs) =>
        $"{(int)t.TotalMinutes:00}:{t.Seconds:00}" + (cs ? $".{t.Milliseconds / 10:00}" : "");

    static string Fmt2(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    void UpdatePanel(DateTime now)
    {
        switch (tabIndex)
        {
            case 0:
                BigTime.Text = now.ToString(S.Clock24 ? "HH:mm" : "h:mm", Inv);
                BigSub.Text = now.ToString(":ss", Inv) + (S.Clock24 ? "" : " " + now.ToString("tt", Inv));
                BigDate.Text = now.ToString("dddd, d MMMM", Inv);
                var nx = S.Alerts.OrderBy(a => a.At).FirstOrDefault();
                NextAlarm.Text = nx == null ? "" : "Next · " + nx.Display;
                int key = now.Year * 400 + now.DayOfYear;
                if (key != calKey) BuildCalendar(now);
                break;
            case 1: UpdateMusicPanel(); break;
            case 2:
                SwText.Text = Fmt(sw.Elapsed, true);
                if (timerEnd != null)
                {
                    var left = timerEnd.Value - now;
                    TimerText.Text = Fmt(left < TimeSpan.Zero ? TimeSpan.Zero : left, false);
                }
                break;
            case 4: if (tick % 10 == 0) UpdateSystem(); break;
        }
    }

    // ------------------------------------------------------------------ home: calendar + weather
    void BuildCalendar(DateTime n)
    {
        calKey = n.Year * 400 + n.DayOfYear;
        CalTitle.Text = n.ToString("MMMM yyyy", Inv);
        CalGrid.Children.Clear();
        foreach (var d in new[] { "S", "M", "T", "W", "T", "F", "S" })
            CalGrid.Children.Add(new TextBlock { Text = d, Opacity = 0.45, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });

        var first = new DateTime(n.Year, n.Month, 1);
        for (int i = 0; i < (int)first.DayOfWeek; i++) CalGrid.Children.Add(new Border());
        for (int d = 1; d <= DateTime.DaysInMonth(n.Year, n.Month); d++)
        {
            var tb = new TextBlock { Text = d.ToString(), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var cell = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Child = tb, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            if (d == n.Day) { cell.SetResourceReference(Border.BackgroundProperty, "AccentBrush"); tb.FontWeight = FontWeights.SemiBold; }
            CalGrid.Children.Add(cell);
        }
    }

    async Task RefreshWeather()
    {
        await weather.RefreshAsync(S.City);
        if (!weather.Ok) { WTemp.Text = "--"; WDesc.Text = "Weather unavailable"; WHiLo.Text = ""; WIcon.Text = ""; WCity.Text = ""; return; }
        WTemp.Text = $"{weather.Temp:0}°";
        WDesc.Text = weather.Desc;
        WHiLo.Text = $"H {weather.Hi:0}°   L {weather.Lo:0}°";
        WIcon.Text = weather.Icon;
        WCity.Text = weather.City;
    }

    void CityChanged(object s, RoutedEventArgs e)
    {
        if (loading) return;
        var c = TxtCity.Text.Trim();
        if (c.Length > 0 && c != S.City) { S.City = c; dirty = true; _ = RefreshWeather(); }
    }

    // ------------------------------------------------------------------ alarms, reminders, timers
    void CheckAlerts(DateTime now)
    {
        foreach (var a in S.Alerts.Where(x => x.At <= now).ToList())
        {
            Ring(a.Label);
            if (a.Daily) { while (a.At <= now) a.At = a.At.AddDays(1); }
            else S.Alerts.Remove(a);
            dirty = true;
        }
        if (timerEnd != null && now >= timerEnd) { timerEnd = null; Ring("Timer finished"); TimerText.Text = "00:00"; }
    }

    void AddAlarm(object s, RoutedEventArgs e)
    {
        if (!DateTime.TryParse(AlTime.Text, Inv, DateTimeStyles.None, out var t)) { AlTime.Text = "07:00"; return; }
        var at = DateTime.Today.Add(t.TimeOfDay);
        if (at <= DateTime.Now) at = at.AddDays(1);
        S.Alerts.Add(new AlertItem { Label = string.IsNullOrWhiteSpace(AlLabel.Text) ? "Alarm" : AlLabel.Text.Trim(), At = at, Daily = true });
        dirty = true;
    }

    void AddReminder(object s, RoutedEventArgs e)
    {
        if (!int.TryParse(RemMin.Text, out var m) || m <= 0) return;
        S.Alerts.Add(new AlertItem { Label = string.IsNullOrWhiteSpace(AlLabel.Text) ? "Reminder" : AlLabel.Text.Trim(), At = DateTime.Now.AddMinutes(m) });
        dirty = true;
    }

    void DelAlert(object s, RoutedEventArgs e)
    {
        if (((FrameworkElement)s).Tag is AlertItem a) { S.Alerts.Remove(a); dirty = true; }
    }

    void SwToggle(object s, RoutedEventArgs e)
    {
        if (sw.IsRunning) { sw.Stop(); SwBtn.Content = "Start"; } else { sw.Start(); SwBtn.Content = "Pause"; }
    }

    void SwReset(object s, RoutedEventArgs e) { sw.Reset(); SwBtn.Content = "Start"; SwText.Text = "00:00.00"; }

    void StartTimer(double minutes) { if (minutes > 0) timerEnd = DateTime.Now.AddMinutes(minutes); }

    void Preset_Click(object s, RoutedEventArgs e)
    {
        if (double.TryParse((string)((FrameworkElement)s).Tag, NumberStyles.Float, Inv, out var m)) StartTimer(m);
    }

    void TimerStart(object s, RoutedEventArgs e)
    {
        if (double.TryParse(TimerMin.Text, NumberStyles.Float, Inv, out var m)) StartTimer(m);
    }

    void TimerStop(object s, RoutedEventArgs e) { timerEnd = null; TimerText.Text = "00:00"; }

    // ------------------------------------------------------------------ music
    void OnMediaChanged()
    {
        if (media.Art != null)
        {
            var br = new ImageBrush(media.Art) { Stretch = Stretch.UniformToFill };
            CArt.Background = br; MArt.Background = br;
        }
        else
        {
            CArt.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            MArt.Background = new SolidColorBrush(Color.FromArgb(34, 255, 255, 255));
        }
        ApplyAccent();
        shownText = "";
        UpdateCompact(DateTime.Now);
        if (mode == Mode.Panel && tabIndex == 1) UpdateMusicPanel();
    }

    void UpdateMusicPanel()
    {
        var pos = media.Position; var dur = media.Duration;
        MTitle.Text = media.HasTrack ? media.Title : "Nothing playing";
        MArtist.Text = media.Artist;
        MBar.Value = dur.TotalSeconds > 0 ? Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0, 1) : 0;
        MTime.Text = media.HasTrack ? Fmt2(pos) + " / " + Fmt2(dur) : "";
        PlayBtn.Content = media.Playing ? "\uE103" : "\uE102";
        OffTxt.Text = media.LyricOffset == 0 ? "sync" : media.LyricOffset.ToString("+0.0;-0.0", Inv) + "s";

        string cur = media.Line(pos);
        if (cur == null) cur = media.LyricsLoading ? "Loading lyrics…" : (media.HasTrack ? "No synced lyrics found" : "");
        else if (cur.Length == 0) cur = "♪";
        LCur.Text = cur;
        LPrev.Text = media.Line(pos, -1) ?? "";
        LNext.Text = media.Line(pos, 1) ?? "";
    }

    void Prev(object s, RoutedEventArgs e) => media.Prev();
    void PlayPause(object s, RoutedEventArgs e) => media.PlayPause();
    void Next(object s, RoutedEventArgs e) => media.Next();
    void LyricLater(object s, RoutedEventArgs e) { media.LyricOffset -= 0.5; }
    void LyricEarlier(object s, RoutedEventArgs e) { media.LyricOffset += 0.5; }

    void MBar_Down(object s, MouseButtonEventArgs e)
    {
        var el = (FrameworkElement)s;
        media.Seek(e.GetPosition(el).X / el.ActualWidth);
    }

    // ------------------------------------------------------------------ tools
    void Launch(object s, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo((string)((FrameworkElement)s).Tag) { UseShellExecute = true });
            Collapse();
        }
        catch { }
    }

    void VolUp(object s, RoutedEventArgs e) => Native.Key(0xAF);
    void VolDown(object s, RoutedEventArgs e) => Native.Key(0xAE);
    void VolMute(object s, RoutedEventArgs e) => Native.Key(0xAD);

    async void LoadBrightness()
    {
        if (brightKnown) return;
        brightKnown = true;
        int v = await Task.Run(ScreenBrightness.Get);
        if (v < 0) { BrSlider.IsEnabled = false; BrNote.Text = "Not available on this display"; return; }
        brLoading = true; BrSlider.Value = v; sentBright = v; brLoading = false;
    }

    void BrChanged(object s, RoutedEventArgs e)
    {
        if (loading || brLoading) return;
        pendingBright = (int)BrSlider.Value;
    }

    void OnClipboard()
    {
        if (!S.ClipHistory) return;
        try
        {
            if (!Clipboard.ContainsText()) return;
            var t = Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(t) || t.Length > 2000) return;
            var same = clips.FirstOrDefault(x => x.Text == t);
            if (same != null) clips.Remove(same);
            clips.Insert(0, new ClipItem { Text = t });
            while (clips.Count > 12) clips.RemoveAt(clips.Count - 1);
        }
        catch { }
    }

    void ClipClick(object s, RoutedEventArgs e)
    {
        if (((FrameworkElement)s).Tag is ClipItem c) { try { Clipboard.SetText(c.Text); } catch { } }
    }

    void ClipClear(object s, RoutedEventArgs e) => clips.Clear();

    void NotesChanged(object s, TextChangedEventArgs e)
    {
        if (loading) return;
        S.Notes = NotesBox.Text; dirty = true;
    }

    // ------------------------------------------------------------------ system monitor
    static string Speed(double b) => b >= 1048576 ? $"{b / 1048576:0.0} MB/s" : $"{b / 1024:0} KB/s";

    void UpdateSystem()
    {
        sys.Update();
        gCpu.Set(sys.Cpu, $"{sys.Cpu:0}%");
        gRam.Set(sys.Ram, $"{sys.Ram:0}%");
        gGpu.Set(Math.Max(0, sys.GpuLoad), sys.GpuLoad < 0 ? "n/a" : $"{sys.GpuLoad:0}%");
        try
        {
            var d = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory));
            double u = (d.TotalSize - d.AvailableFreeSpace) * 100.0 / d.TotalSize;
            gDisk.Set(u, $"{u:0}%");
        }
        catch { }
        gBat.Set(Math.Max(0, sys.Battery), sys.Battery < 0 ? "AC" : $"{sys.Battery}%");

        NetTxt.Text = $"{sys.NetName}     ↓ {Speed(sys.Down)}     ↑ {Speed(sys.Up)}";
        var up = TimeSpan.FromMilliseconds(Environment.TickCount64);
        InfoTxt.Text = $"Memory {sys.RamUsed:0.0} of {sys.RamTotal:0.0} GB" +
                       (sys.GpuTemp > 0 ? $"   ·   GPU {sys.GpuTemp:0}°C" : "") +
                       $"   ·   Up {(int)up.TotalHours}h {up.Minutes}m";
    }

    // ------------------------------------------------------------------ settings
    static SolidColorBrush Hex(string h) => (SolidColorBrush)new BrushConverter().ConvertFromString(h);

    Button MakeSwatch(string hex, bool accent)
    {
        var b = new Button
        {
            Width = 28, Height = 28, Padding = new Thickness(0), Margin = new Thickness(0, 0, 8, 6),
            Background = Hex(hex), BorderBrush = Hex("#66FFFFFF"), BorderThickness = new Thickness(1)
        };
        b.Click += (_, _) =>
        {
            if (accent) S.Accent = hex; else S.IslandColor = hex;
            Apply(); dirty = true;
        };
        return b;
    }

    void SettingChanged(object s, RoutedEventArgs e)
    {
        if (loading) return;
        S.Scale = SlScale.Value; S.Opacity = SlOpacity.Value; S.Radius = SlRadius.Value; S.TopGap = SlGap.Value;
        S.LyricsCompact = CkLyrics.IsChecked == true; S.Liquid = CkLiquid.IsChecked == true; S.Adaptive = CkAdapt.IsChecked == true;
        S.Clock24 = Ck24.IsChecked == true; S.Seconds = CkSec.IsChecked == true; S.AutoCollapse = CkAuto.IsChecked == true;
        S.HideFullscreen = CkFs.IsChecked == true; S.ClipHistory = CkClip.IsChecked == true;
        if (!S.HideFullscreen && hiddenFs) { hiddenFs = false; Root.Visibility = Visibility.Visible; }
        if (!S.ClipHistory) clips.Clear();
        bool st = CkStart.IsChecked == true;
        if (st != S.StartWithWindows) { S.StartWithWindows = st; SetAutostart(st); }
        shownText = "";
        Apply();
        dirty = true;
    }

    // Accent = the user's colour, or the album art's colour while music plays
    void ApplyAccent()
    {
        Color c = S.Adaptive && media.Playing && media.ArtColor != null ? media.ArtColor.Value : Hex(S.Accent).Color;
        Application.Current.Resources["AccentBrush"] = new SolidColorBrush(c);
    }

    void Apply()
    {
        RootScale.ScaleX = RootScale.ScaleY = S.Scale;
        Root.Opacity = S.Opacity;
        ApplyAccent();
        var island = Hex(S.IslandColor);
        Liquid.Fill = island;
        Body.Background = island;
        forceDraw = true;
    }

    static void SetAutostart(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (k == null) return;
            if (on) k.SetValue("DynamicIsland", "\"" + Environment.ProcessPath + "\"");
            else k.DeleteValue("DynamicIsland", false);
        }
        catch { }
    }
}
