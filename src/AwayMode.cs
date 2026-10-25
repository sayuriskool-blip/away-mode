// AwayMode - "I'm leaving / I'm back" automation for this PC.
//   AwayMode.exe leave            Away: close listed apps, throttle the rest, power-save, headset 1-min timer, monitors off
//   AwayMode.exe leave light      Away Light: same, but closes nothing
//   AwayMode.exe leave --dry-run  Show what Away would do without changing anything
//   AwayMode.exe back             Undo everything (also triggered by physical keyboard/mouse input or unlocking)
//   AwayMode.exe status           Show current state
// Internal: watch (input watcher + keep-awake), resume (run at logon), headset-follow.
// Build with build.cmd (uses the .NET Framework compiler that ships with Windows).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AwayMode
{
    public class AppEntry
    {
        public string Name { get; set; }
        public List<string> Processes { get; set; }
        public string Shutdown { get; set; }   // optional polite-exit command line
        public string Relaunch { get; set; }   // command line run on Back ("" = don't relaunch)
    }

    public class Config
    {
        public int HeadsetLeaveMinutes { get; set; }
        public int GraceSeconds { get; set; }
        public int MouseThreshold { get; set; }
        public int CpuMaxPercent { get; set; }
        public bool DisableTurbo { get; set; }
        public int DisplayOffSeconds { get; set; }
        public bool LockOnLeave { get; set; }
        public bool RelaunchOnBack { get; set; }
        public bool Throttle { get; set; }
        public bool DetachDisplays { get; set; }
        public string WorkScheme { get; set; }
        public List<AppEntry> CloseApps { get; set; }
        public List<string> NeverThrottle { get; set; }
        public List<string> ProtectTree { get; set; }

        public Config()
        {
            HeadsetLeaveMinutes = 1; GraceSeconds = 8; MouseThreshold = 40;
            CpuMaxPercent = 99; DisableTurbo = true; DisplayOffSeconds = 60;
            RelaunchOnBack = true; Throttle = true; DetachDisplays = true;
            WorkScheme = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
            CloseApps = new List<AppEntry>(); NeverThrottle = new List<string>(); ProtectTree = new List<string>();
        }
    }

    public class ClosedApp { public string Name { get; set; } public string Relaunch { get; set; } }

    public class ThrottledProc
    {
        public int Pid { get; set; }
        public long Created { get; set; }
        public string Name { get; set; }
        public int Priority { get; set; }
        public bool Lowered { get; set; }
    }

    public class WinPos
    {
        public long Hwnd { get; set; }
        public int Pid { get; set; }
        public bool Max { get; set; }
        public bool Min { get; set; }
        public int Flags { get; set; }
        public int NL { get; set; } public int NT { get; set; } public int NR { get; set; } public int NB { get; set; }   // normal (restored) rect
        public int WL { get; set; } public int WT { get; set; } public int WR { get; set; } public int WB { get; set; }   // actual rect (keeps snapped layouts)
    }

    public class State
    {
        public string Mode { get; set; }
        public string Since { get; set; }
        public string OriginalScheme { get; set; }
        public bool DisplaysDetached { get; set; }
        public List<ClosedApp> Closed { get; set; }
        public List<ThrottledProc> Throttled { get; set; }
        public List<WinPos> Windows { get; set; }
        public State() { Closed = new List<ClosedApp>(); Throttled = new List<ThrottledProc>(); Windows = new List<WinPos>(); }
    }

    static class Program
    {
        public static readonly string Dir = AppDomain.CurrentDomain.BaseDirectory;
        public static Config Cfg;
        static string StatePath { get { return Path.Combine(Dir, "state.json"); } }
        static string LogPath { get { return Path.Combine(Dir, "away.log"); } }
        public const string BackEventName = "Local\\AwayMode.BackSignal";

        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
        [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);
        [DllImport("user32.dll")] static extern bool LockWorkStation();
        [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);

        [STAThread]
        static int Main(string[] args)
        {
            SetProcessDpiAwarenessContext(new IntPtr(-4));   // per-monitor v2: window coordinates in real pixels
            IntPtr h = GetStdHandle(-11);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) AttachConsole(-1);

            string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "status";
            bool light = args.Skip(1).Any(a => a.TrimStart('-').Equals("light", StringComparison.OrdinalIgnoreCase));
            bool dry = args.Any(a => a.TrimStart('-').Equals("dry-run", StringComparison.OrdinalIgnoreCase));
            try
            {
                Cfg = LoadConfig();
                switch (cmd)
                {
                    case "leave": return Locked(delegate { return Leave(light, dry); });
                    case "back": SignalWatcher(); return Locked(delegate { return Back("command"); });
                    case "status": return Status();
                    case "watch": return Watcher.Run();
                    case "resume": return File.Exists(StatePath) ? Watcher.Run() : 0;
                    case "headset-follow": return HeadsetFollow();
                    case "input-test":   // log which physical devices send input for N seconds; changes nothing
                        Watcher.TestOnly = true;
                        Cfg.GraceSeconds = 0;
                        int secs = args.Length > 1 ? int.Parse(args[1]) : 30;
                        Out("input-test for " + secs + "s");
                        Watcher.TestUntil = DateTime.Now.AddSeconds(secs);
                        return Watcher.Run();
                    default:
                        Out("Usage: AwayMode leave [light] [--dry-run] | back | status");
                        return 2;
                }
            }
            catch (Exception e) { Out("ERROR: " + e); return 1; }
        }

        // ---------- leave / back ----------

        static int Leave(bool light, bool dry)
        {
            State st = LoadState();
            bool already = st != null;
            if (st == null) st = new State();
            Out((dry ? "[dry run - nothing will change] " : "") + (already ? "Already away; applying " : "Leaving: ")
                + (light ? "Away Light" : "Away") + " mode");

            string active = Power.ActiveScheme();
            if (!already) st.OriginalScheme = (active == null || active == Power.AwayGuid) ? Cfg.WorkScheme : active;
            if (!dry) { Power.EnsureAwayScheme(Cfg); Power.SetActive(Power.AwayGuid); }
            Out("  power: Away plan (CPU max " + Cfg.CpuMaxPercent + "%" + (Cfg.DisableTurbo ? ", turbo off" : "")
                + ", display off after " + Cfg.DisplayOffSeconds + "s, never sleep); will restore " + Power.Name(st.OriginalScheme));

            if (!dry)
            {
                string r = Headset.SetInactive(Cfg.HeadsetLeaveMinutes);
                Out("  headset: auto-off " + Cfg.HeadsetLeaveMinutes + " min -> " + r);
            }
            else Out("  headset: would set auto-off to " + Cfg.HeadsetLeaveMinutes + " min");

            if (!light) CloseApps(st, dry);
            if (Cfg.Throttle) Throttler.Throttle(st, dry);
            if (dry)
            {
                if (Cfg.DetachDisplays) Out("  displays: would detach all but one of " + Displays.ActiveCount() + " (GPU can then idle)");
                return 0;
            }

            if (Cfg.DetachDisplays && !st.DisplaysDetached && Displays.ActiveCount() > 1)
            {
                st.Windows = WindowLayout.Capture();
                string r = Displays.DetachToOne();
                st.DisplaysDetached = r.StartsWith("kept");
                Out("  displays: " + r + (st.DisplaysDetached ? "; saved positions of " + st.Windows.Count + " windows" : ""));
            }

            st.Mode = (already && st.Mode == "full") ? "full" : (light ? "light" : "full");
            if (!already) st.Since = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            SaveState(st);

            StartSelf("watch");
            Out("  watcher: keeping PC awake; physical keyboard/mouse input after " + Cfg.GraceSeconds + "s runs Back");
            if (Cfg.LockOnLeave) LockWorkStation();
            Display.Off();
            Out("  monitors: off");
            return 0;
        }

        public static int Back(string reason)
        {
            State st = LoadState();
            Out(st != null ? "Back (" + reason + "), away since " + st.Since + " in " + (st.Mode == "light" ? "Away Light" : "Away") + " mode"
                           : "Back (" + reason + "): not in away mode; re-applying working settings");

            string dr = Displays.Restore();   // first, so screens come back as fast as possible
            if (dr != null)
            {
                Out("  displays: " + dr);
                if (st != null && st.Windows.Count > 0)
                {
                    Thread.Sleep(2000);
                    int n = WindowLayout.Restore(st.Windows);
                    Thread.Sleep(2500);   // Windows sometimes shuffles windows again once monitors finish waking
                    WindowLayout.Restore(st.Windows);
                    Out("  windows: restored " + n + " of " + st.Windows.Count + " to their places");
                }
            }

            string target = st != null && !string.IsNullOrEmpty(st.OriginalScheme) ? st.OriginalScheme : null;
            string active = Power.ActiveScheme();
            if (target == null && active == Power.AwayGuid) target = Cfg.WorkScheme;
            if (target != null)
            {
                if (!Power.Exists(target)) target = Cfg.WorkScheme;
                Power.SetActive(target);
                Out("  power: restored " + Power.Name(target));
            }

            string hr = Headset.SetInactive(0);
            bool online = Headset.Online();
            Out("  headset: auto-off never -> " + hr + (online ? "" : " (headset is off; will re-apply when it reconnects)"));
            if (!online) StartSelf("headset-follow");

            if (st != null)
            {
                Throttler.Restore(st);
                if (Cfg.RelaunchOnBack) foreach (var c in st.Closed)
                {
                    if (string.IsNullOrEmpty(c.Relaunch)) continue;
                    Out("  reopening " + c.Name + ": " + (StartCmd(c.Relaunch) ? "ok" : "not found"));
                }
                try { File.Delete(StatePath); } catch { }
            }
            Out("  done");
            return 0;
        }

        static int Status()
        {
            State st = LoadState();
            Out(st == null ? "Status: working (not away)" : "Status: " + (st.Mode == "light" ? "Away Light" : "Away") + " since " + st.Since
                + "; closed: " + (st.Closed.Count == 0 ? "none" : string.Join(", ", st.Closed.Select(c => c.Name)))
                + "; throttled processes: " + st.Throttled.Count);
            Out("  power plan: " + Power.Name(Power.ActiveScheme()));
            Out("  displays attached: " + Displays.ActiveCount());
            bool w; using (var m = new Mutex(false, Watcher.MutexName, out w)) { }
            Out("  watcher running: " + (!w));
            Out("  headset online: " + Headset.Online());
            return 0;
        }

        static void CloseApps(State st, bool dry)
        {
            int session = Process.GetCurrentProcess().SessionId;
            var pending = new List<Process>();
            foreach (var app in Cfg.CloseApps)
            {
                var procs = app.Processes.SelectMany(n => Process.GetProcessesByName(n)).Where(p => SafeSession(p) == session).ToList();
                if (procs.Count == 0) continue;
                Out("  " + (dry ? "would close " : "closing ") + app.Name + " (" + procs.Count + " processes)");
                if (dry) continue;
                if (!st.Closed.Any(c => c.Name == app.Name)) st.Closed.Add(new ClosedApp { Name = app.Name, Relaunch = app.Relaunch });
                if (!string.IsNullOrEmpty(app.Shutdown)) StartCmd(app.Shutdown);
                foreach (var p in procs) { try { if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); } catch { } }
                pending.AddRange(procs);
            }
            if (pending.Count == 0) { if (!dry) Out("  apps: nothing from the close list is running"); return; }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 6000 && pending.Any(p => !Exited(p))) Thread.Sleep(250);
            var failed = new HashSet<string>();
            foreach (var p in pending)
            {
                if (Exited(p)) continue;
                try { p.Kill(); } catch { failed.Add(p.ProcessName); }
            }
            if (failed.Count > 0) Out("  could not end (probably runs as admin): " + string.Join(", ", failed));
            Thread.Sleep(1500);
            foreach (var app in Cfg.CloseApps)
                if (st.Closed.Any(c => c.Name == app.Name) && app.Processes.Any(n => Process.GetProcessesByName(n).Any(p => SafeSession(p) == session)))
                    Out("  note: " + app.Name + " is running again (restarted by its service)");
        }

        // ---------- headset follow-up after Back ----------

        static int HeadsetFollow()
        {
            bool created;
            using (var m = new Mutex(true, "Local\\AwayMode.HeadsetFollow", out created))
            {
                if (!created) return 0;
                var until = DateTime.Now.AddHours(12);
                while (DateTime.Now < until)
                {
                    if (File.Exists(StatePath)) return 0;   // went away again
                    if (Headset.Online())
                    {
                        Thread.Sleep(3000);
                        Out("Headset reconnected: auto-off never -> " + Headset.SetInactive(0));
                        return 0;
                    }
                    Thread.Sleep(20000);
                }
            }
            return 0;
        }

        // ---------- helpers ----------

        static int Locked(Func<int> f)
        {
            using (var m = new Mutex(false, "Local\\AwayMode.Op"))
            {
                bool got = false;
                try { got = m.WaitOne(60000); } catch (AbandonedMutexException) { got = true; }
                try { return f(); } finally { if (got) m.ReleaseMutex(); }
            }
        }

        public static int LockedBack(string reason) { return Locked(delegate { return Back(reason); }); }

        static void SignalWatcher()
        {
            EventWaitHandle e;
            if (EventWaitHandle.TryOpenExisting(BackEventName, out e)) { e.Set(); e.Dispose(); Thread.Sleep(300); }
        }

        static void StartSelf(string arg)
        {
            // shell-execute so the child doesn't inherit our stdout (a caller reading our output would otherwise wait on the watcher)
            var psi = new ProcessStartInfo(Path.Combine(Dir, "AwayMode.exe"), arg) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Dir };
            Process.Start(psi);
        }

        public static bool StartCmd(string cmdline)
        {
            string exe, args;
            cmdline = cmdline.Trim();
            if (cmdline.StartsWith("\""))
            {
                int q = cmdline.IndexOf('"', 1);
                exe = cmdline.Substring(1, q - 1); args = cmdline.Substring(q + 1).Trim();
            }
            else
            {
                int s = cmdline.IndexOf(' ');
                exe = s < 0 ? cmdline : cmdline.Substring(0, s); args = s < 0 ? "" : cmdline.Substring(s + 1);
            }
            exe = Environment.ExpandEnvironmentVariables(exe);
            if (!File.Exists(exe)) return false;
            try
            {
                Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) });
                return true;
            }
            catch { return false; }
        }

        static bool Exited(Process p) { try { return p.HasExited; } catch { return false; } }
        static int SafeSession(Process p) { try { return p.SessionId; } catch { return -1; } }

        static Config LoadConfig()
        {
            string p = Path.Combine(Dir, "config.json");
            if (!File.Exists(p)) return new Config();
            return new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(p));
        }

        static State LoadState()
        {
            try { return File.Exists(StatePath) ? new JavaScriptSerializer().Deserialize<State>(File.ReadAllText(StatePath)) : null; }
            catch { return null; }
        }

        static void SaveState(State st) { File.WriteAllText(StatePath, new JavaScriptSerializer().Serialize(st)); }

        static readonly object LogLock = new object();
        public static void Out(string s)
        {
            lock (LogLock)
            {
                try { Console.WriteLine(s); } catch { }
                try
                {
                    var fi = new FileInfo(LogPath);
                    if (fi.Exists && fi.Length > 512 * 1024) File.Delete(LogPath);
                    File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + s + Environment.NewLine);
                }
                catch { }
            }
        }
    }

    // ---------- power plans (powercfg) ----------

    static class Power
    {
        public const string AwayGuid = "4a7a7a00-a11a-4c0d-9e00-a3a7f0e1b001";
        const string Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";
        const string BoostMode = "be337238-0d82-4146-a960-4f3749d470c7";

        static string Run(string args)
        {
            var psi = new ProcessStartInfo("powercfg.exe", args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit(15000);
                return o;
            }
        }

        public static string ActiveScheme()
        {
            var m = Regex.Match(Run("/getactivescheme"), "[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}");
            return m.Success ? m.Value.ToLowerInvariant() : null;
        }

        public static bool Exists(string guid) { return guid != null && Run("/list").ToLowerInvariant().Contains(guid.ToLowerInvariant()); }

        public static string Name(string guid)
        {
            if (guid == null) return "(unknown)";
            var m = Regex.Match(Run("/list"), Regex.Escape(guid) + @"\s+\(([^)]*\)?)\)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : guid;
        }

        public static void EnsureAwayScheme(Config c)
        {
            if (!Exists(AwayGuid)) Run("/duplicatescheme " + Balanced + " " + AwayGuid);
            Run("/changename " + AwayGuid + " \"Away (auto)\" \"Created by AwayMode (C:\\Users\\PC\\AwayMode). Active only while away.\"");
            Run("/setacvalueindex " + AwayGuid + " SUB_PROCESSOR PROCTHROTTLEMAX " + c.CpuMaxPercent);
            Run("/setacvalueindex " + AwayGuid + " SUB_PROCESSOR " + BoostMode + " " + (c.DisableTurbo ? 0 : 2));
            Run("/setacvalueindex " + AwayGuid + " SUB_VIDEO VIDEOIDLE " + c.DisplayOffSeconds);
            Run("/setacvalueindex " + AwayGuid + " SUB_SLEEP STANDBYIDLE 0");
            Run("/setacvalueindex " + AwayGuid + " SUB_SLEEP HIBERNATEIDLE 0");
        }

        public static void SetActive(string guid) { Run("/setactive " + guid); }
    }

    // ---------- headset (HeadsetControl) ----------

    static class Headset
    {
        static string Run(string args)
        {
            string exe = Path.Combine(Program.Dir, "bin", "headsetcontrol.exe");
            if (!File.Exists(exe)) return "";
            var psi = new ProcessStartInfo(exe, args + " -o json") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit(10000);
                return o;
            }
        }

        public static string SetInactive(int minutes)
        {
            string o = Run("-i " + minutes);
            if (o == "") return "HeadsetControl missing";
            return Regex.IsMatch(o, "\"capability\":\\s*\"CAP_INACTIVE_TIME\"[^}]*\"status\":\\s*\"success\"") ? "ok" : "failed";
        }

        public static bool Online()
        {
            string o = Run("-b");
            return Regex.IsMatch(o, "\"status\":\\s*\"BATTERY_(AVAILABLE|CHARGING)\"");
        }
    }

    // ---------- display topology: detach all but one display so the GPU can drop to idle clocks ----------

    static class Displays
    {
        [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint np, byte[] paths, ref uint nm, byte[] modes, IntPtr topo);
        [DllImport("user32.dll")] static extern int SetDisplayConfig(uint np, byte[] paths, uint nm, byte[] modes, uint flags);
        const uint QDC_ONLY_ACTIVE = 2, SDC_APPLY = 0x80, SDC_SUPPLIED = 0x20, SDC_ALLOW_CHANGES = 0x400, SDC_SAVE_DB = 0x200, SDC_TOPOLOGY_EXTEND = 4;
        const int PATH = 72, MODE = 64;   // sizeof DISPLAYCONFIG_PATH_INFO / DISPLAYCONFIG_MODE_INFO, kept as raw bytes
        static string LayoutPath { get { return Path.Combine(Program.Dir, "layout.bin"); } }

        static bool Query(out uint np, out uint nm, out byte[] paths, out byte[] modes)
        {
            paths = modes = null;
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE, out np, out nm) != 0) return false;
            paths = new byte[np * PATH]; modes = new byte[nm * MODE];
            return QueryDisplayConfig(QDC_ONLY_ACTIVE, ref np, paths, ref nm, modes, IntPtr.Zero) == 0;
        }

        public static int ActiveCount()
        {
            uint np, nm; byte[] p, m;
            return Query(out np, out nm, out p, out m) ? (int)np : -1;
        }

        public static string DetachToOne()
        {
            uint np, nm; byte[] paths, modes;
            if (!Query(out np, out nm, out paths, out modes)) return "query failed";
            if (np <= 1) return "only one display attached";
            using (var w = new BinaryWriter(File.Create(LayoutPath)))
            { w.Write(np); w.Write(nm); w.Write(paths, 0, (int)np * PATH); w.Write(modes, 0, (int)nm * MODE); }

            // keep the lowest-refresh display (a 60 Hz one lets the GPU memory clock drop)
            int keep = 0; double best = double.MaxValue;
            for (int i = 0; i < np; i++)
            {
                uint num = BitConverter.ToUInt32(paths, i * PATH + 48), den = BitConverter.ToUInt32(paths, i * PATH + 52);
                double hz = den == 0 ? 1000 : (double)num / den;
                if (hz < best) { best = hz; keep = i; }
            }
            var one = new byte[PATH];
            Array.Copy(paths, keep * PATH, one, 0, PATH);
            uint srcMode = BitConverter.ToUInt32(one, 12);
            if (srcMode < nm) Array.Clear(modes, (int)srcMode * MODE + 28, 8);   // move it to 0,0 so it becomes primary
            int r = SetDisplayConfig(1, one, nm, modes, SDC_APPLY | SDC_SUPPLIED | SDC_ALLOW_CHANGES);
            if (r != 0) { File.Delete(LayoutPath); return "detach failed (" + r + ")"; }
            return "kept 1 of " + np + " attached (" + best.ToString("0") + " Hz one), others get no signal";
        }

        public static string Restore()
        {
            if (!File.Exists(LayoutPath)) return null;
            int r = -1;
            try
            {
                using (var rd = new BinaryReader(File.OpenRead(LayoutPath)))
                {
                    uint np = rd.ReadUInt32(), nm = rd.ReadUInt32();
                    byte[] paths = rd.ReadBytes((int)np * PATH), modes = rd.ReadBytes((int)nm * MODE);
                    r = SetDisplayConfig(np, paths, nm, modes, SDC_APPLY | SDC_SUPPLIED | SDC_ALLOW_CHANGES | SDC_SAVE_DB);
                }
            }
            catch { }
            string result = "restored saved layout";
            if (r != 0)   // e.g. after a reboot the saved adapter IDs are stale: fall back to Windows' remembered extended layout
            {
                r = SetDisplayConfig(0, null, 0, null, SDC_APPLY | SDC_TOPOLOGY_EXTEND);
                result = r == 0 ? "restored Windows' extended layout" : "restore failed (" + r + "); press Win+P and pick Extend";
            }
            try { File.Delete(LayoutPath); } catch { }
            return result + " (" + ActiveCount() + " displays)";
        }
    }

    static class WindowLayout
    {
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct WINDOWPLACEMENT { public int length, flags, showCmd; public POINT min, max; public RECT normal; }
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT p);
        [DllImport("user32.dll")] static extern bool SetWindowPlacement(IntPtr h, ref WINDOWPLACEMENT p);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);

        static readonly string[] SkipClasses = { "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Progman", "WorkerW" };

        public static List<WinPos> Capture()
        {
            var list = new List<WinPos>();
            EnumWindows(delegate (IntPtr h, IntPtr l)
            {
                int cloaked;
                if (!IsWindowVisible(h) || GetWindowTextLength(h) == 0) return true;
                if ((GetWindowLong(h, -20) & 0x80) != 0) return true;   // WS_EX_TOOLWINDOW
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;   // hidden UWP etc.
                var cls = new StringBuilder(64); GetClassName(h, cls, 64);
                if (SkipClasses.Contains(cls.ToString())) return true;
                var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)) };
                RECT r; int pid;
                if (!GetWindowPlacement(h, ref wp) || !GetWindowRect(h, out r)) return true;
                GetWindowThreadProcessId(h, out pid);
                list.Add(new WinPos { Hwnd = h.ToInt64(), Pid = pid, Max = IsZoomed(h), Min = IsIconic(h), Flags = wp.flags,
                    NL = wp.normal.L, NT = wp.normal.T, NR = wp.normal.R, NB = wp.normal.B, WL = r.L, WT = r.T, WR = r.R, WB = r.B });
                return true;
            }, IntPtr.Zero);
            return list;
        }

        public static int Restore(List<WinPos> saved)
        {
            int n = 0;
            IntPtr fg = GetForegroundWindow();
            foreach (var w in saved)
            {
                var h = new IntPtr(w.Hwnd); int pid; RECT cur;
                if (!IsWindow(h)) continue;
                GetWindowThreadProcessId(h, out pid);
                if (pid != w.Pid) continue;   // handle reused by another app
                if (GetWindowRect(h, out cur) && cur.L == w.WL && cur.T == w.WT && cur.R == w.WR && cur.B == w.WB
                    && IsZoomed(h) == w.Max && IsIconic(h) == w.Min) { n++; continue; }   // already in place
                var wp = new WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(WINDOWPLACEMENT)), flags = w.Flags,
                    normal = new RECT { L = w.NL, T = w.NT, R = w.NR, B = w.NB } };
                const uint NOZ_NOACT = 0x0004 | 0x0010;
                if (w.Min) { wp.showCmd = 7; SetWindowPlacement(h, ref wp); }   // SW_SHOWMINNOACTIVE
                else if (w.Max)
                {
                    if (IsZoomed(h)) ShowWindow(h, 4);   // un-maximize so it can move to its own monitor
                    wp.showCmd = 4; SetWindowPlacement(h, ref wp);
                    ShowWindow(h, 3);   // SW_MAXIMIZE on that monitor
                }
                else
                {
                    if (IsZoomed(h) || IsIconic(h)) ShowWindow(h, 4);   // SW_SHOWNOACTIVATE
                    wp.showCmd = 4; SetWindowPlacement(h, ref wp);
                    SetWindowPos(h, IntPtr.Zero, w.WL, w.WT, w.WR - w.WL, w.WB - w.WT, NOZ_NOACT);   // exact (snapped) rect
                }
                n++;
            }
            if (fg != IntPtr.Zero && GetForegroundWindow() != fg) SetForegroundWindow(fg);   // maximizing activates windows; give focus back
            return n;
        }
    }

    // ---------- monitors ----------

    static class Display
    {
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        public static void Off()
        {
            Thread.Sleep(500);
            using (var f = new Form()) SendMessage(f.Handle, 0x0112 /*WM_SYSCOMMAND*/, (IntPtr)0xF170 /*SC_MONITORPOWER*/, (IntPtr)2);
        }
    }

    // ---------- Efficiency mode / priority for background apps ----------

    static class Throttler
    {
        [StructLayout(LayoutKind.Sequential)] struct PPTS { public uint Version, ControlMask, StateMask; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32W
        {
            public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID;
            public uint th32ModuleID, cntThreads, th32ParentProcessID; public int pcPriClassBase; public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
        }
        [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint f, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr s, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr s, ref PROCESSENTRY32W e);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(int pid, out int session);
        [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long c, out long e, out long k, out long u);
        [DllImport("kernel32.dll")] static extern int GetPriorityClass(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool SetPriorityClass(IntPtr h, int c);
        [DllImport("kernel32.dll")] static extern bool SetProcessInformation(IntPtr h, int cls, ref PPTS i, int size);
        [DllImport("kernel32.dll")] static extern bool GetProcessInformation(IntPtr h, int cls, ref PPTS i, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, int f, StringBuilder s, ref int n);

        const uint QUERY_LIMITED = 0x1000, SET_INFO = 0x0200;
        const int NORMAL = 0x20, BELOW_NORMAL = 0x4000, PowerThrottling = 4;

        class P { public int Pid, Parent; public string Name; }

        static List<P> Snapshot()
        {
            var list = new List<P>();
            IntPtr s = CreateToolhelp32Snapshot(2, 0);
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W)) };
            if (Process32FirstW(s, ref e))
                do list.Add(new P { Pid = (int)e.th32ProcessID, Parent = (int)e.th32ParentProcessID, Name = Path.GetFileNameWithoutExtension(e.szExeFile).ToLowerInvariant() });
                while (Process32NextW(s, ref e));
            CloseHandle(s);
            return list;
        }

        public static void Throttle(State st, bool dry)
        {
            var procs = Snapshot();
            var never = new HashSet<string>(Program.Cfg.NeverThrottle.Select(n => n.ToLowerInvariant()));
            // protect whole process trees under e.g. Claude, so its shells/tools/MCP servers run at full speed
            var keep = new HashSet<int>(procs.Where(p => Program.Cfg.ProtectTree.Any(t => t.Equals(p.Name, StringComparison.OrdinalIgnoreCase))).Select(p => p.Pid));
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (var p in procs) if (!keep.Contains(p.Pid) && keep.Contains(p.Parent) && p.Pid != p.Parent) { keep.Add(p.Pid); grew = true; }
            }
            keep.Add(Process.GetCurrentProcess().Id);
            int session = Process.GetCurrentProcess().SessionId;
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
            int count = 0; var names = new SortedSet<string>();

            foreach (var p in procs)
            {
                int sid;
                if (keep.Contains(p.Pid) || never.Contains(p.Name)) continue;
                if (!ProcessIdToSessionId(p.Pid, out sid) || sid != session) continue;
                if (st.Throttled.Any(t => t.Pid == p.Pid)) continue;
                IntPtr h = OpenProcess(QUERY_LIMITED | SET_INFO, false, p.Pid);
                if (h == IntPtr.Zero) continue;
                try
                {
                    var sb = new StringBuilder(1024); int n = sb.Capacity;
                    if (!QueryFullProcessImageNameW(h, 0, sb, ref n)) continue;
                    if (sb.ToString().StartsWith(win, StringComparison.OrdinalIgnoreCase)) continue;   // Windows components
                    var cur = new PPTS { Version = 1 };
                    if (GetProcessInformation(h, PowerThrottling, ref cur, 12) && (cur.ControlMask & 1) != 0) continue; // app manages its own
                    long c, e2, k, u; GetProcessTimes(h, out c, out e2, out k, out u);
                    int pri = GetPriorityClass(h);
                    names.Add(p.Name); count++;
                    if (dry) continue;
                    var on = new PPTS { Version = 1, ControlMask = 1, StateMask = 1 };
                    if (!SetProcessInformation(h, PowerThrottling, ref on, 12)) continue;
                    bool lowered = pri == NORMAL && SetPriorityClass(h, BELOW_NORMAL);
                    st.Throttled.Add(new ThrottledProc { Pid = p.Pid, Created = c, Name = p.Name, Priority = pri, Lowered = lowered });
                }
                finally { CloseHandle(h); }
            }
            Program.Out("  efficiency mode " + (dry ? "would apply to " : "on for ") + count + " background processes: " + string.Join(", ", names));
        }

        public static void Restore(State st)
        {
            int n = 0;
            foreach (var t in st.Throttled)
            {
                IntPtr h = OpenProcess(QUERY_LIMITED | SET_INFO, false, t.Pid);
                if (h == IntPtr.Zero) continue;
                try
                {
                    long c, e, k, u;
                    if (!GetProcessTimes(h, out c, out e, out k, out u) || c != t.Created) continue;  // PID reused
                    var off = new PPTS { Version = 1, ControlMask = 0, StateMask = 0 };
                    SetProcessInformation(h, PowerThrottling, ref off, 12);
                    if (t.Lowered && GetPriorityClass(h) == BELOW_NORMAL) SetPriorityClass(h, t.Priority);
                    n++;
                }
                finally { CloseHandle(h); }
            }
            Program.Out("  efficiency mode: removed from " + n + " processes");
        }
    }

    // ---------- watcher: keep-awake + physical input / unlock => Back ----------

    class Watcher : NativeWindow, IDisposable
    {
        public const string MutexName = "Local\\AwayMode.Watcher";

        [StructLayout(LayoutKind.Sequential)] struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }
        [DllImport("user32.dll")] static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] d, uint n, uint size);
        [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr h, uint cmd, IntPtr data, ref uint size, uint headerSize);
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint f);
        [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(IntPtr h, int flags);
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint GetRawInputDeviceInfoW(IntPtr dev, uint cmd, StringBuilder data, ref uint size);

        const int WM_INPUT = 0x00FF, WM_WTSSESSION_CHANGE = 0x02B1, WTS_SESSION_UNLOCK = 8;
        public static bool TestOnly;   // input-test: log physical input, never run Back
        public static DateTime TestUntil;
        readonly Dictionary<IntPtr, string> deviceNames = new Dictionary<IntPtr, string>();
        readonly DateTime armedAt;
        readonly int headerSize = 8 + 2 * IntPtr.Size;
        bool armed, done;
        int moveAccum; DateTime lastMove = DateTime.MinValue;
        volatile bool backSignal;

        Watcher()
        {
            CreateHandle(new CreateParams());
            var devs = new[] {
                new RAWINPUTDEVICE { UsagePage = 1, Usage = 6, Flags = 0x100 /*INPUTSINK*/, Target = Handle },  // keyboard
                new RAWINPUTDEVICE { UsagePage = 1, Usage = 2, Flags = 0x100, Target = Handle } };              // mouse
            RegisterRawInputDevices(devs, 2, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE)));
            WTSRegisterSessionNotification(Handle, 0);
            armedAt = DateTime.Now.AddSeconds(Program.Cfg.GraceSeconds);
        }

        public static int Run()
        {
            bool created;
            using (var m = new Mutex(true, MutexName, out created))
            {
                if (!created) return 0;
                using (var ev = new EventWaitHandle(false, EventResetMode.AutoReset, Program.BackEventName))
                using (var w = new Watcher())
                {
                    SetThreadExecutionState(0x80000000 | 0x1);   // ES_CONTINUOUS | ES_SYSTEM_REQUIRED: no idle sleep while away
                    ThreadPool.RegisterWaitForSingleObject(ev, delegate { w.backSignal = true; }, null, -1, true);
                    var timer = new System.Windows.Forms.Timer { Interval = 1000 };
                    timer.Tick += delegate { w.Tick(); };
                    timer.Start();
                    Application.Run();
                    SetThreadExecutionState(0x80000000);
                }
            }
            return 0;
        }

        void Tick()
        {
            if (done) return;
            if (TestOnly)
            {
                armed = true;
                if (DateTime.Now >= TestUntil) Finish(null);
                return;
            }
            if (backSignal || !File.Exists(Path.Combine(Program.Dir, "state.json"))) { Finish(null); return; }
            if (!armed && DateTime.Now >= armedAt)
            {
                armed = true;
                SendMessage(Handle, 0x0112, (IntPtr)0xF170, (IntPtr)2);   // re-blank in case leaving jostled the mouse
            }
        }

        string DeviceName(IntPtr dev)
        {
            string n;
            if (deviceNames.TryGetValue(dev, out n)) return n;
            uint size = 512; var sb = new StringBuilder(512);
            GetRawInputDeviceInfoW(dev, 0x20000007 /*RIDI_DEVICENAME*/, sb, ref size);
            var m = Regex.Match(sb.ToString(), @"VID_[0-9A-F]{4}&PID_[0-9A-F]{4}", RegexOptions.IgnoreCase);
            n = m.Success ? m.Value.ToUpperInvariant() : sb.ToString();
            deviceNames[dev] = n;
            return n;
        }

        void Trigger(string reason, IntPtr dev)
        {
            reason += " on " + DeviceName(dev);
            if (TestOnly) { Program.Out("  input-test: " + reason); return; }
            Finish(reason);
        }

        void Finish(string backReason)
        {
            if (done) return;
            done = true;
            if (backReason != null) Program.LockedBack(backReason);
            Application.ExitThread();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_INPUT && armed && !done) HandleInput(m.LParam);
            else if (m.Msg == WM_WTSSESSION_CHANGE && (int)m.WParam == WTS_SESSION_UNLOCK && !done) Finish("unlocked");
            base.WndProc(ref m);
        }

        void HandleInput(IntPtr hRaw)
        {
            uint size = 0;
            GetRawInputData(hRaw, 0x10000003 /*RID_INPUT*/, IntPtr.Zero, ref size, (uint)headerSize);
            if (size == 0) return;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (GetRawInputData(hRaw, 0x10000003, buf, ref size, (uint)headerSize) != size) return;
                int type = Marshal.ReadInt32(buf, 0);
                IntPtr device = Marshal.ReadIntPtr(buf, 8);
                if (device == IntPtr.Zero) return;   // injected input (remote desktop, automation, dictation): ignore
                IntPtr d = buf + headerSize;
                if (type == 1)   // keyboard
                {
                    ushort flags = (ushort)Marshal.ReadInt16(d, 2);
                    if ((flags & 1) == 0) Trigger("key " + Marshal.ReadInt16(d, 6) + " pressed", device);
                }
                else if (type == 0)   // mouse
                {
                    ushort mflags = (ushort)Marshal.ReadInt16(d, 0);
                    ushort buttons = (ushort)Marshal.ReadInt16(d, 4);
                    if ((buttons & 0x0D55) != 0) { Trigger("mouse click/scroll", device); return; }   // any button down or wheel
                    if ((mflags & 1) != 0) return;   // absolute positioning device
                    var now = DateTime.Now;
                    if ((now - lastMove).TotalMilliseconds > 1000) moveAccum = 0;
                    lastMove = now;
                    moveAccum += Math.Abs(Marshal.ReadInt32(d, 12)) + Math.Abs(Marshal.ReadInt32(d, 16));
                    if (moveAccum >= Program.Cfg.MouseThreshold) { Trigger("mouse moved " + moveAccum, device); moveAccum = 0; }
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        public void Dispose() { DestroyHandle(); }
    }
}
