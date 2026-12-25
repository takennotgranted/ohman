// SPDX-License-Identifier: GPL-3.0-or-later
// Darkstar helper: the link to the panel. The panel is a Seelen widget and can only read and write files in its own
// data folder, so the two talk through small files there:
//   <name>.req     written by the panel: "<value> <time in ms since 1970>". One file per request name, last one wins.
//   readings.json  written by the helper.
// The folder belongs to the normal user and the helper runs as administrator, so:
//   * only the names and values listed in Link.Handle are accepted, everything else is ignored and logged;
//   * every file here is opened as the signed-in user (UserFiles), never with administrator rights, so a link planted
//     in that folder cannot point the helper at a protected file.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace Ohman {

    /// <summary>File access with the rights of the signed-in user instead of the helper's own.</summary>
    static class UserFiles {
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int kind, out int value, int size, out int needed);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool MoveFileExW(string from, string to, uint flags);
        const uint TOKEN_DUPLICATE = 2, TOKEN_IMPERSONATE = 4, TOKEN_QUERY = 8;
        const int TokenElevation = 20;

        /// <summary>Tests run without administrator rights and have nobody to stand in for.</summary>
        public static bool Direct;
        static WindowsIdentity user;

        static WindowsIdentity User() {
            if (user != null) return user;
            int session;
            using (Process me = Process.GetCurrentProcess()) session = me.SessionId;
            foreach (Process p in Process.GetProcessesByName("explorer")) {
                using (p) {
                    IntPtr t = IntPtr.Zero;
                    try {
                        if (p.SessionId != session) continue;
                        if (!OpenProcessToken(p.Handle, TOKEN_DUPLICATE | TOKEN_IMPERSONATE | TOKEN_QUERY, out t)) continue;
                        int elevated, n;
                        if (!GetTokenInformation(t, TokenElevation, out elevated, 4, out n) || elevated != 0) continue;
                        user = new WindowsIdentity(t);      // keeps its own copy of the token
                        return user;
                    } catch (Exception ex) { Log.Write("link: user token: " + ex.Message); }
                    finally { if (t != IntPtr.Zero) CloseHandle(t); }
                }
            }
            return null;
        }

        /// <summary>False when nobody is signed in yet. Never falls back to the helper's own rights.</summary>
        public static bool Run(Action a) {
            if (Direct) { a(); return true; }
            WindowsIdentity u = User();
            if (u == null) return false;
            using (u.Impersonate()) a();
            return true;
        }

        public static void Forget() { WindowsIdentity u = user; user = null; if (u != null) u.Dispose(); }

        /// <summary>Call inside Run. The panel sees the old file or the new one, never half of one.</summary>
        public static void Replace(string path, string text) {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (!MoveFileExW(tmp, path, 1 /* replace */)) throw new IOException("replace: error " + Marshal.GetLastWin32Error());
        }
    }

    sealed class Link : IDisposable {
        // "@darkstar/control-panel", the way Seelen turns a widget id into a folder name
        const string Folder = @"com.seelen.seelen-ui\data\darkstar-control-panel";
        const int FreshMs = 15000;          // an older request was meant for an earlier moment: never replayed after a start
        const int WatchedMs = 10000;        // the panel renews "watch" while it is open

        static readonly string[] Names = { "watch", "mode", "fan", "curve", "light", "lightcolor", "lightlevel", "graphics" };
        static readonly string[] Modes = { "eco", "balanced", "performance", "unleashed" };
        static readonly string[] Graphics = { "hybrid", "discrete", "optimus", "igpu" };    // Engine.GpuModeNames' order
        static readonly string[] Lights = { "static", "breathe", "cycle", "wave" };         // Engine.SetLight's effect order

        readonly Engine E;

        readonly string dir;
        readonly Dictionary<string, long> seen = new Dictionary<string, long>();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly long started = NowMs();
        volatile bool stop, changed = true;
        volatile SensorSnapshot snap;
        Thread worker;
        FileSystemWatcher watcher;
        long watchedAt, wroteAt;
        string doneName = "", error = "";
        long doneAt;
        bool doneOk;
        int[] fans;

        public event Action<bool> Watched;     // the panel was opened or closed
        bool wasWatched;

        /// <summary>The hub is running beside the helper; the panel says so.</summary>
        public volatile bool Hub;

        public Link(Engine e, string folder) {
            E = e;
            dir = folder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Folder);
            E.StateChanged += delegate { changed = true; wake.Set(); };
            E.Toast += delegate(string m, bool bad) { if (bad) { error = m; changed = true; } };
        }

        public static long NowMs() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }

        public void Feed(SensorSnapshot s) { snap = s; }

        public void Start() {
            worker = new Thread(Loop) { IsBackground = true, Name = "panel-link" };
            worker.Start();
        }

        void Loop() {
            while (!stop) {
                try { Tick(); }
                catch (Exception ex) { Log.Write("link: " + ex.Message); UserFiles.Forget(); }
                // The watcher wakes this at once for a request; the timeout is only the pace of the readings.
                wake.WaitOne(wasWatched ? 1500 : watcher != null ? 30000 : 5000);
            }
        }

        void Listen() {
            if (watcher != null || !Directory.Exists(dir)) return;
            try {
                var w = new FileSystemWatcher(dir, "*.req");
                w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite;
                FileSystemEventHandler hit = delegate { wake.Set(); };
                w.Created += hit; w.Changed += hit;
                w.Renamed += delegate { wake.Set(); };
                w.Error += delegate { watcher = null; w.Dispose(); wake.Set(); };
                w.EnableRaisingEvents = true;
                watcher = w;
            } catch (Exception ex) { Log.Write("link: watcher: " + ex.Message); }
        }

        /// <summary>One round: read the requests, carry them out, write the readings if somebody is looking or something changed.</summary>
        public void Tick() {
            var todo = new List<KeyValuePair<string, string>>();
            bool there = UserFiles.Run(delegate {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                foreach (string name in Names) {
                    string text = ReadSmall(Path.Combine(dir, name + ".req"));
                    string value; long at;
                    if (!Parse(text, out value, out at)) continue;
                    long last;
                    if (seen.TryGetValue(name, out last) && last == at) continue;
                    seen[name] = at;
                    if (at < started || Math.Abs(NowMs() - at) > FreshMs) continue;
                    todo.Add(new KeyValuePair<string, string>(name, value));
                }
            });
            if (!there) return;
            Listen();
            foreach (var r in todo) {
                if (r.Key == "watch") { watchedAt = NowMs(); continue; }
                error = "";
                bool ok = false;
                try { ok = Handle(r.Key, r.Value); }
                catch (Exception ex) { error = ex.Message; }
                doneName = r.Key; doneOk = ok && error.Length == 0; doneAt = NowMs();
                if (!ok && error.Length == 0) error = "not available: " + r.Key;
                Log.Write("panel: " + r.Key + " " + r.Value + (doneOk ? "" : " FAILED (" + error + ")"));
                changed = true;
            }
            bool on = watchedAt != 0 && NowMs() - watchedAt < WatchedMs;
            if (on != wasWatched) { wasWatched = on; changed = true; var h = Watched; if (h != null) h(on); }
            if (on) { int[] f = E.ReadFans(); if (f != null) { fans = f; E.NoteFanLevels(f); } }
            if (!changed && !(on && NowMs() - wroteAt > 1000)) return;
            changed = false;
            wroteAt = NowMs();
            string json = Json();
            UserFiles.Run(delegate { UserFiles.Replace(Path.Combine(dir, "readings.json"), json); });
        }

        static string ReadSmall(string path) {
            try {
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                    if (f.Length > 200) return null;
                    var b = new byte[200];
                    int n = f.Read(b, 0, b.Length);
                    return Encoding.ASCII.GetString(b, 0, n);
                }
            } catch (FileNotFoundException) { return null; }
            catch (IOException) { return null; }                  // being written this moment: the next round has it
            catch (UnauthorizedAccessException) { return null; }
        }

        public static bool Parse(string text, out string value, out long at) {
            value = null; at = 0;
            if (string.IsNullOrEmpty(text)) return false;
            string[] p = text.Trim().Split(' ');
            if (p.Length != 2 || p[0].Length == 0 || p[0].Length > 60) return false;
            foreach (char c in p[0]) if (!(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && c != ',') return false;
            if (!long.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out at)) return false;
            value = p[0];
            return true;
        }

        /// <summary>The quietest a curve may be at 30, 40, 50, 60, 70, 80 and 90 degrees. The panel gets the same numbers.</summary>
        public static readonly int[] Least = { 0, 0, 0, 20, 25, 30, 35 };

        /// <summary>One line for the trial's log.</summary>
        public string TrialLine() {
            SensorSnapshot s = snap ?? new SensorSnapshot();
            int[] f = E.RecentFanLevels(15);
            return "trial: " + Modes[E.ModeIndex] + ", fan " + FanName(E.S.Fan) + (E.GuardActive ? ", GUARD" : "") + ", cpu " + Num(E.CpuTemp) + " (" + E.CpuAge.ToString("0") + " s old) " + Num(s.CpuWatts) + " W, limits "
                + Num(s.Pl1) + "/" + Num(s.Pl2) + ", gpu " + Num(s.GpuTemp) + " " + Num(s.GpuWatts) + " W, budget " + E.CurrentTdp + ", fans asked " + E.AutoLevel1 + "/" + E.AutoLevel2 + "/"
                + Bios.ThirdFor(E.AutoLevel1, E.AutoLevel2, E.ModeByte) + ", read " + (f == null ? "?" : string.Join("/", f));
        }

        /// <summary>The complete list of what the panel can ask for. False = not a thing this laptop or this helper does.</summary>
        public bool Handle(string name, string v) {
            int n;
            switch (name) {
                case "mode":
                    n = Array.IndexOf(Modes, v);
                    if (n < 0 || n >= E.ModeCount) return false;
                    if (n >= 2 && double.IsNaN(E.CpuTemp)) { error = "this mode needs the processor temperature"; return false; }
                    E.SetMode(n, false);
                    return true;
                case "fan":
                    if (v == "auto") E.SetFan(FanMode.Auto, E.S.Fan1, E.S.Fan2, false);
                    else if (v == "curve") E.SetFan(FanMode.Custom, E.S.Fan1, E.S.Fan2, false);
                    else if (v == "max") E.SetFan(FanMode.Max, E.S.Fan1, E.S.Fan2, false);
                    else return false;
                    return true;
                case "curve": {
                    string[] p = v.Split(',');
                    if (p.Length != Engine.CurveTemps.Length) return false;
                    var lv = new int[p.Length];
                    for (int i = 0; i < p.Length; i++) {
                        if (!int.TryParse(p[i], NumberStyles.None, CultureInfo.InvariantCulture, out lv[i]) || lv[i] > 100) return false;
                        if (i > 0 && lv[i] < lv[i - 1]) return false;       // a curve that slows down as it gets hotter is a mistake
                    }
                    for (int i = 0; i < lv.Length; i++) if (lv[i] < Least[i]) { error = "too quiet at " + Engine.CurveTemps[i] + " degrees"; return false; }
                    E.SetCurve(lv, false);
                    return true;
                }
                case "light":
                    if (E.Light == null) return false;
                    if (v == "off") { E.SetLight(0, 0, false); return true; }
                    if (v == "windows") { E.SetLight(2, 0, false); return true; }
                    n = Array.IndexOf(Lights, v);
                    if (n < 0) return false;
                    E.SetLight(1, n, false);
                    return true;
                case "lightcolor": {
                    Rgb c;
                    if (E.Light == null || !Rgb.TryParse(v, out c)) return false;
                    E.SetLightColor(null, c);
                    return true;
                }
                case "lightlevel":
                    if (E.Light == null || !int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out n) || n > 100) return false;
                    E.SetLightLevel(n);
                    return true;
                case "graphics":
                    n = Array.IndexOf(Graphics, v);
                    return n >= 0 && E.SetGpuMode(n);
            }
            return false;
        }

        // ---------- readings ----------
        static string Num(double v) { return double.IsNaN(v) || double.IsInfinity(v) ? "null" : Math.Round(v, 1).ToString(CultureInfo.InvariantCulture); }
        static string Join(int[] v) { return string.Join(",", Array.ConvertAll(v, delegate(int x) { return x.ToString(CultureInfo.InvariantCulture); })); }
        static string Yes(bool b) { return b ? "true" : "false"; }
        static string Str(string s) {
            var sb = new StringBuilder("\"");
            foreach (char c in s ?? "") {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < ' ' || c > '~') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }
        [StructLayout(LayoutKind.Sequential)] struct MemoryStatus { public uint Length, Load; public ulong TotalPhys, AvailPhys, TotalCommit, AvailCommit, TotalVirtual, AvailVirtual, AvailExtended; }
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatus m);
        const double GB = 1073741824.0;
        /// <summary>Memory, and the limit Windows holds all programs to together (memory plus page file). A game that hits it closes.</summary>
        static string Memory() {
            var m = new MemoryStatus(); m.Length = (uint)Marshal.SizeOf(typeof(MemoryStatus));
            if (!GlobalMemoryStatusEx(ref m)) return "null";
            return "{\"used\":" + Num((m.TotalPhys - m.AvailPhys) / GB) + ",\"total\":" + Num(m.TotalPhys / GB) + ",\"promised\":" + Num((m.TotalCommit - m.AvailCommit) / GB) + ",\"limit\":" + Num(m.TotalCommit / GB) + "}";
        }
        static string FanName(FanMode m) { return m == FanMode.Auto ? "auto" : m == FanMode.Custom ? "curve" : m == FanMode.Max ? "max" : "manual"; }

        public string Json() {
            SensorSnapshot s = snap ?? new SensorSnapshot();
            var sb = new StringBuilder();
            sb.Append("{\"v\":1,\"at\":").Append(NowMs());
            sb.Append(",\"ready\":").Append(Yes(E.BiosOk && !E.ReadOnly));
            sb.Append(",\"mode\":").Append(Str(Modes[E.ModeIndex])).Append(",\"modes\":").Append(E.ModeCount);
            sb.Append(",\"budget\":").Append(E.CurrentTdp);
            sb.Append(",\"fan\":").Append(Str(FanName(E.S.Fan))).Append(",\"guard\":").Append(Yes(E.GuardActive)).Append(",\"hub\":").Append(Yes(Hub));
            sb.Append(",\"rpm\":[");
            if (fans != null) for (int i = 0; i < fans.Length; i++) sb.Append(i > 0 ? "," : "").Append(fans[i] * 100);
            sb.Append("],\"cpu\":{\"t\":").Append(Num(E.CpuTemp)).Append(",\"load\":").Append(Num(s.CpuLoad)).Append(",\"w\":").Append(Num(s.CpuWatts));
            sb.Append(",\"pl1\":").Append(Num(s.Pl1)).Append(",\"pl2\":").Append(Num(s.Pl2)).Append(",\"held\":").Append(Str(s.Throttle));
            sb.Append(",\"direct\":").Append(Yes(s.CpuFromDriver)).Append("}");
            sb.Append(",\"gpu\":{\"t\":").Append(Num(s.GpuTemp)).Append(",\"load\":").Append(Num(s.GpuLoad)).Append(",\"w\":").Append(Num(s.GpuWatts));
            sb.Append(",\"used\":").Append(Num(s.GpuMemUsed)).Append(",\"total\":").Append(Num(s.GpuMemTotal)).Append(",\"asleep\":").Append(Yes(s.GpuAsleep));
            sb.Append("}");
            sb.Append(",\"memory\":").Append(Memory());
            sb.Append(",\"curve\":{\"top\":").Append(E.P.Curve.Ceiling).Append(",\"least\":[").Append(Join(Least)).Append("],\"temps\":[").Append(Join(Engine.CurveTemps)).Append("],\"levels\":[").Append(Join(E.S.Cur.CurveLevels ?? E.VendorCurveAt(false))).Append("]}");
            sb.Append(",\"battery\":{\"on\":").Append(Yes(s.OnBattery)).Append(",\"pct\":").Append(s.BatteryPercent).Append("}");
            sb.Append(",\"light\":{\"there\":").Append(Yes(E.Light != null)).Append(",\"on\":").Append(E.S.Light).Append(",\"effect\":").Append(Str(Lights[Math.Max(0, Math.Min(3, E.S.LightEffect))]));
            sb.Append(",\"level\":").Append(E.S.LightLevel).Append(",\"color\":").Append(Str(E.LightColors.Length > 0 ? E.LightColors[0].Hex : "")).Append("}");
            sb.Append(",\"graphics\":{\"now\":").Append(Str(E.GpuMode >= 0 && E.GpuMode < 4 ? Graphics[E.GpuMode] : "")).Append(",\"next\":").Append(Str(E.GpuModePending >= 0 ? Graphics[E.GpuModePending] : "")).Append(",\"offered\":[");
            bool first = true;
            for (int i = 0; i < 4; i++) if (E.GpuModeOffered(i)) { sb.Append(first ? "" : ",").Append(Str(Graphics[i])); first = false; }
            sb.Append("]},\"done\":{\"name\":").Append(Str(doneName)).Append(",\"ok\":").Append(Yes(doneOk)).Append(",\"at\":").Append(doneAt).Append(",\"why\":").Append(Str(error)).Append("}}");
            return sb.ToString();
        }

        public void Dispose() {
            stop = true;
            wake.Set();
            if (worker != null) worker.Join(3000);
            FileSystemWatcher w = watcher; watcher = null; if (w != null) w.Dispose();
            // No readings file means no helper, so the panel does not show the last numbers as live ones.
            try { UserFiles.Run(delegate { File.Delete(Path.Combine(dir, "readings.json")); }); } catch { }
            UserFiles.Forget();
        }
    }
}
