using System.Windows;

namespace DynamicIsland;

public partial class App : Application
{
    static Mutex mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        mutex = new Mutex(true, "DynamicIsland.SingleInstance", out bool first);
        if (!first) { Shutdown(); return; }
        base.OnStartup(e);
    }
}
