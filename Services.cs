using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;

namespace DynamicIsland;

static class Native
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int i, int v);

    [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMSTAT
    {
        public uint Len, Load;
        public ulong TotalPhys, AvailPhys, TotalPage, AvailPage, TotalVirt, AvailVirt, AvailExt;
    }
    [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MEMSTAT m);

    [StructLayout(LayoutKind.Sequential)]
    public struct POWER { public byte Ac, Flag, Percent, Saver; public uint Life, Full; }
    [DllImport("kernel32.dll")] public static extern bool GetSystemPowerStatus(out POWER p);

    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll")] public static extern bool AddClipboardFormatListener(IntPtr h);
    [DllImport("user32.dll")] public static extern bool RemoveClipboardFormatListener(IntPtr h);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("shell32.dll")] public static extern int SHQueryUserNotificationState(out int state);

    /// <summary>Press and release a key (0xAF vol up, 0xAE vol down, 0xAD mute).</summary>
    public static void Key(byte vk) { keybd_event(vk, 0, 0, UIntPtr.Zero); keybd_event(vk, 0, 2, UIntPtr.Zero); }
}

/// <summary>Damped spring: gives the island its slightly bouncy, liquid motion.</summary>
public class Spring
{
    public double V, T, Vel;
    public Spring(double v) { V = T = v; }
    public bool Settled => V == T && Vel == 0;

    public void Step(double dt)
    {
        Vel += (280 * (T - V) - 24 * Vel) * dt;
        V += Vel * dt;
        if (Math.Abs(T - V) < 0.02 && Math.Abs(Vel) < 0.1) { V = T; Vel = 0; }
    }
}

public class SysMon : IDisposable
{
    public double Cpu, Ram, RamUsed, RamTotal, GpuLoad = -1, GpuTemp = -1, Down, Up;
    public int Battery = -1;
    public bool Charging;
    public string NetName = "";

    Computer pc;
    bool gpuTried;
    long li, lk, lu, lastRx, lastTx;
    DateTime lastT;
    string lastId;
    NetworkInterface ni;
    int n;

    public void Update()
    {
        // CPU
        if (Native.GetSystemTimes(out var i, out var k, out var u))
        {
            long di = i - li, dt = (k - lk) + (u - lu);
            if (dt > 0 && li != 0) Cpu = Math.Clamp((dt - di) * 100.0 / dt, 0, 100);
            li = i; lk = k; lu = u;
        }

        // RAM
        var m = new Native.MEMSTAT { Len = (uint)Marshal.SizeOf<Native.MEMSTAT>() };
        if (Native.GlobalMemoryStatusEx(ref m))
        {
            RamTotal = m.TotalPhys / 1073741824.0;
            RamUsed = (m.TotalPhys - m.AvailPhys) / 1073741824.0;
            Ram = m.Load;
        }

        // Battery
        if (Native.GetSystemPowerStatus(out var p))
        {
            Battery = p.Percent == 255 ? -1 : p.Percent;
            Charging = p.Ac == 1;
        }

        ReadNet();
        ReadGpu();
    }

    void ReadNet()
    {
        try
        {
            if (ni == null || n++ % 10 == 0)
                ni = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(x =>
                    x.OperationalStatus == OperationalStatus.Up &&
                    x.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) &&
                    x.GetIPProperties().GatewayAddresses.Count > 0);

            if (ni == null) { NetName = "Offline"; Down = Up = 0; return; }

            var st = ni.GetIPv4Statistics();
            long rx = st.BytesReceived, tx = st.BytesSent;
            var now = DateTime.UtcNow;
            double s = (now - lastT).TotalSeconds;
            if (lastT != default && s > 0 && ni.Id == lastId)
            {
                Down = Math.Max(0, (rx - lastRx) / s);
                Up = Math.Max(0, (tx - lastTx) / s);
            }
            lastRx = rx; lastTx = tx; lastT = now; lastId = ni.Id;
            NetName = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? "Wi-Fi" : "Ethernet";
        }
        catch { }
    }

    void ReadGpu()
    {
        try
        {
            if (!gpuTried)
            {
                gpuTried = true;
                pc = new Computer { IsGpuEnabled = true };
                pc.Open();
            }
            if (pc == null) return;

            double load = -1, temp = -1;
            foreach (var hw in pc.Hardware)
            {
                if (hw.HardwareType is not (HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)) continue;
                hw.Update();
                foreach (var s in hw.Sensors)
                {
                    if (s.Value == null) continue;
                    if (s.SensorType == SensorType.Load && (s.Name == "GPU Core" || s.Name == "D3D 3D"))
                        load = Math.Max(load, s.Value.Value);
                    if (s.SensorType == SensorType.Temperature && s.Name == "GPU Core")
                        temp = s.Value.Value;
                }
            }
            GpuLoad = load; GpuTemp = temp;
        }
        catch { pc = null; }
    }

    public void Dispose() { try { pc?.Close(); } catch { } }
}
