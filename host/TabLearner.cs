using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Automation;

// Learns which Windows Terminal tab holds each session: when the person submits a prompt,
// the tab they typed it in is that session's tab. Same-named tabs (two "(auditor-builder)")
// can't be told apart any other way, and this survives tabs being dragged into a new order.
internal static class TabLearner
{
    [StructLayout(LayoutKind.Sequential)]
    struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    const string WtClass = "CASCADIA_HOSTING_WINDOW_CLASS";
    // Drives get prompts from scripts too; only a submit right after a real keypress is the person's.
    const int MaxInputAgeMs = 3000;
    const int MaxEventAgeMs = 4000;

    static readonly string StateDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "state");
    static readonly string StorePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MissionControl", "tabs.json");
    static readonly object Gate = new();
    static Dictionary<string, string> _tabBySession = new();
    static readonly Dictionary<string, long> _seenAt = new();
    static FileSystemWatcher? _watcher;

    public static void Start()
    {
        try
        {
            if (File.Exists(StorePath))
                _tabBySession = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(StorePath)) ?? new();
        }
        catch { _tabBySession = new(); }

        if (!Directory.Exists(StateDir)) return;
        _watcher = new FileSystemWatcher(StateDir, "*.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
        _watcher.Changed += (_, e) => Task.Run(() => OnStateFile(e.FullPath));
        _watcher.Created += (_, e) => Task.Run(() => OnStateFile(e.FullPath));
        _watcher.EnableRaisingEvents = true;
    }

    public static string? TabFor(string sessionId)
    {
        lock (Gate) return _tabBySession.TryGetValue(sessionId, out var id) ? id : null;
    }

    public static string RuntimeIdOf(AutomationElement el) => string.Join(".", el.GetRuntimeId());

    static void OnStateFile(string path)
    {
        try
        {
            string? text = null;
            for (var i = 0; i < 3 && text == null; i++)
            {
                try { text = File.ReadAllText(path); }
                catch (IOException) { System.Threading.Thread.Sleep(50); }
            }
            if (text == null) return;
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("event", out var ev) || ev.GetString() != "UserPromptSubmit") return;
            if (!root.TryGetProperty("sessionId", out var sid) || sid.GetString() is not string sessionId) return;
            if (!root.TryGetProperty("at", out var atEl) || atEl.ValueKind != JsonValueKind.Number) return;
            var at = (long)atEl.GetDouble();
            var cwd = root.TryGetProperty("cwd", out var c) ? c.GetString() ?? "" : "";
            var pid = root.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;

            lock (Gate)
            {
                if (_seenAt.TryGetValue(sessionId, out var seen) && seen == at) return;
                _seenAt[sessionId] = at;
            }
            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - at > MaxEventAgeMs) return;

            var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref lii)) return;
            var inputAge = unchecked((uint)Environment.TickCount - lii.dwTime);
            if (inputAge > MaxInputAgeMs) { TerminalFocus.Log($"learn skip {sessionId}: last input {inputAge}ms ago"); return; }

            var fg = GetForegroundWindow();
            var cls = new StringBuilder(256);
            GetClassName(fg, cls, cls.Capacity);
            if (cls.ToString() != WtClass) return;

            GetWindowThreadProcessId(fg, out var fgPid);
            var wtPid = TerminalFocus.WtAncestorOf(pid);
            if (wtPid != null && wtPid != fgPid) { TerminalFocus.Log($"learn skip {sessionId}: foreground window belongs to another Terminal"); return; }

            var tab = SelectedTab(fg);
            if (tab == null) return;
            var name = tab.Current.Name;
            if (!TerminalFocus.TabNameFits(name, cwd, sessionId)) { TerminalFocus.Log($"learn skip {sessionId}: selected tab '{name}' is not this repo's"); return; }

            var rid = RuntimeIdOf(tab);
            lock (Gate)
            {
                foreach (var other in _tabBySession.Where(kv => kv.Value == rid && kv.Key != sessionId).Select(kv => kv.Key).ToList())
                    _tabBySession.Remove(other);
                _tabBySession[sessionId] = rid;
                Save();
            }
            TerminalFocus.Log($"learned {sessionId} -> tab '{name}' {rid}");
        }
        catch (Exception ex)
        {
            TerminalFocus.Log($"learn threw: {ex.Message}");
        }
    }

    static AutomationElement? SelectedTab(IntPtr hWnd)
    {
        var root = AutomationElement.FromHandle(hWnd);
        var tabs = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
        foreach (AutomationElement t in tabs)
            if (t.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var o) && o is SelectionItemPattern sip && sip.Current.IsSelected)
                return t;
        return null;
    }

    static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(_tabBySession));
        }
        catch { }
    }
}
