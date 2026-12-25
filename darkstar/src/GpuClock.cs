// SPDX-License-Identifier: GPL-3.0-or-later
// Darkstar helper: the graphics overclock OMEN Gaming Hub applies in Performance and Unleashed on this laptop
// (its log: "NvidiaOC.exe GPUOC;150;200"), set through NVIDIA's own nvml.dll instead of the hub's program.
// NOT YET TRIED ON THE LAPTOP. NVML may count memory at twice the clock other tools show, so +200 here may be only
// half of what the hub's +200 does. It is never more. To be measured in the trial before the number is changed.
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Ohman {
    sealed class GpuClock {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr LoadLibraryW(string path);
        [DllImport("nvml.dll")] static extern int nvmlInit_v2();
        [DllImport("nvml.dll")] static extern int nvmlShutdown();
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetGpcClkVfOffset(IntPtr device, out int mhz);
        [DllImport("nvml.dll")] static extern int nvmlDeviceSetGpcClkVfOffset(IntPtr device, int mhz);
        [DllImport("nvml.dll")] static extern int nvmlDeviceGetMemClkVfOffset(IntPtr device, out int mhz);
        [DllImport("nvml.dll")] static extern int nvmlDeviceSetMemClkVfOffset(IntPtr device, int mhz);

        public const int HubCore = 150, HubMem = 200;
        const int GiveUp = 3;

        readonly object sync = new object();
        readonly bool pretend;
        public int Core, Mem;                 // what is in place now, MHz
        bool known;
        int failures;
        DateTime checkedAt = DateTime.MinValue;

        public GpuClock(bool pretend) { this.pretend = pretend; }

        public static void Wanted(int mode, bool onBattery, out int core, out int mem) {
            bool fast = mode >= 2 && !onBattery;
            core = fast ? HubCore : 0;
            mem = fast ? HubMem : 0;
        }

        /// <summary>Bring the card to what the mode calls for. Cheap when nothing changed; looked at again once a minute,
        /// because a driver restart or a sleep drops the offsets. A sleeping card is left asleep.</summary>
        public void Follow(int mode, bool onBattery, bool asleep) {
            int core, mem;
            Wanted(mode, onBattery, out core, out mem);
            lock (sync) {
                if (asleep || failures >= GiveUp) return;
                if (known && core == Core && mem == Mem && (DateTime.UtcNow - checkedAt).TotalSeconds < 60) return;
                Set(core, mem);
            }
        }

        /// <summary>On exit: nothing is left overclocked with nobody watching it.</summary>
        public void Clear() { lock (sync) { if (Core != 0 || Mem != 0) Set(0, 0); } }

        void Set(int core, int mem) {
            checkedAt = DateTime.UtcNow;
            if (pretend) { Core = core; Mem = mem; known = true; return; }
            bool open = false;
            try {
                // by full path first, so the imports above can never bind to an nvml.dll left beside the exe
                if (LoadLibraryW(Path.Combine(Environment.SystemDirectory, "nvml.dll")) == IntPtr.Zero) throw new Exception("nvml.dll not found");
                Check(nvmlInit_v2(), "init"); open = true;
                IntPtr d;
                Check(nvmlDeviceGetHandleByIndex_v2(0, out d), "device");
                int c0, m0;
                Check(nvmlDeviceGetGpcClkVfOffset(d, out c0), "read core");
                Check(nvmlDeviceGetMemClkVfOffset(d, out m0), "read memory");
                if (c0 != core) Check(nvmlDeviceSetGpcClkVfOffset(d, core), "set core");
                if (m0 != mem) Check(nvmlDeviceSetMemClkVfOffset(d, mem), "set memory");
                if (c0 != core || m0 != mem) Log.Write("gpu clocks: core +" + core + ", memory +" + mem + " (were +" + c0 + " / +" + m0 + ")");
                Core = core; Mem = mem; known = true; failures = 0;
            } catch (Exception ex) {
                failures++;
                Log.Write("gpu clocks: " + ex.Message + (failures >= GiveUp ? "; not tried again until the next start" : ""));
            } finally { if (open) nvmlShutdown(); }
        }
        static void Check(int rc, string what) { if (rc != 0) throw new Exception(what + " answered " + rc); }
    }
}
