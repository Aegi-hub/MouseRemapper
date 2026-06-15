using System.Runtime.InteropServices;

namespace MouseRemapper;

internal static class Program
{
    internal const string ShowSettingsEventName = @"Local\MouseRemapper.ShowSettings.v1";
    private const string MutexName = @"Local\MouseRemapper.SingleInstance.v1";

    // Explicit AppUserModelID gives every window one taskbar identity so the Settings window groups
    // under a single icon (and, once the user re-pins, under the pinned icon) instead of a stray button.
    private const string AppUserModelId = "Aron.MouseRemapper";
    private static Mutex? _instanceMutex;

    [STAThread]
    private static void Main()
    {
        SetCurrentProcessExplicitAppUserModelID(AppUserModelId);

        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            // Already running (e.g. the pinned taskbar icon was clicked again) — signal the
            // running instance to open Settings, then exit. Prevents duplicate instances.
            try
            {
                using var ev = EventWaitHandle.OpenExisting(ShowSettingsEventName);
                ev.Set();
            }
            catch { /* the running instance may be starting up or shutting down */ }
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApplicationContext());
        GC.KeepAlive(_instanceMutex);
    }

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appID);
}

internal static class AppIcon
{
    /// <summary>Loads an embedded .ico (e.g. "app.ico") at the frame best matching the requested size.</summary>
    public static Icon Load(string fileName, int size)
    {
        var resource = $"MouseRemapper.{fileName}";
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Embedded icon '{resource}' not found.");
        return new Icon(stream, new Size(size, size));
    }
}

internal sealed class TrayApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _trayIcon;
    private readonly Icon _appIcon = AppIcon.Load("app.ico", 16);
    private readonly Icon _appIconWarn = AppIcon.Load("app_warn.ico", 16);
    private readonly Icon _appIconCrit = AppIcon.Load("app_crit.ico", 16);
    private readonly ForegroundTracker _foregroundTracker;
    private RawInputListener _rawInputListener;
    private DeviceRegistry _registry;
    private readonly Dictionary<string, ProfileManager> _profileManagers = new();
    private readonly InputSender _inputSender = new();

    // Hardware control (DPI/polling) state, keyed by device name.
    private readonly Dictionary<string, RazerController> _controllers = new();
    private readonly Dictionary<string, long> _lastActivityTicks = new();
    private readonly HashSet<string> _hardwarePending = new();
    private readonly HashSet<string> _hardwareApplying = new();
    private readonly object _hardwareLock = new();

    // A gap this long without input means the mouse likely slept and reset its
    // in-RAM DPI/polling settings; re-apply on the next activity.
    private const long IdleGapMs = 60_000;

    // Battery: activity-gated poll — hourly, or every 10 min once under 10%. Recurring ~hourly
    // warning toast + warning tray icon while under 15%. Always-on tooltip %.
    private const int BatteryWarnUnder = 15;
    private const int BatteryCriticalUnder = 7;
    private const int BatteryFastPollUnder = 10;
    private const int BatteryPollMs = 60 * 60 * 1000;
    private const int BatteryFastPollMs = 10 * 60 * 1000;
    private static readonly TimeSpan BatteryWarnInterval = TimeSpan.FromMinutes(55);
    private readonly Dictionary<string, int> _batteryLevels = new();
    private readonly Dictionary<string, DateTime> _lastBatteryWarn = new();
    private volatile bool _batteryFastPoll;
    private readonly Control _uiMarshal = new();   // marshals timer-thread updates onto the UI thread
    private readonly System.Threading.Timer _batteryTimer;

    // Single-instance: a second launch signals this event so we open Settings instead of duplicating.
    private readonly EventWaitHandle _showSettingsSignal;
    private readonly RegisteredWaitHandle _showSettingsWait;
    private SettingsForm? _settingsForm;

    public TrayApplicationContext()
    {
        _registry = ConfigManager.LoadRegistry();
        _inputSender.Library = ConfigManager.LoadSequenceLibrary();
        BuildProfileManagers();
        _inputSender.DpiHoldHandler = OnDpiHold;

        _rawInputListener = new RawInputListener(_registry.Devices);
        _rawInputListener.SlotInput += OnSlotInput;
        _rawInputListener.DeviceActivity += OnDeviceActivity;

        _foregroundTracker = new ForegroundTracker();
        _foregroundTracker.ForegroundProcessChanged += OnForegroundProcessChanged;

        var menu = new ContextMenuStrip();
        menu.Items.Add("Settings...", null, OnSettingsClicked);
        menu.Items.Add("Reload Config", null, OnReloadConfigClicked);
        menu.Items.Add("Open Config Folder", null, OnOpenConfigFolderClicked);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, OnExitClicked);

        _trayIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Visible = true,
            Text = "MouseRemapper",
            ContextMenuStrip = menu,
        };

        UpdateTooltip();

        _ = _uiMarshal.Handle;   // force the handle on this (UI) thread so timer updates can marshal to it
        _batteryTimer = new System.Threading.Timer(_ => PollBatteries(), null, 15_000, System.Threading.Timeout.Infinite);

        // Listen for a second launch asking us to open Settings (single-instance behaviour).
        _showSettingsSignal = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowSettingsEventName);
        _showSettingsWait = ThreadPool.RegisterWaitForSingleObject(
            _showSettingsSignal, (_, _) => OnUi(ShowSettings), null, System.Threading.Timeout.Infinite, executeOnlyOnce: false);
    }

    private void BuildProfileManagers()
    {
        _profileManagers.Clear();

        foreach (var device in _registry.Devices)
        {
            var config = ConfigManager.LoadDeviceConfig(device.ConfigFile);
            _profileManagers[device.Name] = new ProfileManager(device, config, _inputSender);
        }

        RebuildControllers();
    }

    private void RebuildControllers()
    {
        lock (_hardwareLock)
        {
            foreach (var controller in _controllers.Values)
                controller.Dispose();
            _controllers.Clear();
            _hardwarePending.Clear();

            foreach (var device in _registry.Devices)
            {
                if (device.ControlProtocol != "razer")
                    continue;

                _controllers[device.Name] = new RazerController(device.VidPid);

                // Apply on next activity (the device may be asleep right now).
                if (_profileManagers[device.Name].Config.Hardware is { } hw && (hw.Dpi is not null || hw.PollingRateHz is not null))
                    _hardwarePending.Add(device.Name);
            }
        }
    }

    private void OnDeviceActivity(DeviceRegistryEntry device)
    {
        bool shouldApply;

        lock (_hardwareLock)
        {
            if (!_controllers.ContainsKey(device.Name))
                return;

            long now = Environment.TickCount64;
            bool wokeFromIdle = _lastActivityTicks.TryGetValue(device.Name, out var last) && now - last > IdleGapMs;
            _lastActivityTicks[device.Name] = now;

            if (wokeFromIdle)
                _hardwarePending.Add(device.Name);

            shouldApply = _hardwarePending.Contains(device.Name) && _hardwareApplying.Add(device.Name);
        }

        if (shouldApply)
            Task.Run(() => ApplyHardwareSettings(device.Name));
    }

    private void ApplyHardwareSettings(string deviceName)
    {
        try
        {
            RazerController? controller;
            HardwareSettings? hw;

            lock (_hardwareLock)
            {
                _controllers.TryGetValue(deviceName, out controller);
                hw = _profileManagers.TryGetValue(deviceName, out var pm) ? pm.Config.Hardware : null;
            }

            if (controller is null || hw is null)
            {
                lock (_hardwareLock) _hardwarePending.Remove(deviceName);
                return;
            }

            // Only write what actually differs from the mouse's onboard state: stages
            // persist in device flash, so an unnecessary rewrite would just yank the
            // user off whatever stage they've cycled to with the DPI buttons.
            bool ok = true;
            if (hw.DpiStages is { Count: > 0 } stages)
            {
                bool stagesDiffer = !controller.TryGetDpiStages(out var onboard, out _) || !onboard.SequenceEqual(stages);
                if (stagesDiffer)
                    ok &= controller.TrySetDpiStages(stages, hw.ActiveStage ?? 1);
            }
            else if (hw.Dpi is { } dpi)
            {
                bool dpiDiffers = !controller.TryGetDpi(out var currentDpi) || currentDpi != dpi;
                if (dpiDiffers)
                    ok &= controller.TrySetDpi(dpi);
            }

            if (hw.PollingRateHz is { } hz)
            {
                bool pollDiffers = !controller.TryGetPollingRate(out var currentHz) || currentHz != hz;
                if (pollDiffers)
                    ok &= controller.TrySetPollingRate(hz);
            }

            lock (_hardwareLock)
            {
                if (ok)
                    _hardwarePending.Remove(deviceName);
                // On failure, stay pending — the next activity retries.
            }
        }
        finally
        {
            lock (_hardwareLock) _hardwareApplying.Remove(deviceName);
        }
    }

    // Per-device dpi-hold state: operations run sequentially, and a newer press/release
    // supersedes any not-yet-run older one — a stale press can never overwrite a release.
    private sealed class DpiHoldState
    {
        public Task Queue = Task.CompletedTask;
        public int Generation;
        public int? RestoreDpi;
    }

    private readonly Dictionary<string, DpiHoldState> _dpiHoldStates = new();

    private void OnDpiHold(string deviceName, int dpi, bool isPress)
    {
        RazerController? controller;
        int? configuredDpi;
        DpiHoldState state;

        lock (_hardwareLock)
        {
            _controllers.TryGetValue(deviceName, out controller);

            var hw = _profileManagers.TryGetValue(deviceName, out var pm) ? pm.Config.Hardware : null;
            configuredDpi = hw?.DpiStages is { Count: > 0 } stages
                ? stages[Math.Clamp((hw.ActiveStage ?? 1) - 1, 0, stages.Count - 1)]
                : hw?.Dpi;

            if (!_dpiHoldStates.TryGetValue(deviceName, out state!))
                _dpiHoldStates[deviceName] = state = new DpiHoldState();
        }

        if (controller is null)
            return;

        int gen = Interlocked.Increment(ref state.Generation);

        state.Queue = state.Queue.ContinueWith(_ =>
        {
            if (gen != Volatile.Read(ref state.Generation))
                return; // superseded by a newer press/release

            if (isPress)
            {
                // Capture what we're about to leave so release restores the stage the
                // user was actually on (DPI buttons may have cycled stages since save).
                if (state.RestoreDpi is null && controller.TryGetDpi(out var current))
                    state.RestoreDpi = current;

                controller.TrySetDpi(dpi);
            }
            else
            {
                controller.TrySetDpi(state.RestoreDpi ?? configuredDpi ?? 2500);
                state.RestoreDpi = null;
            }
        }, TaskScheduler.Default);
    }

    private void OnSlotInput(DeviceRegistryEntry device, SlotDefinition slot, bool isPress)
    {
        if (_profileManagers.TryGetValue(device.Name, out var pm))
        {
            pm.OnSlotInput(slot, isPress);
        }
    }

    private void OnForegroundProcessChanged(string? processName, string windowTitle)
    {
        foreach (var pm in _profileManagers.Values)
            pm.OnForegroundProcessChanged(processName, windowTitle);

        UpdateTooltip();
    }

    private void UpdateTooltip()
    {
        if (_profileManagers.Count == 0)
        {
            _trayIcon.Text = "MouseRemapper (no devices configured)";
            return;
        }

        var parts = _profileManagers.Values.Select(pm =>
        {
            var battery = _batteryLevels.TryGetValue(pm.Device.Name, out var b) ? $" [{b}%]" : "";
            return $"{pm.Device.Name} — {pm.CurrentProfileName}{battery}";
        });
        var text = "MouseRemapper: " + string.Join("; ", parts);

        // NotifyIcon.Text has a 127-character limit.
        if (text.Length > 127)
            text = text[..127];

        _trayIcon.Text = text;
    }

    private void OnUi(Action action)
    {
        if (_uiMarshal.IsHandleCreated)
            _uiMarshal.BeginInvoke(action);
    }

    /// <summary>Timer-thread: read battery for any recently-active (awake) device, then reschedule
    /// the next poll (hourly, or every 10 min once a device is under 10%).</summary>
    private void PollBatteries()
    {
        var awake = new List<(string Name, RazerController Ctl)>();
        lock (_hardwareLock)
        {
            long now = Environment.TickCount64;
            foreach (var kv in _controllers)
                if (_lastActivityTicks.TryGetValue(kv.Key, out var t) && now - t < IdleGapMs)
                    awake.Add((kv.Key, kv.Value));
        }

        int? freshMin = null;
        foreach (var (name, ctl) in awake)
            if (ctl.TryGetBattery(out int pct))
            {
                freshMin = freshMin is { } m ? Math.Min(m, pct) : pct;
                OnUi(() => HandleBatteryReading(name, pct));
            }

        bool fast = _batteryFastPoll || (freshMin is { } fm && fm < BatteryFastPollUnder);
        _batteryTimer.Change(fast ? BatteryFastPollMs : BatteryPollMs, System.Threading.Timeout.Infinite);
    }

    /// <summary>UI-thread: cache the reading, drive the warning (recurring ~hourly while under 15%), icon, tooltip.</summary>
    private void HandleBatteryReading(string deviceName, int pct)
    {
        _batteryLevels[deviceName] = pct;
        _batteryFastPoll = _batteryLevels.Values.Any(v => v < BatteryFastPollUnder);

        if (pct < BatteryWarnUnder)
        {
            var now = DateTime.UtcNow;
            if (!_lastBatteryWarn.TryGetValue(deviceName, out var last) || now - last >= BatteryWarnInterval)
            {
                _lastBatteryWarn[deviceName] = now;
                string body = pct < 5
                    ? $"{deviceName} battery critically low ({pct}%) — swap the AA now."
                    : $"{deviceName} battery low ({pct}%) — swap the AA soon.";
                _trayIcon.ShowBalloonTip(10_000, "MouseRemapper", body, ToolTipIcon.Warning);
            }
        }
        else
        {
            _lastBatteryWarn.Remove(deviceName);   // re-arm: warn right away next time it drops under 15
        }

        UpdateTrayIcon();
        UpdateTooltip();
    }

    private void UpdateTrayIcon()
    {
        // Tiered low-battery indicator: red exclamation under 7%, orange under 15%, normal otherwise.
        int? lowest = _batteryLevels.Count > 0 ? _batteryLevels.Values.Min() : null;
        _trayIcon.Icon =
            lowest < BatteryCriticalUnder ? _appIconCrit :
            lowest < BatteryWarnUnder ? _appIconWarn :
            _appIcon;
    }

    /// <summary>Battery accessor handed to the Settings form. forceLive=false returns the cached %
    /// (UI thread); forceLive=true does a live HID read (call off the UI thread) and refreshes the cache.</summary>
    private int? GetBatteryForDevice(string deviceName, bool forceLive)
    {
        if (!forceLive)
            return _batteryLevels.TryGetValue(deviceName, out var cached) ? cached : null;

        RazerController? ctl;
        lock (_hardwareLock)
            _controllers.TryGetValue(deviceName, out ctl);

        if (ctl is not null && ctl.TryGetBattery(out int pct))
        {
            OnUi(() => HandleBatteryReading(deviceName, pct));
            return pct;
        }
        return null;
    }

    private void OnSettingsClicked(object? sender, EventArgs e) => ShowSettings();

    private void ShowSettings()
    {
        // Already open (e.g. the taskbar icon was clicked again) — just bring it forward.
        if (_settingsForm is { IsDisposed: false })
        {
            if (_settingsForm.WindowState == FormWindowState.Minimized)
                _settingsForm.WindowState = FormWindowState.Normal;
            _settingsForm.Activate();
            return;
        }

        using var form = new SettingsForm(_registry, _inputSender.Library, GetBatteryForDevice);
        _settingsForm = form;
        form.ConfigSaved += ReloadConfig;
        try { form.ShowDialog(); }
        finally { _settingsForm = null; }
    }

    private void OnReloadConfigClicked(object? sender, EventArgs e)
    {
        ReloadConfig();
    }

    private void ReloadConfig()
    {
        _registry = ConfigManager.LoadRegistry();
        _inputSender.Library = ConfigManager.LoadSequenceLibrary();
        BuildProfileManagers();

        _rawInputListener.SlotInput -= OnSlotInput;
        _rawInputListener.DeviceActivity -= OnDeviceActivity;
        _rawInputListener.Dispose();
        _rawInputListener = new RawInputListener(_registry.Devices);
        _rawInputListener.SlotInput += OnSlotInput;
        _rawInputListener.DeviceActivity += OnDeviceActivity;

        UpdateTooltip();
    }

    private void OnOpenConfigFolderClicked(object? sender, EventArgs e)
    {
        System.Diagnostics.Process.Start("explorer.exe", ConfigManager.DevicesFolder);
    }

    private void OnExitClicked(object? sender, EventArgs e)
    {
        _trayIcon.Visible = false;
        _batteryTimer.Dispose();
        _showSettingsWait.Unregister(null);
        _showSettingsSignal.Dispose();
        _rawInputListener.Dispose();
        _foregroundTracker.Dispose();

        lock (_hardwareLock)
        {
            foreach (var controller in _controllers.Values)
                controller.Dispose();
            _controllers.Clear();
        }

        Application.Exit();
    }
}
