using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MouseRemapper;

/// <summary>
/// Watches for foreground window changes via SetWinEventHook and notifies subscribers
/// with the new foreground process's executable name (e.g. "helldivers2.exe").
/// One shared instance serves every device's ProfileManager.
/// </summary>
internal sealed class ForegroundTracker : IDisposable
{
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;

    // Keep the delegate alive for the lifetime of the hook (otherwise it can be GC'd
    // and the native callback pointer becomes invalid).
    private readonly WinEventDelegate _callback;
    private readonly IntPtr _hook;

    // name is null when the foreground process can't be resolved (e.g. GameGuard-protected
    // windows); title is always provided so title-matching can still pick a profile.
    public event Action<string?, string>? ForegroundProcessChanged;

    public ForegroundTracker()
    {
        _callback = OnWinEvent;
        _hook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _callback, 0, 0, WINEVENT_OUTOFCONTEXT);

        // Fire once for whatever's in the foreground at startup.
        var hwnd = GetForegroundWindow();
        if (hwnd != IntPtr.Zero)
        {
            var (name, title) = ResolveForeground(hwnd);
            ForegroundProcessChanged?.Invoke(name, title);
        }
    }

    private void OnWinEvent(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (eventType != EVENT_SYSTEM_FOREGROUND || hwnd == IntPtr.Zero)
            return;

        var (name, title) = ResolveForeground(hwnd);
        ForegroundProcessChanged?.Invoke(name, title);
    }

    // Resolves the foreground window's process exe name (null when it can't be read — e.g.
    // GameGuard-protected windows like Helldivers 2 yield pid 0) plus its title, which reads
    // without elevation and drives title-based profile matching when the exe is unavailable.
    private static (string? Name, string Title) ResolveForeground(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        string title = GetWindowTitle(hwnd);
        string? name = null;

        if (pid != 0)
        {
            try
            {
                using var process = Process.GetProcessById((int)pid);
                name = process.ProcessName + ".exe";
            }
            catch
            {
                // Process exited, or access denied — fall back to title matching.
            }
        }

        return (name, title);
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0)
            return "";

        var sb = new System.Text.StringBuilder(len + 1);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero)
            UnhookWinEvent(_hook);
    }

    private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);
}

/// <summary>
/// Resolves slot bindings for a single device using the three-tier
/// global -> per-game profile -> default resolution order, and dispatches
/// resulting actions to a shared InputSender.
/// </summary>
internal sealed class ProfileManager
{
    private readonly InputSender _sender;
    private string _currentProfileKey = "default";

    public DeviceRegistryEntry Device { get; }
    public DeviceConfig Config { get; private set; }

    public ProfileManager(DeviceRegistryEntry device, DeviceConfig config, InputSender sender)
    {
        Device = device;
        Config = config;
        _sender = sender;
    }

    /// <summary>Swaps in a freshly loaded config (e.g. after Settings save or "Reload Config").</summary>
    public void UpdateConfig(DeviceConfig config) => Config = config;

    /// <summary>Picks the active per-app profile for the new foreground window. Tries the process exe
    /// name first; if that's unknown or unmatched, falls back to a window-title substring match
    /// (the only thing that works for GameGuard-protected games like Helldivers 2). Defaults otherwise.</summary>
    public void OnForegroundProcessChanged(string? processName, string windowTitle)
    {
        // Normal path: we can read the foreground exe — match it exactly, else fall to default.
        // (When the exe IS known, we trust it and don't title-match, so a browser tab titled
        // "Helldivers 2 - YouTube" can't wrongly trigger the HD2 profile.)
        if (processName is not null)
        {
            _currentProfileKey = Config.Profiles.ContainsKey(processName) ? processName : "default";
            return;
        }

        // The exe can't be read (e.g. GameGuard-protected games like HD2 return pid 0). Fall back to
        // window-title matching. EVERY per-app profile is eligible by default: it matches on its
        // explicit TitleMatches pattern if one is set, otherwise a pattern auto-derived from its exe
        // key — so "helldivers2.exe" matches the title "HELLDIVERS™ 2" with zero manual setup.
        string titleNorm = NormalizeForTitleMatch(windowTitle);
        if (titleNorm.Length > 0)
        {
            foreach (var profileKey in Config.Profiles.Keys)
            {
                if (profileKey.Equals("default", StringComparison.OrdinalIgnoreCase))
                    continue;

                string pattern = Config.TitleMatches.TryGetValue(profileKey, out var explicitPattern)
                                 && !string.IsNullOrWhiteSpace(explicitPattern)
                    ? NormalizeForTitleMatch(explicitPattern)
                    : NormalizeForTitleMatch(profileKey);

                if (pattern.Length >= 3 && titleNorm.Contains(pattern))
                {
                    _currentProfileKey = profileKey;
                    return;
                }
            }
        }

        _currentProfileKey = "default";
    }

    /// <summary>Lowercases, drops a trailing ".exe", and keeps only letters/digits, so an exe key and
    /// a window title reduce to the same comparable form ("helldivers2.exe" ↔ "HELLDIVERS™ 2" → "helldivers2").</summary>
    private static string NormalizeForTitleMatch(string s)
    {
        s = s.Trim();
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];

        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>Name of the profile currently in effect for this device, for display (e.g. tray tooltip).</summary>
    public string CurrentProfileName => _currentProfileKey;

    public void OnSlotInput(SlotDefinition slot, bool isPress)
    {
        var action = ResolveBinding(slot.Id);
        if (action is null)
            return;

        var slotKey = $"{Device.Name}:{slot.Id}";
        _sender.HandleSlotEvent(slotKey, action, isPress);
    }

    private BindingAction? ResolveBinding(string slotId)
    {
        if (Config.Global.TryGetValue(slotId, out var globalAction))
            return globalAction;

        if (Config.Profiles.TryGetValue(_currentProfileKey, out var profile) &&
            profile.TryGetValue(slotId, out var profileAction))
            return profileAction;

        if (Config.Profiles.TryGetValue("default", out var defaultProfile) &&
            defaultProfile.TryGetValue(slotId, out var defaultAction))
            return defaultAction;

        return null;
    }
}
