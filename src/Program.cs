using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace EdgeProfileMonitor
{
    internal static class Program
    {
        private const string MutexName = @"Local\EdgeProfileMonitor.Single";
        public const string ShowEventName = @"Local\EdgeProfileMonitor.Show";

        [STAThread]
        private static void Main()
        {
            using (var mutex = new Mutex(true, MutexName, out bool first))
            {
                if (!first)
                {
                    // Already running: ask that copy to show its options window.
                    try { using (var ev = EventWaitHandle.OpenExisting(ShowEventName)) ev.Set(); } catch { }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new AppContext());
                GC.KeepAlive(mutex);
            }
        }
    }

    internal sealed class AppContext : ApplicationContext
    {
        public readonly Config Config = Config.Load();
        private readonly Watcher _watcher;
        private readonly NotifyIcon _tray;
        private readonly ToolStripMenuItem _pauseItem;
        private readonly Control _invoker = new Control();
        private readonly EventWaitHandle _showEvent;
        private OptionsForm _options;
        public static Icon AppIcon;

        public AppContext()
        {
            _invoker.CreateControl();
            try { AppIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { AppIcon = SystemIcons.Application; }

            _pauseItem = new ToolStripMenuItem("Paused", null, (s, e) => SetPaused(!Config.Paused));
            var menu = new ContextMenuStrip();
            menu.Items.Add("Options…", null, (s, e) => ShowOptions());
            menu.Items.Add(_pauseItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, (s, e) => ExitApp());

            _tray = new NotifyIcon { Icon = AppIcon, Text = "Edge Profile Monitor", ContextMenuStrip = menu };
            _tray.DoubleClick += (s, e) => ShowOptions();
            UpdateTray();

            _watcher = new Watcher(Config);
            _watcher.Start();

            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
            new Thread(() =>
            {
                while (true)
                {
                    try { _showEvent.WaitOne(); } catch { return; }
                    try { _invoker.BeginInvoke(new Action(ShowOptions)); } catch { return; }
                }
            }) { IsBackground = true }.Start();

            if (!Config.FirstRunDone)
            {
                Config.FirstRunDone = true;
                Config.Save();
                _invoker.BeginInvoke(new Action(ShowOptions));
            }
        }

        public void SetPaused(bool paused) { Config.Paused = paused; Config.Save(); UpdateTray(); _options?.RefreshState(); }
        public void SetTrayVisible(bool visible) { Config.ShowTrayIcon = visible; Config.Save(); UpdateTray(); }
        public void ForgetAll() { Config.Places.Clear(); Config.Save(); }

        private void UpdateTray()
        {
            _pauseItem.Checked = Config.Paused;
            _tray.Text = Config.Paused ? "Edge Profile Monitor (paused)" : "Edge Profile Monitor";
            _tray.Visible = Config.ShowTrayIcon;
        }

        public void ShowOptions()
        {
            if (_options == null || _options.IsDisposed) _options = new OptionsForm(this);
            _options.RefreshState();
            _options.Show();
            if (_options.WindowState == FormWindowState.Minimized) _options.WindowState = FormWindowState.Normal;
            _options.Activate();
        }

        public void ExitApp()
        {
            _watcher.Stop();
            Config.Save();
            _tray.Visible = false;
            _tray.Dispose();
            ExitThread();
        }
    }

    /// <summary>Watches Edge windows: remembers where each profile's window is and puts new ones there.</summary>
    internal sealed class Watcher
    {
        private sealed class Pending { public DateTime Created; public bool? Allowed; public SavedPlace Place; public bool MovedHidden; }

        private readonly Config _config;
        private readonly List<IntPtr> _hooks = new List<IntPtr>();
        private Native.WinEventProc _proc;                     // kept alive for the hooks
        private readonly HashSet<IntPtr> _known = new HashSet<IntPtr>();
        private readonly Dictionary<IntPtr, Pending> _pending = new Dictionary<IntPtr, Pending>();
        private readonly Dictionary<IntPtr, DateTime> _quietUntil = new Dictionary<IntPtr, DateTime>();
        private readonly List<DateTime> _created = new List<DateTime>();
        private readonly System.Windows.Forms.Timer _fast = new System.Windows.Forms.Timer { Interval = 10 };
        private readonly System.Windows.Forms.Timer _slow = new System.Windows.Forms.Timer { Interval = 1500 };
        private bool _dirty;

        public Watcher(Config config) { _config = config; }

        public void Start()
        {
            // Windows already open are left where they are.
            Native.EnumWindows((h, l) => { if (EdgeWindows.IsBrowserWindow(h, false)) _known.Add(h); return true; }, IntPtr.Zero);

            _proc = OnEvent;
            uint flags = Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS;
            _hooks.Add(Native.SetWinEventHook(Native.EVENT_OBJECT_CREATE, Native.EVENT_OBJECT_SHOW, IntPtr.Zero, _proc, 0, 0, flags));
            _hooks.Add(Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _proc, 0, 0, flags));
            _hooks.Add(Native.SetWinEventHook(Native.EVENT_SYSTEM_MOVESIZEEND, Native.EVENT_SYSTEM_MOVESIZEEND, IntPtr.Zero, _proc, 0, 0, flags));
            _hooks.Add(Native.SetWinEventHook(Native.EVENT_SYSTEM_MINIMIZEEND, Native.EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, _proc, 0, 0, flags));

            _fast.Tick += (s, e) => RetryPending();
            _slow.Tick += (s, e) => OnSlowTick();
            _slow.Start();
        }

        public void Stop()
        {
            foreach (var h in _hooks) if (h != IntPtr.Zero) Native.UnhookWinEvent(h);
            _hooks.Clear();
            _fast.Stop(); _slow.Stop();
            if (_dirty) _config.Save();
        }

        private void OnEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (idObject != Native.OBJID_WINDOW || idChild != 0 || hwnd == IntPtr.Zero) return;
            try
            {
                switch (evt)
                {
                    case Native.EVENT_OBJECT_CREATE:
                    case Native.EVENT_OBJECT_SHOW:
                        if (_known.Contains(hwnd))
                        {
                            if (_pending.ContainsKey(hwnd)) TryPlace(hwnd);   // shown: try again now
                            return;
                        }
                        if (!EdgeWindows.IsBrowserWindow(hwnd, evt == Native.EVENT_OBJECT_SHOW)) return;
                        OnNewWindow(hwnd);
                        break;

                    default:   // foreground / move-size end / restored from minimized
                        Capture(hwnd);
                        break;
                }
            }
            catch { /* never let a hook callback throw */ }
        }

        private void OnNewWindow(IntPtr hwnd)
        {
            _known.Add(hwnd);
            _quietUntil[hwnd] = DateTime.Now.AddSeconds(2);
            _pending[hwnd] = new Pending { Created = DateTime.Now };
            TryPlace(hwnd);
            if (_pending.Count > 0) _fast.Start();
        }

        private void TryPlace(IntPtr hwnd)
        {
            if (!_pending.TryGetValue(hwnd, out var p)) return;
            if (!Native.IsWindow(hwnd) || (DateTime.Now - p.Created).TotalSeconds > 3) { Finish(hwnd); return; }

            var aumid = Native.GetAppUserModelId(hwnd);
            if (string.IsNullOrEmpty(aumid)) return;     // Edge sets the profile's ID a moment later; retry

            if (p.Allowed == null)
            {
                var now = DateTime.Now;
                _created.RemoveAll(t => (now - t).TotalSeconds > 5);
                bool burst = _created.Any(t => (now - t).TotalMilliseconds < 1500);          // session restore
                _created.Add(now);
                bool dragging = (Native.GetAsyncKeyState(Native.VK_LBUTTON) & 0x8000) != 0;   // tab dragged out
                _config.Places.TryGetValue(aumid, out var place);
                p.Place = place;
                p.Allowed = !burst && !dragging && !_config.Paused && place != null;
            }
            if (p.Allowed != true) { Finish(hwnd); return; }

            if (!Native.IsWindowVisible(hwnd))
            {
                // Still hidden: move it now so Edge shows it on the right monitor to begin with.
                if (!p.MovedHidden) { EdgeWindows.MoveHidden(hwnd, p.Place); p.MovedHidden = true; }
                return;
            }

            // Shown: if Edge put it back (or we were too late), fix it now.
            EdgeWindows.Restore(hwnd, p.Place);
            Finish(hwnd);
        }

        private void Finish(IntPtr hwnd)
        {
            _pending.Remove(hwnd);
            _quietUntil[hwnd] = DateTime.Now.AddMilliseconds(800);
            if (_pending.Count == 0) _fast.Stop();
        }

        private void RetryPending()
        {
            foreach (var h in _pending.Keys.ToList()) TryPlace(h);
            if (_pending.Count == 0) _fast.Stop();
        }

        private void Capture(IntPtr hwnd)
        {
            if (_config.Paused || !EdgeWindows.IsBrowserWindow(hwnd)) return;
            if (_pending.ContainsKey(hwnd)) return;
            if (_quietUntil.TryGetValue(hwnd, out var until) && DateTime.Now < until) return;
            _known.Add(hwnd);

            var aumid = Native.GetAppUserModelId(hwnd);
            if (string.IsNullOrEmpty(aumid)) return;
            var place = EdgeWindows.Capture(hwnd);
            if (place == null) return;

            if (_config.Places.TryGetValue(aumid, out var old))
            {
                if (place.Label == null) place.Label = old.Label;
                if (old.Device == place.Device && old.Left == place.Left && old.Top == place.Top &&
                    old.Right == place.Right && old.Bottom == place.Bottom && old.Maximized == place.Maximized) return;
            }
            _config.Places[aumid] = place;
            _dirty = true;
        }

        private void OnSlowTick()
        {
            // Catch maximize/restore changes on the window in use, and save at most every 1.5 s.
            var fg = Native.GetForegroundWindow();
            if (fg != IntPtr.Zero) Capture(fg);
            if (_dirty) { _config.Save(); _dirty = false; }

            if (_known.Count > 200 || _quietUntil.Count > 200)
            {
                _known.RemoveWhere(h => !Native.IsWindow(h));
                foreach (var h in _quietUntil.Keys.Where(h => !Native.IsWindow(h)).ToList()) _quietUntil.Remove(h);
            }
        }
    }

    internal sealed class OptionsForm : Form
    {
        private readonly AppContext _app;
        private readonly CheckBox _paused, _startup, _tray;
        private readonly ListView _list;

        public OptionsForm(AppContext app)
        {
            _app = app;
            Text = "Edge Profile Monitor";
            Icon = AppContext.AppIcon;
            Font = new Font("Segoe UI", 9.5f);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(520, 400);
            MinimumSize = new Size(460, 360);
            AutoScaleMode = AutoScaleMode.Dpi;

            var intro = new Label
            {
                Dock = DockStyle.Top, Height = 62, Padding = new Padding(10, 10, 10, 0),
                Text = "Each Edge profile's new windows open on the monitor, and in the spot, where that profile's last window was. " +
                       "Move a profile's window where you want it once; it's remembered from then on."
            };

            _paused = new CheckBox { Text = "Paused", AutoSize = true };
            _startup = new CheckBox { Text = "Start with Windows", AutoSize = true };
            _tray = new CheckBox { Text = "Show icon in the system tray", AutoSize = true };
            var trayNote = new Label
            {
                AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(20, 0, 0, 6),
                Text = "With the tray icon hidden, run EdgeProfileMonitor.exe again to open this window."
            };
            var checks = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 100, FlowDirection = FlowDirection.TopDown, Padding = new Padding(10, 0, 10, 0) };
            checks.Controls.AddRange(new Control[] { _paused, _startup, _tray, trayNote });

            var listLabel = new Label { Text = "Remembered profiles:", Dock = DockStyle.Top, Height = 22, Padding = new Padding(10, 4, 10, 0) };
            _list = new ListView { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, HeaderStyle = ColumnHeaderStyle.Nonclickable };
            _list.Columns.Add("Profile", 200);
            _list.Columns.Add("Monitor", 120);
            _list.Columns.Add("Window", 120);
            var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 0, 10, 4) };
            listHost.Controls.Add(_list);

            var forget = new Button { Text = "Forget positions", Width = 130, Height = 30 };
            var exit = new Button { Text = "Exit program", Width = 110, Height = 30 };
            var close = new Button { Text = "Close", Width = 90, Height = 30 };
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(8, 6, 8, 0) };
            buttons.Controls.AddRange(new Control[] { forget, exit, close });

            Controls.Add(listHost);
            Controls.Add(listLabel);
            Controls.Add(checks);
            Controls.Add(intro);
            Controls.Add(buttons);

            _paused.CheckedChanged += (s, e) => { if (_paused.Checked != _app.Config.Paused) _app.SetPaused(_paused.Checked); };
            _startup.CheckedChanged += (s, e) => { try { if (Startup.Enabled != _startup.Checked) Startup.Enabled = _startup.Checked; } catch { } };
            _tray.CheckedChanged += (s, e) => { if (_tray.Checked != _app.Config.ShowTrayIcon) _app.SetTrayVisible(_tray.Checked); };
            forget.Click += (s, e) =>
            {
                if (MessageBox.Show(this, "Forget the saved position for every profile?", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                { _app.ForgetAll(); RefreshState(); }
            };
            exit.Click += (s, e) => { Close(); _app.ExitApp(); };
            close.Click += (s, e) => Close();
            Activated += (s, e) => RefreshState();
        }

        public void RefreshState()
        {
            _paused.Checked = _app.Config.Paused;
            try { _startup.Checked = Startup.Enabled; } catch { }
            _tray.Checked = _app.Config.ShowTrayIcon;

            _list.Items.Clear();
            var screens = Screen.AllScreens;
            foreach (var p in _app.Config.Places.Values.OrderBy(v => v.Label ?? "~"))
            {
                int i = Array.FindIndex(screens, s => s.DeviceName == p.Device);
                string monitor = i < 0 ? "not connected" : $"Monitor {i + 1}{(screens[i].Primary ? " (main)" : "")}";
                var item = new ListViewItem(p.Label ?? "Edge profile");
                item.SubItems.Add(monitor);
                item.SubItems.Add(p.Maximized ? "maximized" : $"{p.Right - p.Left}×{p.Bottom - p.Top}");
                _list.Items.Add(item);
            }
            if (_list.Items.Count == 0) _list.Items.Add(new ListViewItem("None yet: click into each profile's Edge window."));
        }
    }
}
