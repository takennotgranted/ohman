// SPDX-License-Identifier: GPL-3.0-or-later
// Darkstar helper: checks that run without the laptop (GitHub runs them on every push). A pretend 8E9A records every
// command the engine would have sent, and they are compared with what OMEN Gaming Hub's own log shows for each mode.
#if TESTS
using System;
using System.Collections.Generic;
using System.IO;

namespace Ohman {
    sealed class FakeLaptop : IHardware {
        public readonly List<string> Sent = new List<string>();
        bool max; int f1 = 26, f2 = 25, graphics; byte mode = 0x30;
        public readonly bool[] Stopped = new bool[3];      // fans that stand still whatever they are told
        public bool ThirdMute;                             // a laptop that never says what its third fan does
        public int Budget = 60;
        public bool Max { get { return max; } }
        public int Level { get { return f1; } }
        public bool IsDemo { get { return true; } }
        public int GetFanCount() { return 2; }
        public int GetFanCountPassive() { return 2; }
        public int GetFanTableMax() { return 81; }
        public int[] GetFanLevels() {
            int third = ThirdMute ? 0 : max ? 81 : Bios.ThirdFor(f1, f2, mode);
            return new[] { Stopped[0] ? 0 : max ? 64 : f1, Stopped[1] ? 0 : max ? 64 : f2, Stopped[2] ? 0 : third };
        }
        public int GetTemperature() { return 40; }
        public bool GetMaxFan() { return max; }
        public GpuPowerState GetGpuPower() { return new GpuPowerState { DState = 1, PeakTemp = 87 }; }
        public SystemInfo GetSystemInfo() { return new SystemInfo { Valid = true, ThermalPolicy = 1, SwFanControl = true, DefaultPl4 = 209, GpuModes = 13, DefaultConcurrentTdp = (byte)Budget, Raw = new byte[] { 1 } }; }
        public void SetMode(byte m, bool bios) { mode = m; Sent.Add("mode " + m + (bios ? " bios" : "")); }
        public void SetMaxFan(bool on) { max = on; Sent.Add("maxfan " + on); }
        public void SetFanLevels(int a, int b) { f1 = a; f2 = b; Sent.Add("fans " + a + " " + b); }
        public void SetConcurrentTdp(int w) { Sent.Add("budget " + w); }
        public void SetCpuPowerLimits(int a, int b) { Sent.Add("limits " + a + " " + b); }
        public void SetGpuPower(bool a, bool b, int t) { Sent.Add("gpu " + a + " " + b + " " + t); }
        public int GetGpuMode() { return graphics; }
        public void SetGpuMode(int m) { graphics = m; Sent.Add("graphics " + m); }
    }


    static class HelperTests {
        static int bad;
        static void Is(bool ok, string what) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + what); if (!ok) bad++; }

        public static int Run() {
            Platforms.BoardOverride = "8E9A";
            // GitHub's machines call themselves desktops, and Ohman drives no desktop. This test pretends to be a laptop.
            typeof(Platforms).GetField("desktop", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).SetValue(null, 0);
            UserFiles.Direct = true;
            Bios.ThirdFan = true;
            var hw = new FakeLaptop();
            var s = new Settings { FirstRun = true, NoPersist = true };
            Program.Prepare(s);
            var e = new Engine(hw, s);
            e.Scripted = true;                       // no timers, nothing read from the machine this runs on
            e.Init();
            Is(e.HasUnleashed && e.ModeCount == 4, "8E9A has Unleashed");
            Is(e.P.CpuPl1 == null && e.P.CpuLimitVia == CpuLimitRoute.None, "no processor power limits are written");
            Is(!s.UpdateOnLaunch && !s.Hotkeys && !s.SuppressOgh && s.Key == KeyAction.Off, "updater, shortcuts and hub takeover are off");

            string dir = Path.Combine(Path.GetTempPath(), "darkstar-helper-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var link = new Link(e, dir);
            System.Threading.Thread.Sleep(20);

            Ask(link, dir, "mode", "unleashed");
            Is(e.ModeIndex == 1 && File.ReadAllText(Path.Combine(dir, "readings.json")).Contains("needs the processor temperature"), "unleashed is refused without a temperature, and says why");
            e.CpuTemp = 50;
            Ask(link, dir, "mode", "eco"); Mode(hw, "eco", 48, 60);
            Is(hw.Sent.Contains("gpu False False 87"), "eco: graphics power as the hub sends it");
            Ask(link, dir, "mode", "balanced"); Mode(hw, "balanced", 48, 60);
            Ask(link, dir, "mode", "performance"); Mode(hw, "performance", 49, 60);
            Ask(link, dir, "mode", "unleashed"); Mode(hw, "unleashed", 4, 155);
            Is(hw.Sent.Contains("gpu True True 87"), "unleashed: graphics power at its maximum");
            string json = File.ReadAllText(Path.Combine(dir, "readings.json"));
            Is(json.Contains("\"mode\":\"unleashed\"") && json.Contains("\"done\":{\"name\":\"mode\",\"ok\":true"), "readings show the new mode");
            Is(!hw.Sent.Exists(delegate(string x) { return x.StartsWith("limits "); }), "no power limit was sent in any mode");

            Ask(link, dir, "fan", "max"); Is(hw.Sent.Contains("maxfan True"), "fans to max");
            Ask(link, dir, "fan", "auto"); Is(e.S.Fan == FanMode.Auto && hw.Sent.Contains("maxfan False"), "fans back to auto");
            string good = Curve(20, 22, 25, 30, 40, 50, 57), falling = Curve(50, 45, 40, 30, 30, 30, 30), quiet = Curve(0, 0, 0, 0, 0, 0, 57);
            Is(link.Handle("curve", good), "a rising fan curve is taken");
            Is(!link.Handle("curve", falling) && !link.Handle("curve", quiet) && !link.Handle("curve", "20,25"), "a falling, too quiet or short curve is refused");

            int before = hw.Sent.Count;
            foreach (string v in new[] { "turbo", "0", "" }) Is(!link.Handle("mode", v), "mode '" + v + "' is refused");
            Is(!link.Handle("run", "notepad"), "an unknown request is refused");
            string val; long at;
            Is(!Link.Parse("eco", out val, out at) && !Link.Parse("eco 1 2", out val, out at) && !Link.Parse("../x 1", out val, out at) && !Link.Parse(new string('a', 90) + " 1", out val, out at), "malformed files are refused");
            File.WriteAllText(Path.Combine(dir, "mode.req"), "eco " + (Link.NowMs() - 60000));
            link.Tick();
            Is(e.ModeIndex == 3 && hw.Sent.Count == before, "an old request is not replayed");


            s.Apply("M3.TdpOffset", "95"); Is(s.Modes[3].TdpOffset == 95, "unleashed keeps its 95 W after a restart");

            link.Dispose();
            Is(!File.Exists(Path.Combine(dir, "readings.json")), "no readings left behind after exit");
            try { Directory.Delete(dir, true); } catch { }
            FanCommands();
            Temperature();
            Guard();
            Leaving();
            Console.WriteLine(bad == 0 ? "all passed" : bad + " failed");
            return bad == 0 ? 0 : 1;
        }

        // ---------- the safety review's list, December 25 ----------
        static void FanCommands() {
            bool third = true, top = true, rest = true;
            foreach (byte mode in new byte[] { 0x30, 0x31, 0x04 })
                for (int l = -1; l <= 255; l++) {
                    byte[] d = Bios.FanBytes(l, l, mode);
                    if (d[2] != 0 && d[2] != 81) third = false;
                    if (d[0] > 64 || d[1] > 64 || (l != 0 && d[0] < 18)) top = false;
                    if (d.Length != 128) rest = false;
                    for (int i = 3; i < d.Length; i++) if (d[i] != 0) rest = false;
                }
            Is(third, "the third fan is only ever sent 0 or 81"); Is(top, "the first two never go over 64, or run at 1 to 17"); Is(rest, "128 bytes, the rest zero");
            // what the hub's log shows, byte for byte
            foreach (int[] h in new[] { new[] { 0x30, 40, 38, 0 }, new[] { 0x30, 22, 20, 0 }, new[] { 0x31, 37, 35, 0 }, new[] { 0x31, 39, 37, 81 }, new[] { 0x31, 46, 44, 81 }, new[] { 4, 46, 44, 81 }, new[] { 4, 64, 64, 81 }, new[] { 0x30, 0, 0, 0 } }) {
                byte[] d = Bios.FanBytes(h[1], h[2], (byte)h[0]);
                Is(d[0] == h[1] && d[1] == h[2] && d[2] == h[3], "like the hub: mode " + h[0] + " " + h[1] + "," + h[2] + "," + h[3]);
            }
            Is(Bios.FanBytes(41, 41, 0x30)[2] == 81, "above the hub's range in balanced the third fan helps");
            // the start of this model's real fan table (Ohman issue 199), and one hot row
            var t = new byte[] { 3, 6, 20, 18, 0, 23, 22, 20, 0, 25, 24, 22, 0, 27, 25, 23, 0, 28, 26, 24, 0, 30, 39, 37, 81, 44 };
            Is(Bios.TableTop(t) == 39, "the third fan's 81 is not taken for a level of the first two");
            Is(Program.Table(t).Contains("20,18,0:23") && Program.Table(t).Contains("39,37,81:44"), "the report shows the fan table row by row");
        }

        static Engine Make(FakeLaptop hw, int mode, double cpu) {
            var s = new Settings { FirstRun = true, NoPersist = true };
            Program.Prepare(s);
            var e = new Engine(hw, s) { Scripted = true };
            e.Init();
            e.CpuTemp = cpu;
            e.SetMode(mode, false);
            return e;
        }
        /// <summary>Lets time pass, 5 seconds at a time, with a reading each time or (NaN) none at all. Returns how often the guard came on.</summary>
        static int Pass(Engine e, int seconds, double cpu) {
            int on = 0;
            for (int i = 5; i <= seconds; i += 5) {
                e.ScriptedNow = e.ScriptedNow.AddSeconds(5);
                if (!double.IsNaN(cpu)) e.CpuTemp = cpu;
                e.ScriptedTick('f');
                bool was = e.GuardActive;
                if (i % 10 == 0) e.ScriptedTick('g');
                if (e.GuardActive && !was) on++;
            }
            return on;
        }

        static void Temperature() {
            var hw = new FakeLaptop(); var e = Make(hw, 1, 45);
            Pass(e, 60, 45); Is(hw.Level < 30 && !e.GuardActive, "balanced at 45 degrees is quiet");
            Pass(e, 10, double.NaN); Is(!e.CpuLost, "10 seconds without a reading change nothing");
            Pass(e, 10, double.NaN); Is(e.CpuLost && hw.Level >= 35, "after 15 seconds without a reading the fans go up (" + hw.Level + ")");
            Is(!e.GuardActive, "but not to max yet");
            Pass(e, 50, double.NaN); Is(e.GuardActive && hw.Max, "after a minute they go to max");
            Pass(e, 600, double.NaN); Is(e.GuardActive && hw.Max, "and stay there for as long as nothing is known");
            Pass(e, 90, 50); Is(!e.GuardActive && !hw.Max, "cool readings end it");

            hw = new FakeLaptop(); e = Make(hw, 3, 90); Pass(e, 120, 90); int hot = hw.Level;
            Pass(e, 20, double.NaN); Is(hw.Level >= hot, "losing the reading while hot never slows the fans (" + hot + ", then " + hw.Level + ")");
            Program.KeepFastModeHonest(e); Is(e.ModeIndex == 1, "and unleashed goes back to balanced");

            hw = new FakeLaptop(); e = Make(hw, 1, 45); Pass(e, 30, 45);
            e.ScriptedNow = e.ScriptedNow.AddHours(3); e.ScriptedTick('f'); e.ScriptedTick('g');
            Is(!e.CpuLost && !e.GuardActive, "three hours asleep are not a dead sensor");

            hw = new FakeLaptop(); e = Make(hw, 1, 45); Pass(e, 30, 45);
            for (int i = 0; i < 8; i++) { e.ScriptedNow = e.ScriptedNow.AddSeconds(10); e.ScriptedTick('g'); }
            Is(e.GuardActive && hw.Max, "the guard notices a missing temperature even if the fan curve itself hangs");

            e.CpuTemp = 60;
            Program.Feed(e, new SensorSnapshot { CpuTemp = 28, CpuFromDriver = false }); Is(double.IsNaN(e.CpuTemp), "Windows' own 28 degrees are not believed");
            Program.Feed(e, new SensorSnapshot { CpuTemp = 71, CpuFromDriver = true }); Is(e.CpuTemp == 71, "the driver's temperature is");
            var s = new Settings { NoPersist = true, ModeIndex = 3 }; Program.Prepare(s); Is(s.ModeIndex == 1, "every start is in balanced");
        }

        static void Guard() {
            var hw = new FakeLaptop(); var e = Make(hw, 3, 70);
            int on = Pass(e, 900, 101); Is(hw.Level == 64 && on == 0, "unleashed at a steady 101 degrees: 64, no surging (" + hw.Level + ", guard " + on + " times)");
            hw = new FakeLaptop(); e = Make(hw, 2, 70); Pass(e, 200, 95); Is(hw.Level == 64, "performance reaches 64 at 95 degrees");
            hw = new FakeLaptop(); e = Make(hw, 1, 70); Pass(e, 50, 99); Is(!e.GuardActive, "balanced at 99 degrees: the guard waits");
            Pass(e, 30, 99); Is(e.GuardActive && hw.Max, "and comes on after a minute");

            for (int fan = 0; fan < 3; fan++) {
                hw = new FakeLaptop(); e = Make(hw, 2, 80); Pass(e, 120, 80); Is(!e.GuardActive, "all fans turning at 80 degrees: no guard");
                hw.Stopped[fan] = true; Pass(e, 40, 80); Is(e.GuardActive && hw.Max, "fan " + (fan + 1) + " standing still at 80 degrees brings the guard");
                Is(Pass(e, 300, 80) == 0 && e.GuardActive, "and it stays for as long as that fan stands still");
            }
            hw = new FakeLaptop(); e = Make(hw, 1, 80); Pass(e, 300, 76); Is(!e.GuardActive && hw.GetFanLevels()[2] == (hw.Level > 40 ? 81 : 0), "balanced at 76 degrees: no guard");
            hw = new FakeLaptop { ThirdMute = true }; e = Make(hw, 2, 80); Pass(e, 300, 80); Is(!e.GuardActive && !e.ThirdSeen, "a third fan that never reports is not taken for a stopped one");
            hw = new FakeLaptop { Budget = 100 }; e = Make(hw, 3, 60); Is(hw.Sent.Contains("budget 155") && !hw.Sent.Contains("budget 195"), "the shared budget never goes over 155 W");
        }

        static void Leaving() {
            var hw = new FakeLaptop(); var e = Make(hw, 3, 60); Pass(e, 60, 60);
            hw.Sent.Clear(); e.Park(false);
            string all = string.Join(", ", hw.Sent.ToArray());
            Is(hw.Sent.Contains("budget 60") && hw.Sent[hw.Sent.Count - 1] == "mode 49 bios" && !hw.Max, "leaving unleashed: budget back, fans to the laptop (" + all + ")");

            hw = new FakeLaptop(); e = Make(hw, 3, 60); e.SetFan(FanMode.Max, 40, 40, false);
            object gate = typeof(Engine).GetField("applySync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(e);
            hw.Sent.Clear();
            var t = new System.Threading.Thread(delegate() { e.CrashHandBack(); });
            lock (gate) { t.Start(); Is(t.Join(3000), "a crash hands back even while the lock is held"); }
            Is(!hw.Max && hw.Sent.Contains("mode 49 bios") && hw.Sent.Contains("budget 60"), "after a crash: max off, budget back, fans to the laptop (" + string.Join(", ", hw.Sent.ToArray()) + ")");
        }

        static string Curve(params int[] v) { return string.Join(",", Array.ConvertAll(v, delegate(int x) { return x.ToString(); })); }
        static void Ask(Link l, string dir, string name, string value) {
            System.Threading.Thread.Sleep(5);        // requests are told apart by their time
            File.WriteAllText(Path.Combine(dir, name + ".req"), value + " " + Link.NowMs());
            l.Tick();
        }
        static void Mode(FakeLaptop hw, string name, int code, int budget) {
            int m = hw.Sent.FindLastIndex(delegate(string x) { return x.StartsWith("mode "); }), b = hw.Sent.FindLastIndex(delegate(string x) { return x.StartsWith("budget "); });
            Is(m >= 0 && hw.Sent[m] == "mode " + code, name + ": mode code " + code + (m >= 0 ? "" : " (none sent)"));
            Is(b >= 0 && hw.Sent[b] == "budget " + budget, name + ": shared budget " + budget + " W" + (b >= 0 ? " (" + hw.Sent[b] + ")" : " (none sent)"));
        }
    }
}
#endif
