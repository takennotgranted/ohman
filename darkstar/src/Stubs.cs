// SPDX-License-Identifier: GPL-3.0-or-later
// Darkstar helper: what stands in for the parts of Ohman that were left out. No updater: this helper never downloads
// anything, and a new version is installed by hand.
using System;

namespace Ohman {
    public sealed class Release { public string Tag, AssetUrl; public long Size; }
    public static class Update {
        public static bool CanReplace { get { return false; } }
        public static bool Newer(string a, string b) { return false; }
        public static Release Latest() { return null; }
        public static Release LatestOf(string repo, string asset) { return null; }
        public static bool Stage(Release r) { return false; }
        public static string Staged() { return null; }
        public static bool Swap(out string error) { error = "no updater in this build"; return false; }
        public static void Download(string url, string dest, long size) { throw new NotSupportedException("this helper downloads nothing; install PawnIO by hand"); }
    }
}

namespace Ohman {
    /// <summary>Ohman's overlay settings are part of its settings file, and their code names two things from the benchmark.</summary>
    static class FrameStats {
        public const int MinFor1 = int.MaxValue;
        public static double Quantile(double[] sorted, double q) { return double.NaN; }
    }
}
