// SPDX-License-Identifier: GPL-3.0-or-later
// Darkstar helper: entry point. Ohman's engine without its window, tray icon, updater, benchmark and overlay.
//   DarkstarHelper.exe               run (needs administrator rights)
//   DarkstarHelper.exe --take-over   run, and stop OMEN Gaming Hub's background programs; remembered
//   DarkstarHelper.exe --give-back   give the hub's background tasks back and stop
//   DarkstarHelper.exe --probe       write a report of what this laptop answers; changes nothing
//   DarkstarHelper.exe --exit        stop the running helper
// Exit codes: 0 fine, 3 unknown laptop, 5 no administrator rights, 6 the hub is still running.
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
[assembly: System.Reflection.AssemblyTitle("Darkstar helper")]
[assembly: System.Reflection.AssemblyDescription("Hardware helper for the Darkstar control panel. Based on Ohman.")]

namespace Ohman {
    public static partial class Program {
        public static bool JustUpdated;

        static bool Has(string[] args, string name) { return Array.Exists(args, delegate(string a) { return string.Equals(a, name, StringComparison.OrdinalIgnoreCase); }); }

        [STAThread]
        public static int Main(string[] args) {
#if TESTS
            return HelperTests.Run();
#else
            // Ohman's own names on purpose: the helper and Ohman itself can then never run side by side.
            const string Instance = AppName;
            if (Has(args, "--exit")) { try { EventWaitHandle.OpenExisting(Instance + "_Exit").Set(); } catch { } return 0; }
            bool elevated;
            using (var me = WindowsIdentity.GetCurrent()) elevated = new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
            if (!elevated) return 5;
            if (Has(args, "--probe")) return Probe();
            if (Has(args, "--give-back")) {
                try { EventWaitHandle.OpenExisting(Instance + "_Exit").Set(); } catch { }
                // The running helper writes its settings as it stops, so wait for it or it would undo this.
                using (var other = new Mutex(false, Instance + "_SingleInstance")) {
                    bool mine;
                    try { mine = other.WaitOne(20000); } catch (AbandonedMutexException) { mine = true; }
                    var s0 = Settings.Load(); s0.SuppressOgh = false; s0.Save();
                    Host.SetVendorTasks(false);
                    if (mine) other.ReleaseMutex();
                }
                return 0;
            }
            bool created;
            using (var mutex = new Mutex(true, Instance + "_SingleInstance", out created)) {
                if (!created) return 0;
                using (var exit = new EventWaitHandle(false, EventResetMode.AutoReset, Instance + "_Exit")) {
                    int rc = Run(Has(args, "--take-over"), exit);
                    GC.KeepAlive(mutex);
                    return rc;
                }
            }
#endif
        }

        /// <summary>What the panel's helper never does, whatever the settings file says, and the hub's numbers on a first start.</summary>
        public static void Prepare(Settings s) {
            s.UpdateOnLaunch = false;
            s.Hotkeys = false;
            s.Key = KeyAction.Off;
            s.KeyCommand = "";
            if (!s.FirstRun) return;
            s.SuppressOgh = false;
            s.Modes[2].TdpOffset = 0;
            s.Modes[Engine.Unleashed].TdpOffset = 95;       // the hub's 155 W shared budget over the plain 60
        }

        static bool HubRunning() {
            Process[] p = Process.GetProcessesByName("OmenCommandCenterBackground");
            foreach (Process x in p) x.Dispose();
            return p.Length > 0;
        }

        static int Run(bool takeOver, EventWaitHandle exit) {
            Log.Write("---- Darkstar helper start, on Ohman " + Version);
            AppDomain.CurrentDomain.UnhandledException += delegate(object o, UnhandledExceptionEventArgs e) { Log.Write("UNHANDLED: " + e.ExceptionObject); };
            var settings = Settings.Load();
            Prepare(settings);
            if (takeOver) settings.SuppressOgh = true;
            // Two programs setting the same fans and limits undo each other's work, so it is one or the other.
            if (!settings.SuppressOgh && HubRunning()) { Log.Write("OMEN Gaming Hub is running and was not taken over: stopping"); return 6; }
            settings.Save();

            Bios.ThirdFan = string.Equals(Platforms.ReadBoard(), "8E9A", StringComparison.OrdinalIgnoreCase);
            var engine = new Engine(new Bios(), settings);
            engine.Init();
            if (!engine.BiosOk || engine.ReadOnly) { Log.Write("this laptop is not one the helper may drive: stopping"); engine.Dispose(); return 3; }
            var clock = new GpuClock(false);
            var link = new Link(engine, clock, null);
            var sensors = new Sensors();
            sensors.CpuSource = delegate { return engine.Cpu; };
            sensors.DeadZoneHint = settings.DeadZone;
            bool watched = false;
            Action pace = delegate {
                sensors.SkipGpu = engine.GpuMode == 3 || (engine.OnBattery && !watched);
                sensors.SetInterval(watched ? 1500 : 5000);         // the fan curve steps every 5 s, so never slower than that
            };
            sensors.Updated += delegate(SensorSnapshot s) {
                Feed(engine, s);
                link.Feed(s);
                pace();
                clock.Follow(engine.ModeIndex, engine.OnBattery, s.GpuAsleep);
            };
            engine.StateChanged += delegate { ThreadPool.QueueUserWorkItem(delegate { clock.Follow(engine.ModeIndex, engine.OnBattery, engine.GpuAsleep); }); };
            link.Watched += delegate(bool on) { watched = on; pace(); };
            pace();
            sensors.Start();
            link.Start();

            using (var win = new PowerWindow(engine)) {
                var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
                var waiter = new Thread(delegate() { exit.WaitOne(); ui.Post(delegate { Application.ExitThread(); }, null); }) { IsBackground = true, Name = "exit" };
                waiter.Start();
                Application.Run();
                Log.Write("stopping" + (win.SessionEnding ? " (Windows is closing)" : ""));
                try { settings.Save(); } catch { }
                try { link.Dispose(); } catch { }
                try { clock.Clear(); } catch { }
                try { engine.Park(win.SessionEnding); } catch (Exception ex) { Log.Write("park: " + ex.Message); }   // hands the fans back to the firmware
                try { sensors.Dispose(); } catch { }                 // before the engine: its thread uses the engine's driver handle
                try { engine.Dispose(); } catch { }
            }
            Log.Write("exit");
            return 0;
        }

        /// <summary>The engine runs its fan curve and its guard on these; in Ohman the window passes them on.</summary>
        public static void Feed(Engine e, SensorSnapshot s) {
            e.NoteCpuSource(s);
            e.CpuTemp = s.CpuTemp;
            e.CpuTempNow = s.CpuTempNow;
            e.BatteryPercent = s.BatteryPercent;
            e.GpuTemp = s.GpuAsleep ? double.NaN : s.GpuTemp;        // a sleeping card's last reading must not drive the fans
            e.GpuAsleep = s.GpuAsleep;
        }

        static int Probe() {
            var s = Settings.Load();
            Prepare(s);
            s.NoPersist = true;
            var e = new Engine(new Bios(), s);
            string text;
            try {
                e.Init(false);                                       // looks only, applies nothing
                text = Support.Report(e);
                // Ohman knows two fans; this laptop has three. The third byte says whether the firmware reports it.
                try { text += "\r\nfan levels, first 6 bytes: " + Bios.Hex(Bios.Call(Bios.OP_FAN_LEVEL_GET, new byte[4], 128), 6); } catch (Exception ex) { text += "\r\nfan levels: " + ex.Message; }
                try { text += "\r\nfan table, first 24 bytes: " + Bios.Hex(Bios.Call(Bios.OP_FAN_TABLE_GET, new byte[4], 128), 24); } catch (Exception ex) { text += "\r\nfan table: " + ex.Message; }
            } catch (Exception ex) { text = "probe failed: " + ex; }
            finally { e.Dispose(); }
            File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "probe.txt"), text);
            return 0;
        }
    }

    /// <summary>A window that is never shown. Windows only tells a window about sleep, the charger, the screen going off and sign-out.</summary>
    sealed class PowerWindow : NativeWindow, IDisposable {
        const int WM_ENDSESSION = 0x16, WM_POWERBROADCAST = 0x218;
        const int PBT_APMPOWERSTATUSCHANGE = 0xA, PBT_APMRESUMEAUTOMATIC = 0x12, PBT_POWERSETTINGCHANGE = 0x8013;
        static Guid ConsoleDisplay = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr RegisterPowerSettingNotification(IntPtr h, ref Guid setting, int flags);
        [DllImport("user32.dll")] static extern bool UnregisterPowerSettingNotification(IntPtr handle);
        readonly Engine E;
        IntPtr display;
        public bool SessionEnding;

        public PowerWindow(Engine e) {
            E = e;
            CreateHandle(new CreateParams { Caption = "Darkstar helper" });       // no WS_VISIBLE: exists, takes no space, covers nothing
            display = RegisterPowerSettingNotification(Handle, ref ConsoleDisplay, 0);
            if (display == IntPtr.Zero) Log.Write("display notification: error " + Marshal.GetLastWin32Error());
        }

        static void Bg(Action a) { ThreadPool.QueueUserWorkItem(delegate { try { a(); } catch (Exception ex) { Log.Write("power event: " + ex.Message); } }); }

        protected override void WndProc(ref Message m) {
            if (m.Msg == WM_POWERBROADCAST) {
                int what = m.WParam.ToInt32();
                if (what == PBT_APMRESUMEAUTOMATIC) { WinLighting.Forget(); Bg(E.OnResume); }
                else if (what == PBT_APMPOWERSTATUSCHANGE) { WinLighting.Forget(); bool bat = Power.OnBattery(); Bg(delegate { E.OnPowerSource(bat); }); }
                else if (what == PBT_POWERSETTINGCHANGE && m.LParam != IntPtr.Zero) {
                    var g = (Guid)Marshal.PtrToStructure(m.LParam, typeof(Guid));
                    if (g == ConsoleDisplay && Marshal.ReadInt32(m.LParam, 16) >= 4) { bool on = Marshal.ReadInt32(m.LParam, 20) != 0; Bg(delegate { E.OnDisplay(on); }); }
                }
            } else if (m.Msg == WM_ENDSESSION && m.WParam != IntPtr.Zero) {
                // Windows may end the process as soon as this returns, so the fans go back here and not after the loop.
                SessionEnding = true;
                try { E.Park(true); } catch { }
                Application.ExitThread();
            }
            base.WndProc(ref m);
        }

        public void Dispose() {
            if (display != IntPtr.Zero) { UnregisterPowerSettingNotification(display); display = IntPtr.Zero; }
            DestroyHandle();
        }
    }
}
