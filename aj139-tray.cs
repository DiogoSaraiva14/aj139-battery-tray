// AJ139 V2 MC battery + DPI tray indicator (AJAZZ AJ139 V2 MC, 2.4G receiver VID A8A5 PID 2255).
// Read-only: listens to what the receiver sends on its vendor HID channel, never writes to the mouse.
// Build:  build.cmd            (C# 5 compiler that ships with Windows / .NET Framework 4)
// Usage:  AJ139Tray.exe        tray icon
//         AJ139Tray.exe --selftest
//         AJ139Tray.exe --watch [seconds]    (live readings on the console)
//         AJ139Tray.exe --toast              (test notification; also creates the Start Menu shortcut)
//         AJ139Tray.exe --preview <folder>   (PNG renders of icons and panel)
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

// load the DLLs we call from System32 only, never a copy planted next to the exe
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

// ---------------------------------------------------------------------------------------------
// Protocol + reader
// ---------------------------------------------------------------------------------------------
static class AjBattery {
  public static volatile int Level = -1;
  public static volatile string Status = "Starting";
  public static DateTime LastReport = DateTime.MinValue;
  static readonly object lk = new object();

  // FA status messages: [0] report id, [1] 0xAA magic, [2] 0xFA, [3] 0x00 periodic / 0xAE event, [5] sub-type
  // battery: sub-type 0x38, [10] = %. [10] agrees across both message types and read 100 after a full charge;
  // [4] (used before) is [10] + 11, or + 12 while the cable is connected: a checksum-like byte, not a second reading.
  public static int Parse(byte[] b, int n) {
    if (n >= 11 && b[1] == 0xAA && b[2] == 0xFA && b[5] == 0x38 && b[10] <= 100) return b[10];
    return -1;
  }

  // DPI button press: sub-type 0x0A, [10] = new stage, 1-based. Returns 0-based index or -1.
  public static int ParseDpiEvent(byte[] b, int n) {
    if (n >= 11 && b[1] == 0xAA && b[2] == 0xFA && b[5] == 0x0A && b[10] >= 1 && b[10] <= 8) return b[10] - 1;
    return -1;
  }

  public static volatile int Raw = -1;                 // latest reading as sent; Level is what we show
  public static volatile bool ReceiverPresent;
  // readings since the last charge. A full day of logs showed coarse plateaus (100, 90, ...) with short
  // load dips of 3-20 points that recover on the next report, so the shown level is the highest of the last
  // 12 reports (count, not time, so gaps in reporting don't matter) and only goes down, except for a charge:
  // two reports in a row 10 or more above it, or all 12 recent reports above it (a top-up). Drain is fitted over the discharge.
  static readonly List<KeyValuePair<DateTime, int>> hist = new List<KeyValuePair<DateTime, int>>();
  const int Window = 12, ChargeJump = 10, MaxHist = 3000;   // 3000 reports ~ 2 days

  // The mouse sends the DPI frame (also when it wakes from idle, with nobody pressing the button) and then a
  // status frame with [10] = 0x50 (80) whatever the real level is: 120 of 120 in the logs, true level 100..34.
  // It is a placeholder, so drop it. The DPI frame is sometimes missed: OnLevel covers that too.
  public static bool IsWakePlaceholder(int raw, DateTime now, DateTime lastDpiFrame) {
    return raw == 80 && now >= lastDpiFrame && (now - lastDpiFrame).TotalSeconds <= 2;
  }

  // [11] of a battery frame is 1 while the cable is connected (seen on 28 Nov: 0 -> 1 the moment the dead mouse was
  // plugged in, and the reports kept coming). Returns -1 for anything that is not a battery frame.
  public static int ParseCharging(byte[] b, int n) {
    if (n >= 12 && b[1] == 0xAA && b[2] == 0xFA && b[5] == 0x38 && b[10] <= 100) return b[11] == 1 ? 1 : 0;
    return -1;
  }

  public static volatile bool Charging;
  static int chgRun;                       // consecutive reports with the cable flag set
  // near empty the dips are real voltage sag, not load noise, and max-of-12 stayed at 7% on a mouse that died
  // (raw 2-8 for 15 h): below this use the median of the last few reports instead
  // (2nd discharge: with the limit at 15 the display sat at 18 for ~8 min while raw read 10-15, so it is 20)
  const int LowZone = 20, LowWindow = 5;

  static int Median(int count) {
    int[] v = new int[count];
    for (int i = 0; i < count; i++) v[i] = hist[hist.Count - count + i].Value;
    Array.Sort(v); return v[count / 2];
  }

  public static void OnLevel(int raw, DateTime now, bool charging = false) {
    lock (lk) {
      if (charging) {
        // while charging the reading is the charger-lifted voltage (0 -> 84 in 26 s, then flat 88-90 for 30 min), not a
        // state of charge: keep it out of the history and the shown level
        chgRun++; Charging = true; jumpRun = 0;
        // 28 Nov log: first 100 at 12:08, then 96/100/98/100 until steady from 12:14, so wait for FullReports in a row
        fullRun = raw >= 100 ? fullRun + 1 : 0;
        if (fullRun >= FullReports && !fullNotified) { fullNotified = fullPending = true; Log("charge reached 100"); }   // once per charge
      } else {
        // unplugged after a real charge (not a one-report cable touch): start a fresh discharge from this reading
        if (Charging) { Charging = false; fullNotified = false; fullRun = 0; if (chgRun >= 3) { hist.Clear(); Level = -1; } chgRun = 0; }
        // a placeholder whose DPI frame was missed can be the very first reading (24 Dec: 80 shown for 48 min at 43%)
        if (raw == 80 && hist.Count == 0 && !skipped80) { skipped80 = true; Log("battery raw " + raw + " held back"); return; }
        // one report 10 above is noise or recovery (16 Dec: 26 -> 36 for one reading); two in a row is a charge. A 100 is
        // taken at once: it is neither the placeholder nor noise in the logs (29 Dec: 3% stayed 6 min after a charge)
        jumpRun = Level >= 0 && raw >= Level + ChargeJump ? jumpRun + 1 : 0;
        if (jumpRun == 1 && raw < 100) { Raw = raw; LastReport = now; Log("battery raw " + raw + " shown " + Level); return; }
        if (jumpRun > 0) { hist.Clear(); jumpRun = 0; }              // charged: new discharge starts here
        hist.Add(new KeyValuePair<DateTime, int>(now, raw));
        if (hist.Count > MaxHist) hist.RemoveAt(0);
        int peak = -1, low = 101, k = Math.Min(Window, hist.Count);
        for (int i = hist.Count - k; i < hist.Count; i++) { peak = Math.Max(peak, hist[i].Value); low = Math.Min(low, hist[i].Value); }
        int cand = Level >= 0 && Level <= LowZone ? Median(Math.Min(LowWindow, hist.Count)) : peak;
        if (Level < 0 || hist.Count == 1) Level = raw;
        else if (k == Window && low > Level) {   // every recent report is higher: topped up
          Level = low; hist.RemoveRange(0, hist.Count - Window);
        }
        else if (cand < Level) Level = cand;     // only goes down between charges
      }
      Raw = raw; LastReport = now; Status = "OK";
    }
    Log("battery raw " + raw + " shown " + Level + (charging ? " charging" : ""));
  }

  // "charging reached 100" is reported once per charge; the tray polls TakeFull() to show the notification
  static bool fullNotified, fullPending;
  static int fullRun;                      // consecutive charging reports at 100
  const int FullReports = 3;
  static bool skipped80;
  static int jumpRun;                      // consecutive reports ChargeJump or more above the shown level
  public static bool TakeFull() { lock (lk) { bool f = fullPending; fullPending = false; return f; } }

  public static void ResetForTest() { lock (lk) { hist.Clear(); Level = -1; Charging = false; chgRun = 0; fullNotified = fullPending = false; fullRun = 0; skipped80 = false; jumpRun = 0; } }

  // rebuild the discharge history from our own log, so a restart (the PC restarts almost daily) keeps the time-left
  // estimate and the shown level, and does not repeat the full-charge alert
  public static void Replay(string logFile) {
    muted = true;
    try {
      List<string> files = RolledLogs(Path.GetDirectoryName(logFile));
      if (files.Count > 1) files.RemoveRange(0, files.Count - 1);
      files.Add(logFile);
      foreach (string f in files) {
        if (!File.Exists(f)) continue;
        foreach (string line in File.ReadAllLines(f)) {
          Match m = Regex.Match(line, @"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) battery raw (\d{1,3}) (?:shown -?\d+( charging)?|held back)$");
          DateTime t;
          if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out t))
            OnLevel(int.Parse(m.Groups[2].Value), t, m.Groups[3].Success);
        }
      }
    } catch (Exception) { }   // no history is fine
    finally { muted = false; TakeFull(); }
  }

  // %/hour of USE from a least-squares line over the readings since the last charge; -1 until 2 h of use
  // (the plateaus make anything shorter meaningless). The mouse only reports while awake, and the 2nd full discharge
  // (9 days on the clock, ~21 h of reports) showed gaps of 13-47 h with the level flat, so a gap over IdleGap counts
  // as no time: fitting over wall-clock time said -0.35 %/h (~285 h left) when the measured discharges ran at
  // 2-4 %/h of use. The drop gets faster below ~45%, so a straight line is optimistic: the panel says "up to".
  static readonly TimeSpan IdleGap = TimeSpan.FromMinutes(30);
  public static double DrainPerHour() {
    lock (lk) {
      int n = hist.Count;
      if (n < 10) return -1;
      double x = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
      for (int i = 0; i < n; i++) {
        if (i > 0) { TimeSpan g = hist[i].Key - hist[i - 1].Key; if (g > TimeSpan.Zero && g <= IdleGap) x += g.TotalHours; }
        sx += x; sy += hist[i].Value; sxx += x * x; sxy += x * hist[i].Value;
      }
      if (x < 2) return -1;
      double slope = (n * sxy - sx * sy) / (n * sxx - sx * sx);
      return slope < 0 ? -slope : -1;
    }
  }

  // --- DPI: stage values only arrive when the AJAZZ app asks; we keep the last copy we saw ---
  public static int[] DpiStages = new int[0];
  public static volatile int DpiActive = -1;
  public static DateTime DpiRead = DateTime.MinValue;
  public static DateTime DpiChanged = DateTime.MinValue;   // last DPI button press seen live
  public static string DpiCacheFile;

  // 00 AA 0E A5 xx .. [12]=stage count [13]=active stage (1-based) [14..]=stages, uint16 little-endian
  // [4] changes between replies (seen A1, 90), so it is not part of the header
  public static bool ParseDpi(byte[] b, int n, out int[] stages, out int active) {
    stages = null; active = -1;
    if (n < 16 || b[1] != 0xAA || b[2] != 0x0E || b[3] != 0xA5) return false;
    int count = b[12]; active = b[13] - 1;
    if (count < 1 || count > 8 || active < 0 || active >= count || n < 14 + 2 * count) return false;
    stages = new int[count];
    for (int i = 0; i < count; i++) {
      stages[i] = b[14 + 2 * i] | (b[15 + 2 * i] << 8);
      if (stages[i] < 50 || stages[i] > 50000) return false;
    }
    return true;
  }

  public static void OnDpi(int[] stages, int active, DateTime when) {
    lock (lk) { DpiStages = stages; DpiActive = active; DpiRead = when; }
    SaveDpiCache();
    Log("dpi stages " + string.Join(",", stages) + " active " + (active + 1));
  }

  public static void OnDpiEvent(int active, DateTime when) {
    bool changed;
    lock (lk) { changed = DpiActive != active; DpiActive = active; DpiChanged = when; }
    if (changed) SaveDpiCache();   // the frame also arrives on every wake: don't rewrite the file each time
    Log("dpi button -> stage " + (active + 1));
  }

  // small rolling log next to the exe, for diagnosing things that happen mid-game
  public static string LogFile;
  static readonly object logLock = new object();
  // Rolled logs are kept (LogKeep of them): a discharge takes ~9 days and 200 KB fills in ~2, and the old single
  // log.txt.old was overwritten by the next roll, which would have lost the first discharge.
  const int LogBytes = 200000, LogKeep = 5;
  static void RollLog() {
    string dir = Path.GetDirectoryName(LogFile);
    File.Move(LogFile, Path.Combine(dir, "log-" + DateTime.Now.ToString("yyyyMMdd-HHmmssfff") + ".txt"));
    List<string> rolled = RolledLogs(dir);
    for (int i = 0; i < rolled.Count - LogKeep; i++) File.Delete(rolled[i]);
  }

  // only names we generate, so a user's own log-something.txt is never deleted; oldest first
  static List<string> RolledLogs(string dir) {
    List<string> l = new List<string>(Directory.GetFiles(dir, "log-*.txt"));
    l.RemoveAll(f => !Regex.IsMatch(Path.GetFileName(f), @"^log-\d{8}-\d{9}\.txt$"));
    l.Sort(StringComparer.Ordinal);
    return l;
  }

  static bool muted;           // true while replaying old lines
  static string lastMsg;

  public static void Log(string msg) {
    if (LogFile == null || muted) return;
    try {
      lock (logLock) {
        // a fault that repeats every second would push all the kept logs out within hours; frames and readings are data
        if (msg == lastMsg && !msg.StartsWith("FA ") && !msg.StartsWith("battery ")) return;
        lastMsg = msg;
        FileInfo fi = new FileInfo(LogFile);
        if (fi.Exists && fi.Length > LogBytes) RollLog();
        File.AppendAllText(LogFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + msg + "\r\n");
      }
    } catch (Exception) { }
  }

  static void SaveDpiCache() {
    if (DpiCacheFile == null) return;
    try {
      lock (lk) {   // write aside and swap, so a power cut can't leave a half-written file
        string tmp = DpiCacheFile + ".tmp";
        File.WriteAllText(tmp, DpiRead.ToString("o") + "|" + DpiActive + "|" + string.Join(",", DpiStages));
        if (File.Exists(DpiCacheFile)) File.Replace(tmp, DpiCacheFile, null); else File.Move(tmp, DpiCacheFile);
      }
    } catch (Exception) { }
  }

  public static void LoadDpiCache() {
    try {
      string[] p = File.ReadAllText(DpiCacheFile).Split('|');
      int[] st = p[2].Length == 0 ? new int[0] : Array.ConvertAll(p[2].Split(','), int.Parse);
      lock (lk) { DpiRead = DateTime.Parse(p[0], null, DateTimeStyles.RoundtripKind); DpiActive = int.Parse(p[1]); DpiStages = st; }
    } catch (Exception) { }   // no cache yet
  }

  [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_List_Size(out int len, ref Guid g, string id, int flags);
  [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_List(ref Guid g, string id, char[] buf, int len, int flags);
  [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern SafeFileHandle CreateFile(string n, uint a, uint s, IntPtr sa, uint d, uint f, IntPtr t);

  static string FindPath() {
    Guid g = new Guid("4d1e55b2-f16f-11cf-88cb-001111000030"); int len;   // GUID_DEVINTERFACE_HID
    if (CM_Get_Device_Interface_List_Size(out len, ref g, null, 0) != 0 || len < 2) return null;
    char[] buf = new char[len];
    if (CM_Get_Device_Interface_List(ref g, null, buf, len, 0) != 0) return null;
    foreach (string p in new string(buf).Split('\0'))
      if (p.ToLowerInvariant().Contains("vid_a8a5&pid_2255&mi_02")) return p;
    return null;
  }

  static void Loop() {
    byte[] b = new byte[65];
    bool opened = false;
    while (true) {
      try {
        string path = FindPath();
        if (path == null) {
          if (ReceiverPresent) Log("receiver not found (unplugged?)");
          ReceiverPresent = false; opened = false; Status = "Receiver not plugged in"; Thread.Sleep(5000); continue;
        }
        ReceiverPresent = true;   // show the icon (and why) even if the open below fails
        SafeFileHandle h = CreateFile(path, 0x80000000 /*read only*/, 3, IntPtr.Zero, 3, 0x40000000 /*overlapped*/, IntPtr.Zero);
        if (h.IsInvalid) { Log("open failed, error " + Marshal.GetLastWin32Error()); h.Dispose(); Status = "Can't open the receiver"; Thread.Sleep(5000); continue; }
        if (!opened) Log("receiver opened");
        opened = true;
        if (Level < 0) Status = "Waiting for the first report";
        using (FileStream fs = new FileStream(h, FileAccess.Read, 65, true)) {
          while (true) {
            int n = fs.ReadAsync(b, 0, 65).Result;
            if (n == 0) throw new IOException("empty read");   // don't spin
            // raw status bytes 3..11 for the battery study (bytes 9-10 may be battery voltage)
            if (n >= 12 && b[1] == 0xAA && b[2] == 0xFA) Log("FA " + BitConverter.ToString(b, 3, 9).Replace("-", " "));
            int lvl = Parse(b, n);
            if (lvl >= 0) {
              DateTime now = DateTime.Now;
              if (IsWakePlaceholder(lvl, now, DpiChanged)) Log("ignored placeholder 80 after DPI frame");
              else OnLevel(lvl, now, ParseCharging(b, n) == 1);
            }
            int[] st; int act;
            if (ParseDpi(b, n, out st, out act)) OnDpi(st, act, DateTime.Now);
            int ev = ParseDpiEvent(b, n);
            if (ev >= 0) OnDpiEvent(ev, DateTime.Now);
          }
        }
      } catch (Exception ex) {
        // a read error alone isn't a disconnect: reopen; the next FindPath decides whether the receiver is gone
        Log("read error: " + ex.GetBaseException().Message);
        Thread.Sleep(1000);
      }
    }
  }

  public static void Start() { Thread t = new Thread(Loop); t.IsBackground = true; t.Start(); }
}

// ---------------------------------------------------------------------------------------------
// State snapshot + theme
// ---------------------------------------------------------------------------------------------
sealed class State {
  public int Level; public DateTime Last; public string Status; public double Drain; public bool Stale, Charging;
  public int[] Dpi; public int DpiActive; public DateTime DpiRead, DpiChanged;

  public static State Now() {
    State s = new State();
    s.Level = AjBattery.Level; s.Last = AjBattery.LastReport; s.Status = AjBattery.Status; s.Drain = AjBattery.DrainPerHour();
    s.Charging = AjBattery.Charging;
    s.Stale = (s.Level >= 0 || s.Charging) && (DateTime.Now - s.Last).TotalMinutes > 15;  // reports can pause for minutes while gaming
    s.Dpi = AjBattery.DpiStages; s.DpiActive = AjBattery.DpiActive; s.DpiRead = AjBattery.DpiRead; s.DpiChanged = AjBattery.DpiChanged;
    return s;
  }
}

sealed class Theme {
  public bool Light; public Color Bg, Fg, Sub, Track, Border, Low, Accent;

  public static Theme Make(bool light, Color accent) {
    Theme t = new Theme(); t.Light = light; t.Accent = accent;
    if (light) { t.Bg = Color.FromArgb(249, 249, 249); t.Fg = Color.FromArgb(26, 26, 26); t.Sub = Color.FromArgb(96, 96, 96); t.Track = Color.FromArgb(40, 0, 0, 0); t.Border = Color.FromArgb(229, 229, 229); t.Low = Color.FromArgb(196, 43, 28); }
    else       { t.Bg = Color.FromArgb(44, 44, 44); t.Fg = Color.White; t.Sub = Color.FromArgb(200, 200, 200); t.Track = Color.FromArgb(45, 255, 255, 255); t.Border = Color.FromArgb(70, 70, 70); t.Low = Color.FromArgb(255, 99, 71); }
    return t;
  }

  public static Theme Read() {
    bool light = false;
    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) {
      object v = k == null ? null : k.GetValue("SystemUsesLightTheme");
      light = v is int && (int)v == 1;
    }
    // Windows 11 uses a lighter accent shade on dark surfaces and a darker one on light surfaces
    Color accent = light ? Color.FromArgb(0, 95, 184) : Color.FromArgb(76, 194, 255);
    using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent")) {
      byte[] pal = k == null ? null : k.GetValue("AccentPalette") as byte[];
      int i = light ? 4 : 1;
      if (pal != null && pal.Length >= 32) accent = Color.FromArgb(pal[4 * i], pal[4 * i + 1], pal[4 * i + 2]);
    }
    return Make(light, accent);
  }
}

// ---------------------------------------------------------------------------------------------
// Drawing: tray icon + panel. Fonts are created once and reused.
// ---------------------------------------------------------------------------------------------
sealed class Painter : IDisposable {
  public const int FlyW = 320, FlyH = 248;
  public readonly float S;   // display scale
  public static readonly string IconFont = Pick("Segoe Fluent Icons", "Segoe MDL2 Assets");
  public static readonly string TextFont = Pick("Segoe UI Variable Text", "Segoe UI");
  public static readonly string DisplayFont = Pick("Segoe UI Variable Display", "Segoe UI");
  readonly Font fIcon, fTitle, fSmall, fVerdict, fBig, fLabel, fChip;

  public Painter(float scale) {
    S = scale;
    fIcon = new Font(IconFont, 16 * S, FontStyle.Regular, GraphicsUnit.Pixel);
    fTitle = new Font(TextFont, 10.5f, FontStyle.Bold);
    fSmall = new Font(TextFont, 9f);
    fVerdict = new Font(TextFont, 10f);
    fBig = new Font(DisplayFont, 26f, FontStyle.Bold);
    fLabel = new Font(TextFont, 9.5f, FontStyle.Bold);
    fChip = new Font(TextFont, 9f);
  }
  public void Dispose() { fIcon.Dispose(); fTitle.Dispose(); fSmall.Dispose(); fVerdict.Dispose(); fBig.Dispose(); fLabel.Dispose(); fChip.Dispose(); }
  public float Px(float v) { return v * S; }

  static string Pick(params string[] names) {
    foreach (string n in names) { try { using (new FontFamily(n)) return n; } catch (ArgumentException) { } }
    return "Segoe UI";
  }

  // --- tray icon: the battery number, readable at a glance ---
  static GraphicsPath TextPath(FontFamily fam, string text) {
    GraphicsPath p = new GraphicsPath();
    p.AddString(text, fam, (int)FontStyle.Bold, 100, PointF.Empty, StringFormat.GenericTypographic);
    return p;
  }

  // green (full) -> yellow (half) -> red (20% and below); darker shades so they stay readable on a light taskbar
  public static Color LevelColor(int lvl, bool light) {
    Color full = light ? Color.FromArgb(15, 123, 15) : Color.FromArgb(108, 203, 95);
    Color half = light ? Color.FromArgb(157, 93, 0) : Color.FromArgb(252, 225, 0);
    Color low  = light ? Color.FromArgb(196, 43, 28) : Color.FromArgb(255, 99, 71);
    if (lvl >= 50) return Lerp(half, full, (Math.Min(lvl, 100) - 50) / 50f);
    if (lvl > 20) return Lerp(low, half, (lvl - 20) / 30f);
    return low;
  }

  static Color Lerp(Color a, Color b, float t) {
    return Color.FromArgb((int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));
  }

  // charging: the percentage isn't meaningful on the cable, so the icon is a lightning bolt in the accent colour
  static Bitmap BoltIcon(int size, Theme th) {
    Bitmap bmp = new Bitmap(size, size);
    using (Graphics g = Graphics.FromImage(bmp))
    using (SolidBrush b = new SolidBrush(th.Accent)) {
      g.SmoothingMode = SmoothingMode.AntiAlias;
      float[] u = { 0.60f, 0.04f, 0.18f, 0.55f, 0.46f, 0.55f, 0.36f, 0.96f, 0.82f, 0.40f, 0.54f, 0.40f };
      PointF[] pts = new PointF[6];
      for (int i = 0; i < 6; i++) pts[i] = new PointF(u[2 * i] * size, u[2 * i + 1] * size);
      g.FillPolygon(b, pts);
    }
    return bmp;
  }

  public static Bitmap PercentIcon(int size, State st, Theme th) {
    if (st.Charging) return BoltIcon(size, th);
    Bitmap bmp = new Bitmap(size, size);
    using (Graphics g = Graphics.FromImage(bmp))
    using (FontFamily fam = new FontFamily(DisplayFont))
    using (GraphicsPath refPath = TextPath(fam, "88"))
    using (GraphicsPath p = TextPath(fam, st.Level < 0 ? "--" : st.Level.ToString())) {
      g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
      Color c = (st.Level < 0 || st.Stale) ? Color.FromArgb(130, th.Fg) : LevelColor(st.Level, th.Light);
      // scale from "88" so every number gets the same digit height; only "100" shrinks to fit the width
      RectangleF rf = refPath.GetBounds(), r = p.GetBounds();
      float k = Math.Min(size / rf.Height, size / r.Width);
      using (Matrix m = new Matrix()) {
        m.Translate((size - r.Width * k) / 2, (size - rf.Height * k) / 2); m.Scale(k, k); m.Translate(-r.X, -rf.Y);
        p.Transform(m);
      }
      using (SolidBrush b = new SolidBrush(c)) g.FillPath(b, p);
    }
    return bmp;
  }

  // --- panel ---
  static GraphicsPath Pill(float x, float y, float w, float h) {
    GraphicsPath p = new GraphicsPath();
    p.AddArc(x, y, h, h, 90, 180); p.AddArc(x + w - h, y, h, h, 270, 180); p.CloseFigure();
    return p;
  }

  static GraphicsPath RoundRect(float x, float y, float w, float h, float r) {
    GraphicsPath p = new GraphicsPath(); float d = 2 * r;
    p.AddArc(x, y, d, d, 180, 90); p.AddArc(x + w - d, y, d, d, 270, 90);
    p.AddArc(x + w - d, y + h - d, d, d, 0, 90); p.AddArc(x, y + h - d, d, d, 90, 90); p.CloseFigure();
    return p;
  }

  static string Ago(DateTime t) {
    int sec = Math.Max(0, (int)(DateTime.Now - t).TotalSeconds);   // the clock can move back
    if (sec < 60) return sec + " s ago";
    if (sec < 3600) return sec / 60 + " min ago";
    return Math.Round(sec / 3600.0, 1) + " h ago";
  }

  // coarse on purpose: the mouse only reports in steps
  static string Hours(double h) {
    if (h >= 36) return Math.Round(h / 24) + " days";
    return Math.Round(h) + " h";
  }

  const string Dot = "  ·  ";

  public void Draw(Graphics g, State st, Theme th) {
    g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
    g.Clear(th.Bg);
    float W = Px(FlyW), pad = Px(20);
    using (SolidBrush fg = new SolidBrush(th.Fg))
    using (SolidBrush sub = new SolidBrush(th.Sub))
    using (SolidBrush track = new SolidBrush(th.Track))
    using (StringFormat far = new StringFormat { Alignment = StringAlignment.Far }) {
      // header: mouse glyph, name, connection
      g.DrawString("", fIcon, fg, pad, Px(18));
      g.DrawString("AJ139 V2 MC", fTitle, fg, pad + Px(24), Px(15));
      string conn = st.Stale ? "No recent update" : st.Level >= 0 || st.Charging ? "2.4G receiver" : st.Status;
      g.DrawString(conn, fSmall, sub, new RectangleF(0, Px(17), W - pad, Px(20)), far);

      // big percentage + verdict
      string pct = st.Charging ? "Charging" : st.Level >= 0 ? "~" + st.Level + "%" : "--%";   // approximate: reported in coarse steps
      g.DrawString(pct, fBig, fg, pad - Px(3), Px(42));
      float pw = g.MeasureString(pct, fBig).Width;
      string verdict = st.Charging ? "" : st.Level < 0 ? "" : st.Stale ? "Last known" : st.Level <= 20 ? "Low - charge soon" : st.Level <= 50 ? "OK" : "Good";
      g.DrawString(verdict, fVerdict, sub, pad + pw - Px(4), Px(63));

      // bar
      float bx = pad, by = Px(104), bw = W - 2 * pad, bh = Px(4);
      using (GraphicsPath tp = Pill(bx, by, bw, bh)) g.FillPath(track, tp);
      if (st.Level > 0 && !st.Charging) {
        float fw = Math.Max(bh, bw * st.Level / 100f);
        Color col = st.Level <= 20 ? th.Low : st.Stale ? th.Sub : th.Accent;
        using (GraphicsPath bp = Pill(bx, by, fw, bh)) using (SolidBrush b = new SolidBrush(col)) g.FillPath(b, bp);
      }

      // details
      string l1 = st.Level >= 0 || st.Charging ? "Updated " + st.Last.ToString("HH:mm:ss") + Dot + Ago(st.Last) : "The mouse reports about once a minute";
      string l2 = st.Stale ? "No battery update for " + (int)(DateTime.Now - st.Last).TotalMinutes + " min - mouse asleep or off?" : st.Charging ? "Cable connected - the % isn't reliable while charging"
                : st.Drain > 0 ? "Up to " + Hours(st.Level / st.Drain) + " of use left" + Dot + "-" + st.Drain.ToString("0.0") + "%/h"
                : st.Level >= 0 ? "Time left: needs 2 h of use" : "";
      g.DrawString(l1, fSmall, sub, pad, Px(122));
      g.DrawString(l2, fSmall, sub, pad, Px(144));

      // DPI stages
      g.FillRectangle(track, pad, Px(176), W - 2 * pad, Math.Max(1f, S));
      g.DrawString("DPI", fLabel, fg, pad, Px(186));
      // the DPI frame is also sent when the mouse wakes from idle, so this is "seen", not necessarily "changed"
      string src = st.DpiChanged > st.DpiRead ? "seen on mouse " + st.DpiChanged.ToString("HH:mm")
                 : st.Dpi.Length > 0 ? "from AJAZZ app, " + st.DpiRead.ToString("dd MMM HH:mm") : "";
      g.DrawString(src, fSmall, sub, new RectangleF(0, Px(187), W - pad, Px(20)), far);
      if (st.Dpi.Length == 0) {
        string msg = st.DpiActive >= 0 ? "Stage " + (st.DpiActive + 1) + Dot + "open the AJAZZ app once to see the values"
                                       : "Open the AJAZZ app once and the stages show up here";
        g.DrawString(msg, fSmall, sub, pad, Px(212));
        return;
      }
      using (StringFormat cf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
      using (SolidBrush accent = new SolidBrush(th.Accent))
      using (SolidBrush onAccent = new SolidBrush(th.Light ? Color.White : Color.Black)) {
        float x = pad, y = Px(210), h = Px(24);
        for (int i = 0; i < st.Dpi.Length; i++) {
          string t = st.Dpi[i].ToString();
          float w = g.MeasureString(t, fChip).Width + Px(12);
          bool active = i == st.DpiActive;
          using (GraphicsPath cp = RoundRect(x, y, w, h, Px(4))) g.FillPath(active ? accent : track, cp);
          g.DrawString(t, fChip, active ? onAccent : fg, new RectangleF(x, y, w, h), cf);
          x += w + Px(6);
        }
      }
    }
  }
}

// ---------------------------------------------------------------------------------------------
// Windows plumbing
// ---------------------------------------------------------------------------------------------
static class Native {
  [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);
  [DllImport("kernel32.dll")] public static extern bool AttachConsole(int pid);
}

sealed class Flyout : Form {
  readonly Painter painter;
  public DateTime HiddenAt = DateTime.MinValue;

  public Flyout(Painter p) {
    painter = p;
    FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
    StartPosition = FormStartPosition.Manual; KeyPreview = true; DoubleBuffered = true;
    ClientSize = new Size((int)p.Px(Painter.FlyW), (int)p.Px(Painter.FlyH));
  }

  protected override CreateParams CreateParams {
    get { CreateParams cp = base.CreateParams; cp.ClassStyle |= 0x20000; /* CS_DROPSHADOW */ cp.ExStyle |= 0x80; /* WS_EX_TOOLWINDOW */ return cp; }
  }

  protected override void OnHandleCreated(EventArgs e) {
    base.OnHandleCreated(e);
    int v = 2; Native.DwmSetWindowAttribute(Handle, 33, ref v, 4);   // Windows 11 rounded corners
    ApplyBorder();
  }

  public void ApplyBorder() {
    if (!IsHandleCreated) return;
    Color c = TrayContext.Theme.Border; int v = c.R | (c.G << 8) | (c.B << 16);
    Native.DwmSetWindowAttribute(Handle, 34, ref v, 4);
  }

  protected override void OnPaint(PaintEventArgs e) { painter.Draw(e.Graphics, State.Now(), TrayContext.Theme); }
  protected override void OnPaintBackground(PaintEventArgs e) { }   // Draw() clears; avoids flicker
  protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Hide(); HiddenAt = DateTime.Now; }
  protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Hide(); base.OnKeyDown(e); }

  public void ShowNearCursor() {
    Point pos = Cursor.Position;
    Rectangle wa = Screen.FromPoint(pos).WorkingArea; int m = (int)painter.Px(12);
    Left = Math.Min(Math.Max(pos.X - Width / 2, wa.Left + m), wa.Right - Width - m);
    Top = wa.Bottom - Height - m;
    Show(); Activate(); Invalidate();
  }
}

sealed class TrayContext : ApplicationContext {
  public static Theme Theme = Theme.Read();
  readonly NotifyIcon tray = new NotifyIcon();
  readonly Painter painter;
  readonly Flyout fly;
  readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
  string shownKey;
  IntPtr hIcon = IntPtr.Zero;

  public TrayContext(float scale) {
    painter = new Painter(scale);
    fly = new Flyout(painter);
    ContextMenuStrip menu = new ContextMenuStrip();
    menu.Items.Add("Battery details", null, delegate { fly.ShowNearCursor(); });
    menu.Items.Add("-");
    menu.Items.Add("Exit", null, delegate { Quit(); });
    tray.ContextMenuStrip = menu;
    tray.MouseClick += delegate(object s, MouseEventArgs e) {
      if (e.Button != MouseButtons.Left) return;
      if (fly.Visible) { fly.Hide(); return; }
      double since = (DateTime.Now - fly.HiddenAt).TotalMilliseconds;
      if (since >= 0 && since < 300) return;   // this click just closed it
      fly.ShowNearCursor();
    };
    SystemEvents.UserPreferenceChanged += OnPreferenceChanged;   // theme / accent changes, no polling
    AjBattery.Start();
    Refresh();   // the icon only becomes visible once the receiver is found
    timer.Interval = 2000;
    timer.Tick += delegate { Refresh(); };
    timer.Start();
  }

  void OnPreferenceChanged(object s, UserPreferenceChangedEventArgs e) {
    if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.Color) return;
    Theme = Theme.Read(); shownKey = null; fly.ApplyBorder(); Refresh();
  }

  void Refresh() {
    bool present = AjBattery.ReceiverPresent;   // show the icon only while the AJAZZ receiver is plugged in
    if (tray.Visible != present) { tray.Visible = present; if (!present && fly.Visible) fly.Hide(); }
    if (!present) return;
    if (AjBattery.TakeFull()) {
      // the 12:08 balloon on 28 Nov was recorded by Windows but never shown, so also play a sound; the toast stays in
      // the notification centre until cleared, and the balloon is only the fallback if a toast can't be sent
      System.Media.SystemSounds.Asterisk.Play();
      if (!Toaster.Show("AJ139 V2 MC", "Fully charged - you can unplug the mouse."))
        tray.ShowBalloonTip(10000, "AJ139 V2 MC", "Fully charged - you can unplug the mouse.", ToolTipIcon.Info);
    }
    State st = State.Now();
    string key = st.Level + "|" + st.Stale + "|" + st.Charging + "|" + Theme.Light + "|" + Theme.Fg.ToArgb();
    if (key != shownKey) {
      using (Bitmap bmp = Painter.PercentIcon(SystemInformation.SmallIconSize.Width, st, Theme)) {
        IntPtr h = bmp.GetHicon();
        Icon old = tray.Icon;
        tray.Icon = Icon.FromHandle(h);
        if (old != null) old.Dispose();
        if (hIcon != IntPtr.Zero) Native.DestroyIcon(hIcon);
        hIcon = h;
      }
      shownKey = key;
    }
    string tip = st.Charging ? "AJ139 V2 MC: charging\nUpdated " + Math.Max(0, (int)(DateTime.Now - st.Last).TotalMinutes) + " min ago" : st.Level < 0 ? "AJ139 V2 MC\n" + st.Status : "AJ139 V2 MC: " + st.Level + "%\nUpdated " + Math.Max(0, (int)(DateTime.Now - st.Last).TotalMinutes) + " min ago";
    tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;   // NotifyIcon limit
    if (fly.Visible) fly.Invalidate();
  }

  void Quit() {
    timer.Stop();
    SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
    tray.Visible = false; tray.Dispose();
    if (hIcon != IntPtr.Zero) Native.DestroyIcon(hIcon);
    fly.Dispose(); painter.Dispose();
    ExitThread();
  }
}

// ---------------------------------------------------------------------------------------------
// Entry point, self-test, preview
// ---------------------------------------------------------------------------------------------
// Windows toast that stays in the notification centre until cleared (like WhatsApp or Vantage). Windows only accepts
// toasts from a desktop exe that has a Start Menu shortcut carrying its AppUserModelID, so Register() writes one.
// The WinRT types are loaded by name, so the plain .NET 4 compiler needs no SDK. A balloon tip is the fallback.
static class Toaster {
  const string Aumid = "AJ139BatteryTray";

  [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class CShellLink {}
  [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IShellLinkW {
    void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder f, int c, IntPtr fd, uint fl); void GetIDList(out IntPtr p); void SetIDList(IntPtr p);
    void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder f, int c); void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string d);
    void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder d, int c); void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string d);
    void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder a, int c); void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string a);
    void GetHotkey(out short h); void SetHotkey(short h); void GetShowCmd(out int s); void SetShowCmd(int s);
    void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder p, int c, out int i); void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string p, int i);
    void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string p, uint r); void Resolve(IntPtr h, uint f); void SetPath([MarshalAs(UnmanagedType.LPWStr)] string p);
  }
  [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
  interface IPropertyStore { void GetCount(out uint c); void GetAt(uint i, out PropKey k); void GetValue(ref PropKey k, out PropVar v); void SetValue(ref PropKey k, ref PropVar v); void Commit(); }
  [StructLayout(LayoutKind.Sequential, Pack = 4)] struct PropKey { public Guid fmtid; public uint pid; }
  // Size = a full PROPVARIANT on x64: PropVariantClear zeroes all 24 bytes
  [StructLayout(LayoutKind.Explicit, Size = 24)] struct PropVar { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public IntPtr p; }
  [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVar v);
  [DllImport("shell32.dll")] static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string id);

  public static void Register() {
    try {
      SetCurrentProcessExplicitAppUserModelID(Aumid);
      string lnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "AJ139 Battery Tray.lnk");
      IShellLinkW l = (IShellLinkW)new CShellLink();
      string exe = Application.ExecutablePath;
      l.SetPath(exe); l.SetWorkingDirectory(Path.GetDirectoryName(exe));
      IPropertyStore ps = (IPropertyStore)l;
      PropKey k = new PropKey { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };   // System.AppUserModel.ID
      PropVar v = new PropVar { vt = 31, p = Marshal.StringToCoTaskMemUni(Aumid) };                    // VT_LPWSTR
      ps.SetValue(ref k, ref v); ps.Commit(); PropVariantClear(ref v);
      ((System.Runtime.InteropServices.ComTypes.IPersistFile)l).Save(lnk, true);
    } catch (Exception ex) { AjBattery.Log("toast register failed: " + ex.GetBaseException().Message); }
  }

  static Type Rt(string name, string asm) { return Type.GetType(name + ", " + asm + ", ContentType=WindowsRuntime"); }

  public static bool Show(string title, string text) {
    try {
      Type mgr = Rt("Windows.UI.Notifications.ToastNotificationManager", "Windows.UI.Notifications");
      Type notifierT = Rt("Windows.UI.Notifications.ToastNotifier", "Windows.UI.Notifications");
      Type toastT = Rt("Windows.UI.Notifications.ToastNotification", "Windows.UI.Notifications");
      Type xmlT = Rt("Windows.Data.Xml.Dom.XmlDocument", "Windows.Data.Xml.Dom.XmlDocument");
      if (mgr == null || notifierT == null || toastT == null || xmlT == null) return false;
      // silent: the tray plays its own sound, so a hidden banner is still heard
      string xml = "<toast><visual><binding template=\"ToastGeneric\"><text>" + System.Security.SecurityElement.Escape(title) + "</text><text>" +
                   System.Security.SecurityElement.Escape(text) + "</text></binding></visual><audio silent=\"true\"/></toast>";
      object doc = Activator.CreateInstance(xmlT);
      xmlT.GetMethod("LoadXml", new[] { typeof(string) }).Invoke(doc, new object[] { xml });
      object toast = Activator.CreateInstance(toastT, doc);
      object notifier = mgr.GetMethod("CreateToastNotifier", new[] { typeof(string) }).Invoke(null, new object[] { Aumid });
      notifierT.GetMethod("Show").Invoke(notifier, new[] { toast });
      return true;
    } catch (Exception ex) { AjBattery.Log("toast failed: " + ex.GetBaseException().Message); return false; }
  }
}

static class Program {
  [STAThread]
  static int Main(string[] args) {
    if (args.Length > 0 && args[0] == "--selftest") return SelfTest();
    if (args.Length > 0 && args[0] == "--toast") { Toaster.Register(); return Toaster.Show("AJ139 V2 MC", "Test notification") ? 0 : 1; }
    if (args.Length > 0 && args[0] == "--watch") return Watch(args.Length > 1 ? int.Parse(args[1]) : 120);
    Native.SetProcessDPIAware();
    float scale;
    using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;
    if (args.Length > 1 && args[0] == "--preview") { Preview(args[1], scale); return 0; }

    bool created;
    using (Mutex mutex = new Mutex(true, @"Local\AJ139BatteryTray", out created)) {
      if (!created) return 0;   // already running
      // portable: data lives next to the exe (sandboxed launchers redirect AppData writes, which hid the log before)
      string dir = Path.GetDirectoryName(Application.ExecutablePath);
      AjBattery.DpiCacheFile = Path.Combine(dir, "dpi.txt");
      AjBattery.LogFile = Path.Combine(dir, "log.txt");
      AjBattery.LoadDpiCache();
      AjBattery.Replay(AjBattery.LogFile);
      AjBattery.Log("started");
      Toaster.Register();
      // record why the app ends, so a silent exit leaves a trace in log.txt
      AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { AjBattery.Log("crash: " + e.ExceptionObject); };
      Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { AjBattery.Log("ui error: " + e.Exception); };
      SystemEvents.SessionEnding += delegate(object s, SessionEndingEventArgs e) { AjBattery.Log("session ending: " + e.Reason); };
      SystemEvents.PowerModeChanged += delegate(object s, PowerModeChangedEventArgs e) { AjBattery.Log("power: " + e.Mode); };
      Application.EnableVisualStyles();
      Application.Run(new TrayContext(scale));
      AjBattery.Log("exited normally");
    }
    return 0;
  }

  static byte[] B(params int[] v) { return Array.ConvertAll(v, x => (byte)x); }

  // --watch [seconds]: print every state change to the console, for troubleshooting without the tray
  static int Watch(int seconds) {
    Native.AttachConsole(-1);
    AjBattery.Start();
    string last = null; DateTime end = DateTime.Now.AddSeconds(seconds);
    while (DateTime.Now < end) {
      string now = "battery=" + AjBattery.Level + " raw=" + AjBattery.Raw + " receiver=" + AjBattery.ReceiverPresent + " status=\"" + AjBattery.Status + "\" dpiStage=" + (AjBattery.DpiActive + 1);
      if (now != last) { Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + " " + now); last = now; }
      Thread.Sleep(250);
    }
    return 0;
  }

  static int SelfTest() {
    Native.AttachConsole(-1);   // print to the calling console
    bool ok = true;
    // real packets: periodic (yesterday, 81%) and event (today after a full charge, 100%)
    ok &= AjBattery.Parse(B(0, 0xAA, 0xFA, 0, 0x59, 0x38, 0, 0, 0, 0xD0, 0x51), 11) == 81;
    ok &= AjBattery.Parse(B(0, 0xAA, 0xFA, 0xAE, 0x6F, 0x38, 1, 1, 1, 0xD0, 0x64), 11) == 100;
    ok &= AjBattery.Parse(B(0, 0xAA, 0xFA, 0, 0x59, 0x38, 0, 0, 0, 0xD0, 0xFF), 11) == -1;  // out of range
    ok &= AjBattery.Parse(B(0, 0xAA, 0x08, 0xA5, 0x07, 0x20, 0, 0, 0, 0x20, 0x01), 11) == -1;
    ok &= AjBattery.Parse(B(0, 0xAA, 0xFA, 0, 0x59, 0x38), 6) == -1;                     // too short
    // real DPI button press (stage 5 of 6) must not read as battery 38%
    byte[] press = B(0, 0xAA, 0xFA, 0xAE, 0x26, 0x0A, 1, 1, 1, 0x10, 5, 4);
    ok &= AjBattery.Parse(press, 12) == -1 && AjBattery.ParseDpiEvent(press, 12) == 4;
    ok &= AjBattery.ParseDpiEvent(B(0, 0xAA, 0xFA, 0, 0x59, 0x38, 0, 0, 0, 0xD0, 0x51), 11) == -1;
    // wake placeholder: an 80 within 2 s of a DPI frame is dropped; later or other values are real
    DateTime tw = new DateTime(2026, 1, 1, 9, 0, 0);
    ok &= AjBattery.IsWakePlaceholder(80, tw.AddSeconds(1), tw) && !AjBattery.IsWakePlaceholder(80, tw.AddSeconds(3), tw);
    ok &= !AjBattery.IsWakePlaceholder(36, tw.AddSeconds(1), tw) && !AjBattery.IsWakePlaceholder(80, tw, DateTime.MinValue);   // no DPI frame seen yet
    // shown level, modelled on the real log: plateau at 100 with a dip to 80, then 90, then a jitter up to 92
    DateTime t0 = new DateTime(2026, 1, 1, 12, 0, 0);
    AjBattery.ResetForTest();
    AjBattery.OnLevel(100, t0);
    AjBattery.OnLevel(80, t0.AddMinutes(1)); ok &= AjBattery.Level == 100 && AjBattery.Raw == 80;   // load dip ignored
    for (int m = 2; m <= 20; m++) AjBattery.OnLevel(90, t0.AddMinutes(m));
    ok &= AjBattery.Level == 90;                                                        // real drop shows once the 100s age out
    AjBattery.OnLevel(92, t0.AddMinutes(21)); ok &= AjBattery.Level == 90;              // jitter never creeps back up
    AjBattery.OnLevel(80, t0.AddMinutes(40)); AjBattery.OnLevel(90, t0.AddMinutes(41)); // dip right after a 19-min gap
    ok &= AjBattery.Level == 90;                                                        // (the 15:46 case from the real log)
    for (int m = 42; m < 54; m++) AjBattery.OnLevel(96, t0.AddMinutes(m));
    ok &= AjBattery.Level == 96;                                                        // small top-up shows once sustained
    // drain: a steady 2 %/h over 3 h, only after 2 h of history
    AjBattery.ResetForTest();
    for (int m = 0; m <= 180; m += 10) {
      AjBattery.OnLevel(90 - m / 30, t0.AddMinutes(m));
      if (m == 60) ok &= AjBattery.DrainPerHour() == -1;                                // < 2 h: no estimate
    }
    double d = AjBattery.DrainPerHour(); ok &= d > 1.7 && d < 2.3;
    int before = AjBattery.Level;
    AjBattery.OnLevel(99, t0.AddMinutes(200)); ok &= AjBattery.Level == before;        // one +10 report: not yet
    AjBattery.OnLevel(99, t0.AddMinutes(201)); ok &= AjBattery.Level == 99;             // two in a row: charged, reset
    AjBattery.ResetForTest(); AjBattery.OnLevel(3, t0); AjBattery.OnLevel(100, t0.AddMinutes(200));   // a 100 is taken at once
    ok &= AjBattery.Level == 100 && AjBattery.DrainPerHour() == -1;
    // drain is fitted over time of use: a 40 h idle gap in the middle must not dilute the 2 %/h rate
    AjBattery.ResetForTest();
    for (int m = 0; m <= 180; m += 10) AjBattery.OnLevel(90 - m / 30, t0.AddMinutes(m + (m > 90 ? 2400 : 0)));
    d = AjBattery.DrainPerHour(); ok &= d > 1.7 && d < 2.3;
    // 2nd discharge, 7 Dec 16:30-17:00: raw fell 18 -> 10-15 and the display must follow below 20, not sit at 18
    AjBattery.ResetForTest();
    int lm = 0;
    foreach (int r in new[] { 18, 18, 17, 17, 15, 15, 14, 12, 12, 13, 12, 10, 12, 14, 10, 12 }) AjBattery.OnLevel(r, t0.AddMinutes(lm++));
    ok &= AjBattery.Level <= 13;
    // rolled logs: kept up to LogKeep, newest first, and the live log keeps going
    string ld = Path.Combine(Path.GetTempPath(), "aj139-logtest-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(ld); AjBattery.LogFile = Path.Combine(ld, "log.txt");
    string big = new string('x', 1000);
    File.WriteAllText(Path.Combine(ld, "log-1st-discharge.txt"), "mine");
    for (int i = 0; i < 1500; i++) AjBattery.Log(big + i);   // ~1.5 MB = 7 rolls of 200 KB
    ok &= File.Exists(Path.Combine(ld, "log-1st-discharge.txt"));                        // not ours: never deleted
    long len = new FileInfo(AjBattery.LogFile).Length;
    AjBattery.Log("read error: x"); long once = new FileInfo(AjBattery.LogFile).Length;
    AjBattery.Log("read error: x"); ok &= once > len && new FileInfo(AjBattery.LogFile).Length == once;   // repeat skipped
    ok &= Directory.GetFiles(ld, "log-*.txt").Length == 6 && File.Exists(AjBattery.LogFile) && new FileInfo(AjBattery.LogFile).Length <= 205000;
    // replay: history comes back from the log after a restart, charging lines included
    File.Delete(AjBattery.LogFile);
    foreach (string f in Directory.GetFiles(ld, "log-*.txt")) File.Delete(f);
    File.WriteAllText(AjBattery.LogFile, "2026-01-01 09:00:00 battery raw 55 shown 55\r\n2026-01-01 09:01:00 battery raw 54 shown 54\r\n");
    AjBattery.ResetForTest(); AjBattery.Replay(AjBattery.LogFile);
    ok &= AjBattery.Level == 55 && AjBattery.Raw == 54 && File.ReadAllLines(AjBattery.LogFile).Length == 2;
    // a DPI cache saved before the AJAZZ app was ever opened (no stages) keeps the active stage
    AjBattery.DpiCacheFile = Path.Combine(ld, "dpi.txt");
    AjBattery.OnDpiEvent(3, t0); AjBattery.DpiActive = -1; AjBattery.LoadDpiCache(); ok &= AjBattery.DpiActive == 3;
    AjBattery.DpiCacheFile = null; AjBattery.DpiActive = -1; AjBattery.DpiChanged = DateTime.MinValue;
    AjBattery.LogFile = null; Directory.Delete(ld, true);
    // 24 Dec: placeholder 80 with its DPI frame missed, first reading after start
    AjBattery.ResetForTest();
    AjBattery.OnLevel(80, t0); AjBattery.OnLevel(40, t0); ok &= AjBattery.Level == 40;
    // 16 Dec: a single noisy +10 reading is not a charge
    AjBattery.OnLevel(52, t0.AddMinutes(1)); AjBattery.OnLevel(39, t0.AddMinutes(2)); ok &= AjBattery.Level == 40;
    // clock moving back (end of DST) adds no negative time of use
    AjBattery.ResetForTest();
    for (int m = 0; m <= 180; m += 10) AjBattery.OnLevel(90 - m / 30, t0.AddMinutes(m - (m > 90 ? 60 : 0)));
    d = AjBattery.DrainPerHour(); ok &= d > 1.7 && d < 2.6;
    // charging flag: [11] of a battery frame (28 Nov: 0 -> 1 when the dead mouse was plugged in)
    ok &= AjBattery.ParseCharging(B(0, 0xAA, 0xFA, 0xAE, 0x5A, 0x38, 1, 1, 1, 0xD0, 0x5A, 0x01), 12) == 1;
    ok &= AjBattery.ParseCharging(B(0, 0xAA, 0xFA, 0xAE, 0x2F, 0x38, 1, 1, 1, 0xD0, 0x24, 0x00), 12) == 0;
    ok &= AjBattery.ParseCharging(press, 12) == -1;
    // near empty: the real 28 Nov raw series (2-8 for hours) must not stay at the first 8; max-of-12 stayed at 7 on a dead mouse
    AjBattery.ResetForTest();
    foreach (int r in new[] { 8, 7, 7, 5, 2, 5, 3, 6, 4, 3, 3, 3, 2 }) AjBattery.OnLevel(r, t0.AddMinutes(r));
    ok &= AjBattery.Level <= 4;
    // charging: readings are ignored for the shown level, and a real unplug starts fresh from the next reading
    AjBattery.ResetForTest();
    AjBattery.OnLevel(8, t0);
    foreach (int r in new[] { 84, 89, 88, 90 }) AjBattery.OnLevel(r, t0.AddMinutes(r), true);
    ok &= AjBattery.Charging && AjBattery.Level == 8 && AjBattery.Raw == 90;
    AjBattery.OnLevel(100, t0.AddMinutes(200)); ok &= !AjBattery.Charging && AjBattery.Level == 100;
    // full-charge notification: fires once after 3 charging reports in a row at 100 (the 28 Nov charge bounced 100/96/100/98/100
    // before settling), again only after an unplug and a new charge
    AjBattery.ResetForTest();
    AjBattery.OnLevel(8, t0);
    int tm = 0;
    foreach (int r in new[] { 93, 97, 91, 95, 96, 100, 96, 100, 98, 100, 100 }) AjBattery.OnLevel(r, t0.AddMinutes(++tm), true);
    ok &= !AjBattery.TakeFull();                                                        // bouncing, and only 2 in a row so far
    AjBattery.OnLevel(100, t0.AddMinutes(++tm), true);
    ok &= AjBattery.TakeFull() && !AjBattery.TakeFull();                                // third in a row: once
    AjBattery.OnLevel(100, t0.AddMinutes(++tm), true); ok &= !AjBattery.TakeFull();       // steady 100 does not repeat it
    AjBattery.OnLevel(95, t0.AddMinutes(200));                                          // unplugged
    for (int i = 0; i < 3; i++) AjBattery.OnLevel(100, t0.AddMinutes(300 + i), true);
    ok &= AjBattery.TakeFull();
    // a one-report cable touch (14:15:50 on 27 Nov) must not reset the history
    AjBattery.ResetForTest();
    AjBattery.OnLevel(36, t0); AjBattery.OnLevel(32, t0.AddMinutes(1), true); AjBattery.OnLevel(35, t0.AddMinutes(2));
    ok &= !AjBattery.Charging && AjBattery.Level == 36;
    // real DPI reply captured from the AJAZZ app: 6 stages, stage 2 (1-based) active = index 1
    byte[] pkt = Array.ConvertAll("00 AA 0E A5 A1 2F 00 00 00 00 00 04 06 02 90 01 84 03 B0 04 40 06 60 09 80 0C 00 00 00 00".Split(' '), x => Convert.ToByte(x, 16));
    int[] st; int act;
    ok &= AjBattery.ParseDpi(pkt, pkt.Length, out st, out act) && act == 1 && string.Join(",", st) == "400,900,1200,1600,2400,3200";
    // icon colour gradient: ends hit the stops, the middle is in between, below 20 stays red
    ok &= Painter.LevelColor(100, false) == Color.FromArgb(108, 203, 95) && Painter.LevelColor(50, false) == Color.FromArgb(252, 225, 0);
    ok &= Painter.LevelColor(20, false) == Color.FromArgb(255, 99, 71) && Painter.LevelColor(5, true) == Color.FromArgb(196, 43, 28);
    Color mid = Painter.LevelColor(75, false); ok &= mid.R > 108 && mid.R < 252;
    // second real reply (19:13): byte 4 differs (90 instead of A1) and must still parse
    byte[] pkt2 = Array.ConvertAll("00 AA 0E A5 90 2F 00 00 00 00 00 04 06 02 90 01 84 03 B0 04 40 06 60 09 80 0C 00 00 00 00".Split(' '), x => Convert.ToByte(x, 16));
    ok &= AjBattery.ParseDpi(pkt2, pkt2.Length, out st, out act) && act == 1 && st.Length == 6;
    pkt[12] = 9; ok &= !AjBattery.ParseDpi(pkt, pkt.Length, out st, out act);           // bad stage count
    Console.WriteLine(ok ? "self-test OK" : "self-test FAILED");
    return ok ? 0 : 1;
  }

  static void Preview(string dir, float scale) {
    Directory.CreateDirectory(dir);
    int[] levels = { 100, 75, 50, 35, 15, -1, -2 };
    foreach (bool light in new[] { false, true }) {
      Theme th = Theme.Make(light, light ? Color.FromArgb(0, 95, 184) : Color.FromArgb(76, 194, 255));
      string name = light ? "light" : "dark";
      const int z = 8, cell = 24 * z + 24;
      using (Bitmap sheet = new Bitmap(levels.Length * cell + 24, 2 * cell + 24))
      using (Graphics sg = Graphics.FromImage(sheet)) {
        sg.Clear(light ? Color.FromArgb(238, 238, 238) : Color.FromArgb(32, 32, 32));
        sg.InterpolationMode = InterpolationMode.NearestNeighbor; sg.PixelOffsetMode = PixelOffsetMode.Half;
        int row = 0;
        foreach (int sz in new[] { 16, 24 }) {
          for (int col = 0; col < levels.Length; col++) {
            State s = new State(); s.Level = levels[col]; s.Charging = levels[col] == -2;
            using (Bitmap img = Painter.PercentIcon(sz, s, th)) {
              sg.DrawImage(img, 24 + col * cell, 24 + row * cell, sz * z, sz * z);
              sg.DrawImage(img, 24 + col * cell + 24 * z - sz, 24 + row * cell + 24 * z - sz + 16, sz, sz);
            }
          }
          row++;
        }
        sheet.Save(Path.Combine(dir, "icons-" + name + ".png"));
      }
      using (Painter p = new Painter(scale)) {
        foreach (string c in new[] { "normal", "low", "waiting", "charging" }) {
          State s = new State(); s.Charging = c == "charging";
          s.Level = c == "normal" ? 72 : c == "low" ? 14 : c == "charging" ? 8 : -1;
          s.Last = c == "waiting" ? DateTime.MinValue : DateTime.Now.AddSeconds(-34);
          s.Status = c == "waiting" ? "Waiting for the first report" : "OK";
          s.Drain = c == "normal" ? 2.3 : -1;
          s.Dpi = c == "waiting" ? new int[0] : new[] { 400, 900, 1200, 1600, 2400, 3200 };
          s.DpiActive = c == "waiting" ? -1 : 1;
          s.DpiRead = DateTime.Now.AddMinutes(-25);
          s.DpiChanged = c == "waiting" ? DateTime.MinValue : DateTime.Now.AddMinutes(-3);
          using (Bitmap bmp = new Bitmap((int)p.Px(Painter.FlyW), (int)p.Px(Painter.FlyH)))
          using (Graphics g = Graphics.FromImage(bmp)) {
            p.Draw(g, s, th);
            bmp.Save(Path.Combine(dir, "flyout-" + name + "-" + c + ".png"));
          }
        }
      }
    }
  }
}
