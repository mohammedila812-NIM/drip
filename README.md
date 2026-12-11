# Dynamic Island for Windows (v2)

Apple-style liquid dynamic island at the top-centre of your screen (C# / WPF, .NET 8).

## Build (GitHub)
1. Create a GitHub repo and upload everything in this folder (keep the `.github` folder).
2. Actions tab -> "Build DynamicIsland" runs on every push (or press "Run workflow").
3. Download the **DynamicIsland-win-x64** artifact, unzip into a folder (e.g. `dist/`), and run `DynamicIsland.exe`.

## Use
- Move the mouse to the top-centre: line -> ripple -> drop -> thin drip -> pill with the clock.
- While music plays the pill stays and shows the current lyric line. A running timer/stopwatch also stays as a live pill.
- Click the pill (or press **Ctrl+Alt+I**) to expand. Esc or click elsewhere to close.
- Scroll on the pill = volume, middle-click = play/pause, right-click = Settings / Quit.
- Tabs: Home (clock, weather, calendar), Music, Time (alarms, reminders, stopwatch, timer),
  Tools (launcher, volume, brightness, clipboard history, notes), System (rings), Settings.
- Fully portable & isolated: settings are saved in `settings.json` next to `DynamicIsland.exe` (clipboard history is never saved).
