using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace EdgeProfileMonitor
{
    /// <summary>Where a profile's window last was.</summary>
    public sealed class SavedPlace
    {
        public string Device { get; set; }       // monitor, e.g. \\.\DISPLAY2
        public int Left { get; set; }
        public int Top { get; set; }
        public int Right { get; set; }
        public int Bottom { get; set; }
        public bool Maximized { get; set; }
        public string Label { get; set; }        // profile name guessed from the title, for display only
        public DateTime SavedAt { get; set; }
    }

    public sealed class Config
    {
        public bool Paused { get; set; }
        public bool ShowTrayIcon { get; set; } = true;
        public bool FirstRunDone { get; set; }
        public Dictionary<string, SavedPlace> Places { get; set; } = new Dictionary<string, SavedPlace>();

        public static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "EdgeProfileMonitor");
        private static string FilePath => Path.Combine(Dir, "config.json");

        public static Config Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var c = new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(FilePath, Encoding.UTF8));
                    if (c != null) { c.Places = c.Places ?? new Dictionary<string, SavedPlace>(); return c; }
                }
            }
            catch { }
            return new Config();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(this), new UTF8Encoding(false));
                if (File.Exists(FilePath)) File.Delete(FilePath);
                File.Move(tmp, FilePath);
            }
            catch { }
        }
    }

    internal static class Startup
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string Name = "EdgeProfileMonitor";

        public static bool Enabled
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k?.GetValue(Name) != null; }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (value) k.SetValue(Name, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(Name, false);
                }
            }
        }
    }

    internal static class EdgeWindows
    {
        private static readonly Dictionary<uint, bool> EdgePids = new Dictionary<uint, bool>();

        public static bool IsEdgeProcess(IntPtr hwnd)
        {
            Native.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return false;
            if (EdgePids.TryGetValue(pid, out var isEdge)) return isEdge;
            try { isEdge = string.Equals(Process.GetProcessById((int)pid).ProcessName, "msedge", StringComparison.OrdinalIgnoreCase); }
            catch { isEdge = false; }
            if (EdgePids.Count > 500) EdgePids.Clear();
            EdgePids[pid] = isEdge;
            return isEdge;
        }

        /// <summary>True for a normal, top-level Edge browser window (not menus, popups or tooltips).</summary>
        public static bool IsBrowserWindow(IntPtr hwnd, bool mustBeVisible = true)
        {
            if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;
            if (mustBeVisible && !Native.IsWindowVisible(hwnd)) return false;
            if (Native.GetAncestor(hwnd, Native.GA_ROOT) != hwnd) return false;
            if (Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero) return false;
            if (Native.ClassName(hwnd) != "Chrome_WidgetWin_1") return false;
            long style = Native.GetStyle(hwnd, Native.GWL_STYLE), ex = Native.GetStyle(hwnd, Native.GWL_EXSTYLE);
            if ((style & Native.WS_CHILD) != 0 || (style & Native.WS_THICKFRAME) == 0) return false;
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return false;
            return IsEdgeProcess(hwnd);
        }

        // Edge titles look like "Page - Work - Microsoft Edge" when several profiles exist.
        public static string GuessProfile(string title)
        {
            if (string.IsNullOrEmpty(title)) return null;
            var parts = title.Split(new[] { " - " }, StringSplitOptions.None);
            if (parts.Length >= 3 && parts[parts.Length - 1].Replace("\u200b", "").Contains("Edge"))
                return parts[parts.Length - 2].Trim();
            return null;
        }

        public static bool TryGetPlacement(IntPtr hwnd, out Native.WINDOWPLACEMENT wp)
        {
            wp = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf(typeof(Native.WINDOWPLACEMENT)) };
            return Native.GetWindowPlacement(hwnd, ref wp);
        }

        /// <summary>Records where this window is now. Returns null for minimized windows.</summary>
        public static SavedPlace Capture(IntPtr hwnd)
        {
            if (!TryGetPlacement(hwnd, out var wp) || wp.showCmd == Native.SW_SHOWMINIMIZED) return null;
            var r = wp.rcNormalPosition;
            return new SavedPlace
            {
                Device = Screen.FromHandle(hwnd).DeviceName,
                Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom,
                Maximized = wp.showCmd == Native.SW_SHOWMAXIMIZED,
                Label = GuessProfile(Native.Title(hwnd)),
                SavedAt = DateTime.Now
            };
        }

        private static Screen ScreenFor(SavedPlace p)
        {
            foreach (var s in Screen.AllScreens) if (s.DeviceName == p.Device) return s;
            return null;
        }

        /// <summary>The normal-size rectangle (workspace coordinates) to use on the saved monitor.</summary>
        private static System.Drawing.Rectangle TargetRect(SavedPlace p, Screen target)
        {
            var rect = new System.Drawing.Rectangle(p.Left, p.Top, p.Right - p.Left, p.Bottom - p.Top);
            var c = new System.Drawing.Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2);
            if (rect.Width > 0 && rect.Height > 0 && target.Bounds.Contains(c)) return rect;
            var area = target.WorkingArea;
            int w = Math.Min(rect.Width > 0 ? rect.Width : 1280, area.Width - 80);
            int h = Math.Min(rect.Height > 0 ? rect.Height : 900, area.Height - 80);
            return new System.Drawing.Rectangle(area.Left + 40, area.Top + 40, w, h);
        }

        /// <summary>
        /// Moves a window that Edge has created but not shown yet, so it appears on the right monitor
        /// in the first place. Nothing is shown or activated.
        /// </summary>
        public static bool MoveHidden(IntPtr hwnd, SavedPlace p)
        {
            var target = ScreenFor(p);
            if (target == null || Screen.FromHandle(hwnd).DeviceName == target.DeviceName) return false;
            var r = TargetRect(p, target);
            // Saved rectangles are workspace coordinates; SetWindowPos wants screen coordinates.
            var prim = Screen.PrimaryScreen;
            int dx = prim.WorkingArea.Left - prim.Bounds.Left, dy = prim.WorkingArea.Top - prim.Bounds.Top;
            return Native.SetWindowPos(hwnd, IntPtr.Zero, r.Left + dx, r.Top + dy, r.Width, r.Height,
                Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        }

        /// <summary>Puts a visible window back where the saved place says. Returns true if it moved.</summary>
        public static bool Restore(IntPtr hwnd, SavedPlace p)
        {
            var target = ScreenFor(p);
            if (target == null) return false;                                            // monitor not connected
            if (Screen.FromHandle(hwnd).DeviceName == target.DeviceName) return false;   // already there
            if (!TryGetPlacement(hwnd, out var wp) || wp.showCmd == Native.SW_SHOWMINIMIZED) return false;

            var rect = TargetRect(p, target);
            wp.rcNormalPosition = new Native.RECT { Left = rect.Left, Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom };
            wp.flags = 0;

            if (p.Maximized)
            {
                // One step: maximized straight onto the target monitor (no visible restore/re-maximize).
                wp.showCmd = Native.SW_SHOWMAXIMIZED;
                Native.SetWindowPlacement(hwnd, ref wp);
                if (Screen.FromHandle(hwnd).DeviceName == target.DeviceName) return true;
            }

            wp.showCmd = Native.SW_SHOWNORMAL;
            Native.SetWindowPlacement(hwnd, ref wp);
            if (p.Maximized) Native.ShowWindow(hwnd, Native.SW_MAXIMIZE);
            return true;
        }
    }
}
