// Download Guard - keeps Windows awake while something is downloading, then lets it sleep again.
// Author: Unmil
//
// Tray icon colours: grey = watching, green = download detected (PC kept awake),
//                    blue = manual keep-awake, orange = paused.
// Right-click the icon for options. Settings are saved in DownloadGuard.json next to the exe.
//
// Written in C# 5 so it compiles with the csc.exe that ships with .NET Framework 4.x (see build.bat).

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Download Guard")]
[assembly: AssemblyDescription("Keeps Windows awake while something is downloading")]
[assembly: AssemblyProduct("Download Guard")]
[assembly: AssemblyCompany("Unmil")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Unmil. MIT License.")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
[assembly: AssemblyInformationalVersion("1.0.0")]
[assembly: ComVisible(false)]

namespace DownloadGuard
{
    internal enum Mode { Auto, Timed, Always, Paused }

    internal static class Program
    {
        // Same name as the PowerShell version, so the two never run at the same time.
        private const string MutexName = "Local\\DownloadGuard_SingleInstance";

        [STAThread]
        private static void Main()
        {
            bool createdNew;
            using (var mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("Download Guard is already running - look for its icon near the clock.",
                        "Download Guard", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var app = new GuardContext())
                {
                    Application.Run(app);
                }
                mutex.ReleaseMutex();
            }
        }
    }

    internal static class Native
    {
        public const uint ES_CONTINUOUS = 0x80000000;
        public const uint ES_SYSTEM_REQUIRED = 0x00000001;
        public const uint ES_DISPLAY_REQUIRED = 0x00000002;

        [DllImport("kernel32.dll")]
        public static extern uint SetThreadExecutionState(uint esFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        public static extern bool DestroyIcon(IntPtr handle);
    }

    internal sealed class Settings
    {
        public int ThresholdKBps = 200;
        public bool KeepScreenOn = false;

        private static string FilePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DownloadGuard.json"); }
        }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                string json = File.ReadAllText(FilePath);
                Match m = Regex.Match(json, "\"ThresholdKBps\"\\s*:\\s*(\\d+)");
                if (m.Success) s.ThresholdKBps = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                m = Regex.Match(json, "\"KeepScreenOn\"\\s*:\\s*(true|false)", RegexOptions.IgnoreCase);
                if (m.Success) s.KeepScreenOn = m.Groups[1].Value.ToLowerInvariant() == "true";
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                string json = string.Format(CultureInfo.InvariantCulture,
                    "{{\r\n    \"ThresholdKBps\":  {0},\r\n    \"KeepScreenOn\":  {1}\r\n}}\r\n",
                    ThresholdKBps, KeepScreenOn ? "true" : "false");
                File.WriteAllText(FilePath, json);
            }
            catch { }
        }
    }

    internal sealed class GuardContext : ApplicationContext
    {
        private const double GraceMinutes = 3;   // stay awake this long after the download speed drops
        private const int SampleSeconds = 5;     // how often the network is checked
        private const int AvgSamples = 6;        // speed is averaged over 6 x 5 s = 30 s

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "DownloadGuard";

        private static readonly Regex VirtualAdapter =
            new Regex("Hyper-V|Virtual|VPN|TAP-|WireGuard|WAN Miniport|Bluetooth", RegexOptions.IgnoreCase);

        private readonly Settings cfg = Settings.Load();
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip menu;
        private readonly ToolStripMenuItem statusItem;
        private readonly List<ToolStripMenuItem> modeItems = new List<ToolStripMenuItem>();
        private readonly System.Windows.Forms.Timer timer;
        private readonly Icon iconWatching, iconAwake, iconManual, iconPaused;
        private readonly List<IntPtr> iconHandles = new List<IntPtr>();

        private Mode mode = Mode.Auto;
        private DateTime until;
        private int timedHours;
        private bool awake;
        private double speed;
        private DateTime lastBusy = DateTime.MinValue;
        private DateTime? busySince;
        private long lastRx;
        private DateTime lastTime;
        private readonly Queue<double> speeds = new Queue<double>();

        public GuardContext()
        {
            iconWatching = MakeIcon(Color.Gray);
            iconAwake = MakeIcon(Color.SeaGreen);
            iconManual = MakeIcon(Color.DodgerBlue);
            iconPaused = MakeIcon(Color.DarkOrange);

            lastRx = GetRxBytes();
            lastTime = DateTime.Now;

            // ---------------------------------------------------------- menu
            menu = new ContextMenuStrip();
            statusItem = new ToolStripMenuItem("Starting...") { Enabled = false };
            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());

            AddModeItem("Auto - stay awake while downloading", Mode.Auto, 0);
            AddModeItem("Keep awake for 1 hour", Mode.Timed, 1);
            AddModeItem("Keep awake for 2 hours", Mode.Timed, 2);
            AddModeItem("Keep awake for 4 hours", Mode.Timed, 4);
            AddModeItem("Keep awake until I turn it off", Mode.Always, 0);
            AddModeItem("Pause (normal sleep)", Mode.Paused, 0);
            menu.Items.Add(new ToolStripSeparator());

            var sens = new ToolStripMenuItem("Counts as downloading above...");
            foreach (int k in new[] { 100, 200, 500, 1024 })
            {
                var si = new ToolStripMenuItem(k >= 1024 ? "1 MB/s" : k + " KB/s");
                si.Tag = k;
                si.Checked = cfg.ThresholdKBps == k;
                si.Click += OnThresholdClick;
                sens.DropDownItems.Add(si);
            }
            menu.Items.Add(sens);

            var screenItem = new ToolStripMenuItem("Keep screen on too") { Checked = cfg.KeepScreenOn };
            screenItem.Click += delegate
            {
                cfg.KeepScreenOn = !cfg.KeepScreenOn;
                screenItem.Checked = cfg.KeepScreenOn;
                cfg.Save();
                SetAwake(awake);
            };
            menu.Items.Add(screenItem);

            var startupItem = new ToolStripMenuItem("Start with Windows") { Checked = IsStartupEnabled() };
            startupItem.Click += delegate
            {
                SetStartup(!IsStartupEnabled());
                startupItem.Checked = IsStartupEnabled();
            };
            menu.Items.Add(startupItem);

            menu.Items.Add(new ToolStripSeparator());
            var aboutItem = new ToolStripMenuItem("About");
            aboutItem.Click += delegate
            {
                string v = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
                MessageBox.Show("Download Guard " + v + "\n\nKeeps Windows awake while something is downloading, " +
                    "then lets it sleep again.\n\nBy Unmil - MIT License.", "About Download Guard",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            menu.Items.Add(aboutItem);
            var exitItem = new ToolStripMenuItem("Exit");
            exitItem.Click += delegate { ExitThread(); };
            menu.Items.Add(exitItem);

            // ---------------------------------------------------------- tray
            tray = new NotifyIcon
            {
                Icon = iconWatching,
                Text = "Download Guard",
                ContextMenuStrip = menu,
                Visible = true
            };
            tray.MouseDoubleClick += delegate { ShowNote("Download Guard", StatusText()); };

            timer = new System.Windows.Forms.Timer { Interval = SampleSeconds * 1000 };
            timer.Tick += delegate
            {
                try { Check(); } catch { }
            };
            timer.Start();

            UpdateTray();
            ShowNote("Download Guard is running",
                "Your PC stays awake while something downloads. Right-click the icon for options.");
        }

        // -------------------------------------------------------------- network speed
        private static long GetRxBytes()
        {
            long sum = 0;
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                if (n.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                // Skip virtual adapters so traffic isn't counted twice (VPN traffic still shows on the real adapter)
                if (VirtualAdapter.IsMatch(n.Description ?? "")) continue;
                try { sum += n.GetIPStatistics().BytesReceived; } catch { }
            }
            return sum;
        }

        private static string FormatSpeed(double kbps)
        {
            return kbps >= 1024
                ? string.Format(CultureInfo.CurrentCulture, "{0:N1} MB/s", kbps / 1024)
                : string.Format(CultureInfo.CurrentCulture, "{0:N0} KB/s", kbps);
        }

        // -------------------------------------------------------------- the check, every few seconds
        private void Check()
        {
            DateTime now = DateTime.Now;
            long rx = GetRxBytes();
            double secs = Math.Max(1, (now - lastTime).TotalSeconds);
            long delta = rx - lastRx;
            if (delta < 0) delta = 0;                 // adapter reconnected - counters reset
            lastRx = rx;
            lastTime = now;
            speeds.Enqueue(delta / 1024.0 / secs);
            while (speeds.Count > AvgSamples) speeds.Dequeue();
            speed = speeds.Average();

            if (speed >= cfg.ThresholdKBps)
            {
                lastBusy = now;
                if (!busySince.HasValue) busySince = now;
            }

            bool want = false;
            switch (mode)
            {
                case Mode.Paused: want = false; break;
                case Mode.Always: want = true; break;
                case Mode.Timed:
                    if (now < until) want = true;
                    else
                    {
                        mode = Mode.Auto;
                        ShowNote("Download Guard", "Timer ended - back to watching downloads.");
                    }
                    break;
            }
            if (mode == Mode.Auto)
            {
                want = (now - lastBusy).TotalMinutes < GraceMinutes;
                if (!want && busySince.HasValue)
                {
                    if ((lastBusy - busySince.Value).TotalMinutes >= 1)
                        ShowNote("Downloads finished", "Network is quiet. Your PC can sleep normally again.");
                    busySince = null;
                }
            }
            SetAwake(want);
            UpdateTray();
        }

        private void SetAwake(bool on)
        {
            uint flags = Native.ES_CONTINUOUS;
            if (on)
            {
                flags |= Native.ES_SYSTEM_REQUIRED;
                if (cfg.KeepScreenOn) flags |= Native.ES_DISPLAY_REQUIRED;
            }
            Native.SetThreadExecutionState(flags);
            awake = on;
        }

        // -------------------------------------------------------------- UI
        private string StatusText()
        {
            switch (mode)
            {
                case Mode.Paused: return "Paused - normal sleep";
                case Mode.Always: return "Keeping awake until turned off";
                case Mode.Timed: return "Keeping awake until " + until.ToString("HH:mm", CultureInfo.CurrentCulture);
                default:
                    return awake
                        ? "Download detected (" + FormatSpeed(speed) + ") - awake"
                        : "Watching - " + FormatSpeed(speed);
            }
        }

        private void UpdateTray()
        {
            switch (mode)
            {
                case Mode.Paused: tray.Icon = iconPaused; break;
                case Mode.Auto: tray.Icon = awake ? iconAwake : iconWatching; break;
                default: tray.Icon = iconManual; break;
            }
            string t = "Download Guard: " + StatusText();
            tray.Text = t.Length > 63 ? t.Substring(0, 63) : t;
            statusItem.Text = StatusText();
            foreach (ToolStripMenuItem m in modeItems)
            {
                var tag = (Tuple<Mode, int>)m.Tag;
                m.Checked = tag.Item1 == mode && (mode != Mode.Timed || tag.Item2 == timedHours);
            }
        }

        private void AddModeItem(string text, Mode m, int hours)
        {
            var item = new ToolStripMenuItem(text) { Tag = Tuple.Create(m, hours) };
            item.Click += delegate
            {
                mode = m;
                if (m == Mode.Timed)
                {
                    timedHours = hours;
                    until = DateTime.Now.AddHours(hours);
                }
                try { Check(); } catch { }
                ShowNote("Download Guard", StatusText());
            };
            menu.Items.Add(item);
            modeItems.Add(item);
        }

        private void OnThresholdClick(object sender, EventArgs e)
        {
            var clicked = (ToolStripMenuItem)sender;
            cfg.ThresholdKBps = (int)clicked.Tag;
            cfg.Save();
            foreach (ToolStripItem x in clicked.Owner.Items)
            {
                var mi = x as ToolStripMenuItem;
                if (mi != null) mi.Checked = (int)mi.Tag == cfg.ThresholdKBps;
            }
        }

        private void ShowNote(string title, string text)
        {
            tray.ShowBalloonTip(4000, title, text, ToolTipIcon.Info);
        }

        private Icon MakeIcon(Color color)
        {
            using (var bmp = new Bitmap(16, 16))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (var brush = new SolidBrush(color))
                using (var pen = new Pen(Color.White, 2))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    g.FillEllipse(brush, 0, 0, 15, 15);
                    g.DrawLine(pen, 8, 3, 8, 11);     // down arrow
                    g.DrawLine(pen, 4, 8, 8, 12);
                    g.DrawLine(pen, 12, 8, 8, 12);
                }
                IntPtr h = bmp.GetHicon();
                iconHandles.Add(h);
                return Icon.FromHandle(h);
            }
        }

        // -------------------------------------------------------------- start with Windows (HKCU Run key)
        private static bool IsStartupEnabled()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
            {
                return k != null && k.GetValue(RunValue) != null;
            }
        }

        private static void SetStartup(bool enable)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (enable) k.SetValue(RunValue, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(RunValue, false);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not change the startup setting:\n" + ex.Message, "Download Guard",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // -------------------------------------------------------------- shutdown
        protected override void ExitThreadCore()
        {
            timer.Stop();
            Native.SetThreadExecutionState(Native.ES_CONTINUOUS);   // give sleep control back to Windows
            tray.Visible = false;
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                tray.Dispose();
                menu.Dispose();
                foreach (IntPtr h in iconHandles) Native.DestroyIcon(h);
                iconHandles.Clear();
            }
            base.Dispose(disposing);
        }
    }
}
