// SPDX-License-Identifier: GPL-3.0-or-later
// Darkstar helper: entry point. Ohman's engine without its window, tray icon, updater, benchmark and overlay.
//   DarkstarHelper.exe               run (needs administrator rights)
//   DarkstarHelper.exe --take-over   run, and stop OMEN Gaming Hub's background programs; remembered
//                      --trial       with the above: also log temperatures, fans and limits every 10 seconds
//   DarkstarHelper.exe --give-back   give the hub's background tasks back and stop
//   DarkstarHelper.exe --probe       write a report of what this laptop answers; changes nothing
//   DarkstarHelper.exe --exit        stop the running helper and wait until it is gone
// Exit codes: 0 fine, 3 unknown laptop, 5 no administrator rights, 6 the hub is still running, 7 no PawnIO driver,
// 8 the running helper did not stop in time, 9 the hub's own window is open.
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
            if (Has(args, "--exit")) return StopOther(Instance, null);
            bool elevated;
            using (var me = WindowsIdentity.GetCurrent()) elevated = new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
            if (!elevated) return 5;
            if (Has(args, "--probe")) return Probe();
            // The hub gets its tasks back even if the running helper does not stop, but that is then not reported as fine.
            if (Has(args, "--give-back")) return StopOther(Instance, delegate {
                var s0 = Settings.Load(); s0.SuppressOgh = false; s0.Save();
                Host.SetVendorTasks(false);
            });
            bool created;
            using (var mutex = new Mutex(true, Instance + "_SingleInstance", out created)) {
                if (!created) return 0;
                using (var exit = new EventWaitHandle(false, EventResetMode.AutoReset, Instance + "_Exit")) {
                    int rc = Run(Has(args, "--take-over"), Has(args, "--trial"), exit);
                    GC.KeepAlive(mutex);
                    return rc;
                }
            }
#endif
        }

        /// <summary>Ask the running helper to stop and wait up to 20 seconds for it. It writes its settings as it stops, so what
        /// follows must come after that or it would be undone.</summary>
        static int StopOther(string instance, Action then) {
            try { EventWaitHandle.OpenExisting(instance + "_Exit").Set(); } catch { }
            using (var other = new Mutex(false, instance + "_SingleInstance")) {
                bool gone;
                try { gone = other.WaitOne(20000); } catch (AbandonedMutexException) { gone = true; }
                if (then != null) then();
                if (gone) other.ReleaseMutex();
                return gone ? 0 : 8;
            }
        }

        /// <summary>What the panel's helper never does, whatever the settings file says, and the hub's numbers on a first start.</summary>
        public static void Prepare(Settings s) {
            s.UpdateOnLaunch = false;
            s.Hotkeys = false;
            s.Key = KeyAction.Off;
            s.KeyCommand = "";
            if (s.ModeIndex >= 2) s.ModeIndex = 1;          // the fast modes wait for a temperature, so every start is in Balanced
            if (!s.FirstRun) return;
            s.SuppressOgh = false;
            s.Modes[2].TdpOffset = 0;
            s.Modes[Engine.Unleashed].TdpOffset = 95;       // the hub's 155 W shared budget over the plain 60
        }

        const string HubBackground = "OmenCommandCenterBackground", HubWindow = "HP.Omen.OmenCommandCenter";
        static bool Running(string name) {
            Process[] p = Process.GetProcessesByName(name);
            foreach (Process x in p) x.Dispose();
            return p.Length > 0;
        }

        /// <summary>Right after sign-in Windows may not answer yet. A minute of asking, before anything is taken over.</summary>
        static bool LaptopAnswers() {
            for (int i = 0; ; i++) {
                try { if (new Bios().GetSystemInfo().Valid) return true; } catch (Exception ex) { if (i == 0) Log.Write("the laptop does not answer yet: " + ex.Message); }
                if (i >= 12) return false;
                Thread.Sleep(5000);
            }
        }

        static Engine running;
        static int crashed;
        /// <summary>One attempt to give the fans back, on a thread of its own with a limit: the crashed thread may hold anything.</summary>
        static void Crash(object what) {
            if (Interlocked.Exchange(ref crashed, 1) != 0) return;
            Log.Write("UNHANDLED: " + what);
            Engine e = running;
            if (e == null) return;
            var t = new Thread(delegate() { try { e.CrashHandBack(); } catch { } }) { IsBackground = true };
            t.Start();
            t.Join(3000);
        }

        static int Run(bool takeOver, bool trial, EventWaitHandle exit) {
            Log.Write("---- Darkstar helper start, on Ohman " + Version + (trial ? ", trial" : ""));
            AppDomain.CurrentDomain.UnhandledException += delegate(object o, UnhandledExceptionEventArgs e) { Crash(e.ExceptionObject); };
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);        // no Windows error box waiting for a click
            // Checked before anything is stopped or changed, so a refusal leaves the laptop exactly as it was.
            if (Running(HubWindow)) { Log.Write("the hub's own window is open: stopping"); return 9; }
            if (Driver.InstalledVersion() == null) { Log.Write("PawnIO is not installed, so there is no processor temperature: stopping"); return 7; }
            if (!KnowsBoard()) { Log.Write("this is not the laptop the helper was made for: stopping"); return 3; }
            if (!LaptopAnswers()) { Log.Write("the laptop's controls do not answer: stopping"); return 3; }
            var settings = Settings.Load();
            Prepare(settings);
            if (takeOver) settings.SuppressOgh = true;
            // Two programs setting the same fans and limits undo each other's work, so it is one or the other.
            if (!settings.SuppressOgh && Running(HubBackground)) { Log.Write("OMEN Gaming Hub is running and was not taken over: stopping"); return 6; }
            settings.Save();

            var engine = new Engine(new Bios(), settings);
            running = engine;
            engine.Init();
            if (!engine.BiosOk || engine.ReadOnly) { Log.Write("this laptop is not one the helper may drive: stopping"); running = null; engine.Dispose(); return 3; }
            var link = new Link(engine, null);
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
            };
            link.Watched += delegate(bool on) { watched = on; pace(); };
            pace();
            sensors.Start();
            link.Start();
            Log.Write("ready");                 // install-helper.ps1 waits for this word

            var round = new Rounds(engine, link, trial);
            using (new System.Threading.Timer(delegate { round.Go(); }, null, 5000, 5000))
            using (var win = new PowerWindow(engine)) {
                var ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
                var waiter = new Thread(delegate() { exit.WaitOne(); ui.Post(delegate { Application.ExitThread(); }, null); }) { IsBackground = true, Name = "exit" };
                waiter.Start();
                Application.Run();
                Log.Write("stopping" + (win.SessionEnding ? " (Windows is closing)" : ""));
                try { engine.Park(win.SessionEnding); } catch (Exception ex) { Log.Write("park: " + ex.Message); }   // first of all: hands the fans back to the firmware
                running = null;
                try { settings.Save(); } catch { }
                try { link.Dispose(); } catch { }
                try { sensors.Dispose(); } catch { }                 // before the engine: its thread uses the engine's driver handle
                try { engine.Dispose(); } catch { }
            }
            Log.Write("exit");
            return 0;
        }

        static bool KnowsBoard() { return Bios.ThirdFan = string.Equals(Platforms.ReadBoard(), "8E9A", StringComparison.OrdinalIgnoreCase); }

        /// <summary>Every 5 seconds: is the hub back, is a fast mode still allowed, and the trial's log line.</summary>
        sealed class Rounds {
            readonly Engine E; readonly Link link; readonly bool trial;
            int busy, n; bool hubWas;
            public Rounds(Engine e, Link l, bool t) { E = e; link = l; trial = t; }
            public void Go() {
                E.NoteTick();
                if (Interlocked.Exchange(ref busy, 1) != 0) return;
                try {
                    KeepFastModeHonest(E);
                    if (n % 6 == 0) {
                        string back = Running(HubWindow) ? HubWindow : Running(HubBackground) ? HubBackground : null;
                        if (back != null && !hubWas) Log.Write("WARNING: OMEN Gaming Hub is running beside the helper (" + back + ")");
                        hubWas = link.Hub = back != null;
                    }
                    if (trial && n % 2 == 0) Log.Write(link.TrialLine());
                    n++;
                } catch (Exception ex) { Log.Write("round: " + ex.Message); }
                finally { Interlocked.Exchange(ref busy, 0); }
            }
        }
        /// <summary>Performance and Unleashed only while the processor's own temperature is coming in.</summary>
        public static void KeepFastModeHonest(Engine e) {
            if (e.ModeIndex < 2 || !e.CpuLost) return;
            Log.Write("no processor temperature: back to Balanced");
            e.SetMode(1, false);
        }

        /// <summary>The engine runs its fan curve and its guard on these; in Ohman the window passes them on.
        /// Only the driver's temperature counts. Without it Ohman takes Windows' own thermal zone, and on this laptop that
        /// reads a steady 28 degrees whatever the processor does (Ohman issue 199), which would keep the fans slow.</summary>
        public static void Feed(Engine e, SensorSnapshot s) {
            e.NoteCpuSource(s);
            e.CpuTemp = s.CpuFromDriver ? s.CpuTemp : double.NaN;
            e.CpuTempNow = s.CpuTempNow;
            e.BatteryPercent = s.BatteryPercent;
            e.GpuTemp = s.GpuAsleep ? double.NaN : s.GpuTemp;        // a sleeping card's last reading must not drive the fans
            e.GpuAsleep = s.GpuAsleep;
        }

        /// <summary>The laptop's own table, row by row: where it turns the third fan on is worth comparing with Bios.ThirdFor.</summary>
        public static string Table(byte[] d) {
            if (d.Length < 2) return "empty";
            int fans = d[0], row = fans + 1;
            var sb = new System.Text.StringBuilder(fans + " fans, " + d[1] + " rows (levels, then noise):");
            for (int o = 2, i = 0; i < d[1] && fans >= 1 && fans <= 4 && o + row <= d.Length; i++, o += row) {
                sb.Append(i % 8 == 0 ? "\r\n  " : "   ");
                for (int k = 0; k < row; k++) sb.Append(k == 0 ? "" : k == fans ? ":" : ",").Append(d[o + k]);
            }
            return sb.ToString();
        }
        /// <summary>The processor's power limits as they stand now. Only read; compare them per mode with the hub running.</summary>
        static string Limits(Engine e) {
            try {
                if (e.Cpu == null) return "processor limits: not readable without PawnIO";
                CpuTelemetry t = e.Cpu.Poll(false);
                return "processor limits: PL1 " + t.Pl1.ToString("0") + " W, PL2 " + t.Pl2.ToString("0") + " W, temperature " + t.DieTemp.ToString("0") + " (from the driver)";
            } catch (Exception ex) { return "processor limits: " + ex.Message; }
        }

        static int Probe() {
            var s = Settings.Load();
            Prepare(s);
            s.NoPersist = true;
            KnowsBoard();
            var e = new Engine(new Bios(), s);
            string text;
            try {
                e.Init(false);                                       // looks only, applies nothing
                text = Support.Report(e);
                // Ohman knows two fans; this laptop has three. The third byte says whether the firmware reports it.
                try { text += "\r\nfan levels, first 6 bytes: " + Bios.Hex(Bios.Call(Bios.OP_FAN_LEVEL_GET, new byte[4], 128), 6); } catch (Exception ex) { text += "\r\nfan levels: " + ex.Message; }
                try { text += "\r\nfan table: " + Table(Bios.Call(Bios.OP_FAN_TABLE_GET, new byte[4], 128)); } catch (Exception ex) { text += "\r\nfan table: " + ex.Message; }
                text += "\r\n" + Limits(e);
                text += "\r\nhub window open: " + Running(HubWindow) + ", hub background program running: " + Running(HubBackground);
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
