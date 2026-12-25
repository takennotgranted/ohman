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
        bool max; int f1 = 26, f2 = 25, graphics;
        public bool IsDemo { get { return true; } }
        public int GetFanCount() { return 2; }
        public int GetFanCountPassive() { return 2; }
        public int GetFanTableMax() { return 57; }
        public int[] GetFanLevels() { return new[] { f1, f2 }; }
        public int GetTemperature() { return 40; }
        public bool GetMaxFan() { return max; }
        public GpuPowerState GetGpuPower() { return new GpuPowerState { DState = 1, PeakTemp = 87 }; }
        public SystemInfo GetSystemInfo() { return new SystemInfo { Valid = true, ThermalPolicy = 1, SwFanControl = true, DefaultPl4 = 209, GpuModes = 13, DefaultConcurrentTdp = 60, Raw = new byte[] { 1 } }; }
        public void SetMode(byte mode, bool bios) { Sent.Add("mode " + mode); }
        public void SetMaxFan(bool on) { max = on; Sent.Add("maxfan " + on); }
        public void SetFanLevels(int a, int b) { f1 = a; f2 = b; Sent.Add("fans " + a + " " + b); }
        public void SetConcurrentTdp(int w) { Sent.Add("budget " + w); }
        public void SetCpuPowerLimits(int a, int b) { Sent.Add("limits " + a + " " + b); }
        public void SetGpuPower(bool a, bool b, int t) { Sent.Add("gpu " + a + " " + b + " " + t); }
        public int GetGpuMode() { return graphics; }
        public void SetGpuMode(int m) { graphics = m; Sent.Add("graphics " + m); }
    }

    sealed class FakePort : CpuPort {
        public ulong Limit = 0x00DD8000DD8000ul | (55ul * 8) | ((55ul * 8) << 32);
        public override bool ReadMsr(uint msr, out ulong v) { v = msr == 0x606 ? 3ul : msr == 0x610 ? Limit : 0; return msr == 0x606 || msr == 0x610; }
        public override bool WriteMsr(uint msr, ulong v) { if (msr != 0x610) return false; Limit = v; return true; }
        public override bool ReadPair(uint a, uint b, out ulong x, out ulong y) { x = y = 0; return false; }
    }

    static class HelperTests {
        static int bad;
        static void Is(bool ok, string what) { Console.WriteLine((ok ? "ok    " : "FAIL  ") + what); if (!ok) bad++; }

        public static int Run() {
            Platforms.BoardOverride = "8E9A";
            // GitHub's machines call themselves desktops, and Ohman drives no desktop. This test pretends to be a laptop.
            typeof(Platforms).GetField("desktop", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).SetValue(null, 0);
            UserFiles.Direct = true;
            var hw = new FakeLaptop();
            var s = new Settings { FirstRun = true, NoPersist = true };
            Program.Prepare(s);
            var e = new Engine(hw, s);
            e.Scripted = true;                       // no timers, nothing read from the machine this runs on
            e.Init();
            Is(e.HasUnleashed && e.ModeCount == 4, "8E9A has Unleashed");
            Is(e.P.CpuLimitVia == CpuLimitRoute.Msr && e.P.CpuPl1[0] == 55 && e.P.CpuPl1[2] == 160 && e.P.CpuPl2 == 210, "processor limits 55 / 160 / 210 W");
            Is(!s.UpdateOnLaunch && !s.Hotkeys && !s.SuppressOgh && s.Key == KeyAction.Off, "updater, shortcuts and hub takeover are off");

            string dir = Path.Combine(Path.GetTempPath(), "darkstar-helper-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var clock = new GpuClock(true);
            var link = new Link(e, clock, dir);
            System.Threading.Thread.Sleep(20);

            Ask(link, dir, "mode", "eco"); Mode(hw, "eco", 48, 60);
            Ask(link, dir, "mode", "balanced"); Mode(hw, "balanced", 48, 60);
            Ask(link, dir, "mode", "performance"); Mode(hw, "performance", 49, 60);
            Ask(link, dir, "mode", "unleashed"); Mode(hw, "unleashed", 4, 155);
            Is(hw.Sent.Contains("gpu True True 87"), "unleashed: graphics power at its maximum");
            string json = File.ReadAllText(Path.Combine(dir, "readings.json"));
            Is(json.Contains("\"mode\":\"unleashed\"") && json.Contains("\"done\":{\"name\":\"mode\",\"ok\":true"), "readings show the new mode");

            Ask(link, dir, "fan", "max"); Is(hw.Sent.Contains("maxfan True"), "fans to max");
            Ask(link, dir, "fan", "auto"); Is(e.S.Fan == FanMode.Auto && hw.Sent.Contains("maxfan False"), "fans back to auto");
            string good = Curve(20, 22, 25, 30, 40, 50, 57), falling = Curve(50, 45, 40, 30, 30, 30, 30), quiet = Curve(0, 0, 0, 0, 0, 0, 0);
            Is(link.Handle("curve", good), "a rising fan curve is taken");
            Is(!link.Handle("curve", falling) && !link.Handle("curve", quiet) && !link.Handle("curve", "20,25"), "a falling, silent or short curve is refused");

            int before = hw.Sent.Count;
            foreach (string v in new[] { "turbo", "0", "" }) Is(!link.Handle("mode", v), "mode '" + v + "' is refused");
            Is(!link.Handle("run", "notepad"), "an unknown request is refused");
            string val; long at;
            Is(!Link.Parse("eco", out val, out at) && !Link.Parse("eco 1 2", out val, out at) && !Link.Parse("../x 1", out val, out at) && !Link.Parse(new string('a', 90) + " 1", out val, out at), "malformed files are refused");
            File.WriteAllText(Path.Combine(dir, "mode.req"), "eco " + (Link.NowMs() - 60000));
            link.Tick();
            Is(e.ModeIndex == 3 && hw.Sent.Count == before, "an old request is not replayed");

            int core, mem;
            GpuClock.Wanted(1, false, out core, out mem); Is(core == 0 && mem == 0, "no overclock in balanced");
            GpuClock.Wanted(3, false, out core, out mem); Is(core == 150 && mem == 200, "the hub's overclock in unleashed");
            GpuClock.Wanted(3, true, out core, out mem); Is(core == 0 && mem == 0, "no overclock on battery");

            var port = new FakePort(); var cpu = new IntelCpu(port); ulong first = port.Limit;
            string why = cpu.SetPackageLimits(160, 210);
            Is(why == null && (port.Limit & 0x7FFF) == 160 * 8 && ((port.Limit >> 32) & 0x7FFF) == 210 * 8, "160 / 210 W reach the processor register unclipped" + (why == null ? "" : ": " + why));
            cpu.RestorePackageLimits(); Is(port.Limit == first, "the processor's own limits come back");

            s.Apply("M3.TdpOffset", "95"); Is(s.Modes[3].TdpOffset == 95, "unleashed keeps its 95 W after a restart");

            link.Dispose();
            Is(!File.Exists(Path.Combine(dir, "readings.json")), "no readings left behind after exit");
            try { Directory.Delete(dir, true); } catch { }
            Console.WriteLine(bad == 0 ? "all passed" : bad + " failed");
            return bad == 0 ? 0 : 1;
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
