namespace MouseRemapper;

internal sealed class SettingsForm : Form
{
    private readonly DeviceRegistry _registry;
    private readonly SequenceLibrary _library;
    private readonly List<DeviceTab> _deviceTabs = new();
    private readonly TabControl _tabControl;

    public SettingsForm(DeviceRegistry registry, SequenceLibrary library, Func<string, bool, int?>? batteryAccessor = null)
    {
        _registry = registry;
        _library = library;

        Text = "MouseRemapper Settings";
        Icon = AppIcon.Load("app.ico", 32);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Width = 900;
        Height = 600;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(640, 420);

        _tabControl = new TabControl { Dock = DockStyle.Fill };

        foreach (var device in _registry.Devices)
        {
            var config = ConfigManager.LoadDeviceConfig(device.ConfigFile);
            var tab = new DeviceTab(device, config, _library, batteryAccessor);
            _deviceTabs.Add(tab);
            _tabControl.TabPages.Add(tab.Page);
        }

        var addDevicePage = new TabPage("+ Add Device...");
        var addDeviceButton = new Button
        {
            Text = "Add Device...",
            AutoSize = true,
            Location = new Point(20, 20),
        };
        addDeviceButton.Click += OnAddDeviceClicked;
        addDevicePage.Controls.Add(addDeviceButton);
        _tabControl.TabPages.Add(addDevicePage);

        var bottomPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 44,
            FlowDirection = FlowDirection.RightToLeft,
        };

        var saveButton = new Button { Text = "Save", Width = 90, Height = 28 };
        var closeButton = new Button { Text = "Close", Width = 90, Height = 28, DialogResult = DialogResult.Cancel };
        var sequencesButton = new Button { Text = "Sequences...", Width = 110, Height = 28 };

        saveButton.Click += OnSaveClicked;
        sequencesButton.Click += OnSequencesClicked;

        bottomPanel.Controls.Add(saveButton);
        bottomPanel.Controls.Add(closeButton);
        bottomPanel.Controls.Add(sequencesButton);

        Controls.Add(_tabControl);
        Controls.Add(bottomPanel);

        // Deliberately no AcceptButton: Enter while editing a field must not
        // trigger Save. Esc still closes via CancelButton.
        CancelButton = closeButton;

        // Clicking blank space (panels, labels, the form background) drops focus
        // from the active field, so its text stops being highlighted/selected.
        MouseDown += DeselectActiveField;
        WireClickToDeselect(this);

        // Read battery live on open so it shows a fresh value instead of a stale/empty cache.
        Shown += (_, _) =>
        {
            foreach (var tab in _deviceTabs)
                tab.RefreshBattery();
        };
    }

    /// <summary>Raised after configs are written to disk so the running app can hot-reload them.</summary>
    public event Action? ConfigSaved;

    private void OnSequencesClicked(object? sender, EventArgs e)
    {
        using var dialog = new SequenceLibraryForm(_library);
        if (dialog.ShowDialog(this) == DialogResult.OK)
            foreach (var tab in _deviceTabs)
                tab.RefreshSequenceNames();
    }

    private void OnSaveClicked(object? sender, EventArgs e)
    {
        foreach (var tab in _deviceTabs)
        {
            tab.CommitCurrentProfile();
            tab.CommitHardware();
            ConfigManager.SaveDeviceConfig(tab.Device.ConfigFile, tab.Config);
            tab.MarkSaved();
        }

        // Save applies in place; the window stays open for further editing.
        ConfigSaved?.Invoke();
    }

    // Recursively hook every non-input surface (Panels, TabPages, layout panels,
    // Labels) so a click on empty space clears the selected field. Focusable input
    // controls (text/numeric/combo/list/buttons) already steal focus on their own.
    private void WireClickToDeselect(Control root)
    {
        foreach (Control child in root.Controls)
        {
            if (child is Panel or Label)
                child.MouseDown += DeselectActiveField;
            WireClickToDeselect(child);
        }
    }

    private void DeselectActiveField(object? sender, MouseEventArgs e) => ActiveControl = null;

    private void OnAddDeviceClicked(object? sender, EventArgs e)
    {
        using var wizard = new DeviceRegistration(_registry);
        if (wizard.ShowDialog() == DialogResult.OK)
        {
            MessageBox.Show(
                "Device added. Reopen Settings to configure its bindings.",
                "MouseRemapper",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);

            ConfigSaved?.Invoke();
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}

/// <summary>One tab's worth of UI + working config state for a single device.</summary>
internal sealed class DeviceTab
{
    private static readonly (string Display, string Type, string Help)[] ActionTypes =
    {
        ("(unset)", "none", "Does nothing — this button is unbound."),
        ("Send key(s)", "key", "Press a key or a chord while held — e.g. X, SPACE, F13, CTRL+C, ALT+TAB. Pick a named key from the list or just type it."),
        ("Sequence", "sequence", "A macro: taps several keys in order when pressed. Edit the steps in the dialog."),
        ("Named sequence", "sequence-ref", "Runs a saved macro from your Sequences library by name — edit it once, reuse it anywhere (and across mice)."),
        ("Toggle (hold until pressed again)", "toggle", "First press holds the key down and leaves it down; press again to release it. e.g. toggle auto-run."),
        ("Repeat while held", "hold-repeat", "Taps the key over and over while you hold the button, every N milliseconds."),
        ("DPI Hold", "dpi-hold", "Drops the mouse to a set DPI while held (sniper button); restores your DPI on release."),
    };

    public DeviceRegistryEntry Device { get; }
    public DeviceConfig Config { get; }
    public TabPage Page { get; }

    private readonly ListBox _profileList;
    private readonly TableLayoutPanel _slotsPanel;
    private readonly List<SlotRow> _currentRows = new();
    private string? _currentProfileKey;

    // Last-saved state, keyed by profile key ("Global"/"default"/process), then slot id -> serialized action.
    // A row is "unsaved" if its current built action differs from this snapshot.
    private readonly Dictionary<string, Dictionary<string, string>> _snapshot = new();

    // Hardware settings controls (only created when the device has a ControlProtocol).
    private CheckBox? _dpiCheck;
    private NumericUpDown[]? _stageNumerics;
    private ComboBox? _activeStageCombo;
    private ComboBox? _pollCombo;
    private Label? _batteryLabel;
    private Button? _batteryRefresh;
    private readonly Func<string, bool, int?>? _batteryAccessor;
    private readonly SequenceLibrary _library;
    private static readonly int[] PollRates = { 125, 250, 500, 1000 };

    public DeviceTab(DeviceRegistryEntry device, DeviceConfig config, SequenceLibrary library, Func<string, bool, int?>? batteryAccessor = null)
    {
        Device = device;
        Config = config;
        _library = library;
        _batteryAccessor = batteryAccessor;

        Config.Profiles.TryAdd("default", new Dictionary<string, BindingAction>());

        Page = new TabPage(device.Name);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            FixedPanel = FixedPanel.Panel1,
            Panel1MinSize = 100,
        };
        // SplitterDistance can only be set once the control has its real (DPI-scaled)
        // width; setting it in the constructor throws during the autoscale pass.
        bool splitterInitialized = false;
        split.SizeChanged += (_, _) =>
        {
            if (splitterInitialized)
                return;

            int desired = split.LogicalToDeviceUnits(180);
            if (split.Width > desired + split.Panel2MinSize + 50)
            {
                split.SplitterDistance = desired;
                splitterInitialized = true;
            }
        };

        // Left: profile list + add/remove buttons. Owner-drawn so profiles show their friendly
        // display name (from Config.ProfileNames) while the item value stays the process match-key.
        _profileList = new ListBox { Dock = DockStyle.Fill, DrawMode = DrawMode.OwnerDrawFixed };
        _profileList.DrawItem += OnDrawProfileItem;
        _profileList.SelectedIndexChanged += OnProfileSelectionChanged;

        var profileButtons = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
        };
        var addProfileButton = new Button { Text = "Add Profile...", AutoSize = true };
        addProfileButton.Click += OnAddProfileClicked;
        var removeProfileButton = new Button { Text = "Remove Profile", AutoSize = true };
        removeProfileButton.Click += OnRemoveProfileClicked;
        var renameProfileButton = new Button { Text = "Rename Profile", AutoSize = true };
        renameProfileButton.Click += OnRenameProfileClicked;
        var resetAllButton = new Button { Text = "Reset All Binds", AutoSize = true };
        resetAllButton.Click += OnResetAllClicked;
        profileButtons.Controls.Add(addProfileButton);
        profileButtons.Controls.Add(removeProfileButton);
        profileButtons.Controls.Add(renameProfileButton);
        profileButtons.Controls.Add(resetAllButton);

        var leftPanel = new Panel { Dock = DockStyle.Fill };
        leftPanel.Controls.Add(_profileList);
        leftPanel.Controls.Add(profileButtons);

        split.Panel1.Controls.Add(leftPanel);

        // Right: scrollable slot rows.
        var scrollPanel = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        _slotsPanel = new DoubleBufferedTableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 4,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        _slotsPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));  // slot label
        _slotsPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));  // action type
        _slotsPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));       // value control(s)
        _slotsPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));       // Reset binding
        scrollPanel.Controls.Add(_slotsPanel);

        split.Panel2.Controls.Add(scrollPanel);

        if (device.ControlProtocol is not null)
            split.Panel2.Controls.Add(BuildHardwarePanel());

        Page.Controls.Add(split);

        // Rows are created once and re-bound on profile switches — recreating
        // 75 controls per switch is what made switching feel laggy.
        _slotsPanel.SuspendLayout();
        foreach (var slot in Device.Slots)
        {
            var row = new SlotRow(slot, ActionTypes, _library);
            row.Changed += () => OnRowChanged(row);
            AddRow(row);
            _currentRows.Add(row);
        }
        _slotsPanel.ResumeLayout(true);

        CaptureSnapshot();   // baseline = config as loaded from disk
        RefreshProfileList();
        _profileList.SelectedIndex = 0;
    }

    /// <summary>Repopulates every row's named-sequence dropdown after the library was edited.</summary>
    public void RefreshSequenceNames()
    {
        foreach (var row in _currentRows)
            row.RefreshSequenceNames();
    }

    /// <summary>Mouse hardware settings strip (DPI stages / polling rate), shown above the slot rows.</summary>
    private Control BuildHardwarePanel()
    {
        var panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(4),
            WrapContents = true,
        };

        _dpiCheck = new CheckBox { Text = "DPI stages (0 = unused):", AutoSize = true, Margin = new Padding(3, 6, 0, 3) };

        _stageNumerics = new NumericUpDown[5];
        for (int i = 0; i < 5; i++)
        {
            _stageNumerics[i] = new NumericUpDown
            {
                Minimum = 0,
                Maximum = 30000,
                Increment = 100,
                Value = 0,
                Width = 70,
                Margin = new Padding(3, 4, 3, 3),
                Enabled = false,
            };
        }

        var activeLabel = new Label { Text = "Default:", AutoSize = true, Margin = new Padding(8, 8, 0, 3) };
        _activeStageCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 50,
            Margin = new Padding(3, 4, 12, 3),
            Enabled = false,
        };
        for (int i = 1; i <= 5; i++)
            _activeStageCombo.Items.Add(i.ToString());
        _activeStageCombo.SelectedIndex = 0;

        _dpiCheck.CheckedChanged += (_, _) =>
        {
            bool on = _dpiCheck.Checked;
            foreach (var n in _stageNumerics)
                n.Enabled = on;
            _activeStageCombo.Enabled = on;
        };

        var pollLabel = new Label { Text = "Polling rate:", AutoSize = true, Margin = new Padding(3, 8, 0, 3) };
        _pollCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 110,
            Margin = new Padding(3, 4, 3, 3),
        };
        _pollCombo.Items.Add("(unchanged)");
        foreach (var hz in PollRates)
            _pollCombo.Items.Add($"{hz} Hz");
        _pollCombo.SelectedIndex = 0;

        var hw = Config.Hardware;
        if (hw?.DpiStages is { Count: > 0 } stages)
        {
            _dpiCheck.Checked = true;
            for (int i = 0; i < stages.Count && i < 5; i++)
                _stageNumerics[i].Value = Math.Clamp(stages[i], 0, 30000);
            _activeStageCombo.SelectedIndex = Math.Clamp((hw.ActiveStage ?? 1) - 1, 0, 4);
        }
        else if (hw?.Dpi is { } dpi)
        {
            // Migrate old single-DPI config into stage 1.
            _dpiCheck.Checked = true;
            _stageNumerics[0].Value = Math.Clamp(dpi, 0, 30000);
        }

        if (hw?.PollingRateHz is { } pollHz)
        {
            int idx = Array.IndexOf(PollRates, pollHz);
            if (idx >= 0)
                _pollCombo.SelectedIndex = idx + 1;
        }

        panel.Controls.Add(_dpiCheck);
        foreach (var n in _stageNumerics)
            panel.Controls.Add(n);
        panel.Controls.Add(activeLabel);
        panel.Controls.Add(_activeStageCombo);
        panel.Controls.Add(pollLabel);
        panel.Controls.Add(_pollCombo);

        // Battery island: its own group pinned to the right — [↻ Refresh battery] [Battery: NN%].
        var batteryIsland = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            Margin = new Padding(4),
        };
        _batteryRefresh = new Button { Text = "↻ Refresh battery", AutoSize = true, Margin = new Padding(3, 3, 3, 3) };
        _batteryRefresh.Click += OnRefreshBatteryClicked;
        _batteryLabel = new Label { AutoSize = true, Margin = new Padding(6, 8, 3, 3) };
        batteryIsland.Controls.Add(_batteryRefresh);
        batteryIsland.Controls.Add(_batteryLabel);
        UpdateBatteryLabel(_batteryAccessor?.Invoke(Device.Name, false));

        // Host: DPI/polling flow on the left (wraps as needed), battery island hugging the right.
        var host = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            RowCount = 1,
        };
        host.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        host.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        host.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        host.Controls.Add(panel, 0, 0);
        host.Controls.Add(batteryIsland, 1, 0);

        return host;
    }

    private void UpdateBatteryLabel(int? percent)
    {
        if (_batteryLabel is null)
            return;

        if (percent is null)
        {
            _batteryLabel.Text = "Battery: asleep";
            _batteryLabel.ForeColor = SystemColors.GrayText;
            return;
        }

        int p = percent.Value;
        _batteryLabel.Text = $"Battery: {p}%";
        _batteryLabel.ForeColor =
            p >= 30 ? Color.ForestGreen :
            p >= 15 ? Color.DarkGoldenrod :
                      Color.Firebrick;
    }

    private void OnRefreshBatteryClicked(object? sender, EventArgs e) => RefreshBattery();

    /// <summary>Kicks off a live battery read (off the UI thread) and updates the label. Safe to call on Settings open.</summary>
    public void RefreshBattery()
    {
        if (_batteryRefresh is null || _batteryAccessor is null)
            return;

        _batteryRefresh.Enabled = false;
        if (_batteryLabel is not null)
            _batteryLabel.Text = "Battery: checking…";

        var name = Device.Name;
        var accessor = _batteryAccessor;
        var button = _batteryRefresh;

        System.Threading.Tasks.Task.Run(() =>
        {
            int? pct = accessor(name, true);   // live HID read, off the UI thread
            if (button.IsHandleCreated)
                button.BeginInvoke(new Action(() =>
                {
                    UpdateBatteryLabel(pct);
                    button.Enabled = true;
                }));
        });
    }

    /// <summary>Writes the hardware controls back into the config (called on Save).</summary>
    public void CommitHardware()
    {
        if (_dpiCheck is null || _stageNumerics is null || _activeStageCombo is null || _pollCombo is null)
            return;

        List<int>? stages = null;
        int? activeStage = null;

        if (_dpiCheck.Checked)
        {
            var values = _stageNumerics
                .Select(n => (int)n.Value)
                .Where(v => v > 0)
                .ToList();

            if (values.Count > 0)
            {
                stages = values;
                activeStage = Math.Clamp(_activeStageCombo.SelectedIndex + 1, 1, values.Count);
            }
        }

        int? pollHz = _pollCombo.SelectedIndex > 0 ? PollRates[_pollCombo.SelectedIndex - 1] : null;

        Config.Hardware = stages is null && pollHz is null
            ? null
            : new HardwareSettings { DpiStages = stages, ActiveStage = activeStage, PollingRateHz = pollHz };
    }

    private void RefreshProfileList()
    {
        _profileList.Items.Clear();
        _profileList.Items.Add("Global");
        _profileList.Items.Add("Default");

        foreach (var key in Config.Profiles.Keys.Where(k => k != "default").OrderBy(k => k))
            _profileList.Items.Add(key);
    }

    /// <summary>Draws a profile entry using its friendly display name when one is set.</summary>
    private void OnDrawProfileItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0)
            return;

        e.DrawBackground();
        var key = _profileList.Items[e.Index] as string ?? "";
        string text = key;
        if (key != "Global" && key != "Default"
            && Config.ProfileNames.TryGetValue(key, out var dn) && !string.IsNullOrWhiteSpace(dn))
            text = dn;

        using var brush = new SolidBrush(e.ForeColor);
        e.Graphics.DrawString(text, e.Font ?? _profileList.Font, brush, e.Bounds);
        e.DrawFocusRectangle();
    }

    private void OnRenameProfileClicked(object? sender, EventArgs e)
    {
        var key = _profileList.SelectedItem as string;
        if (key is null || key == "Global" || key == "Default")
        {
            MessageBox.Show(
                "Pick a game/app profile to rename. (Global and Default can't be renamed.)",
                "MouseRemapper", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string current = Config.ProfileNames.TryGetValue(key, out var dn) ? dn : "";
        var entered = PromptText("Rename profile", $"Display name for \"{key}\"\n(blank = use the file name):", current);
        if (entered is null)
            return; // cancelled

        entered = entered.Trim();
        if (string.IsNullOrEmpty(entered))
            Config.ProfileNames.Remove(key);
        else
            Config.ProfileNames[key] = entered;

        _profileList.Invalidate();
    }

    /// <summary>Simple modal text-input prompt (WinForms has no built-in). Returns null if cancelled.</summary>
    private static string? PromptText(string title, string prompt, string initial)
    {
        using var form = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ClientSize = new Size(380, 130),
        };
        var label = new Label { Text = prompt, Dock = DockStyle.Top, Height = 48, Padding = new Padding(10, 10, 10, 0) };
        var textHost = new Panel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(10, 0, 10, 0) };
        var textBox = new TextBox { Text = initial, Dock = DockStyle.Fill };
        textHost.Controls.Add(textBox);

        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Width = 80 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 80 };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);

        form.Controls.Add(textHost);
        form.Controls.Add(label);
        form.Controls.Add(buttons);
        form.AcceptButton = ok;
        form.CancelButton = cancel;

        return form.ShowDialog() == DialogResult.OK ? textBox.Text : null;
    }

    // ---- Unsaved-change tracking -------------------------------------------------

    private void CaptureSnapshot()
    {
        _snapshot.Clear();
        _snapshot["Global"] = SerializeDict(Config.Global);
        foreach (var (key, dict) in Config.Profiles)
            _snapshot[key] = SerializeDict(dict);
    }

    private static Dictionary<string, string> SerializeDict(Dictionary<string, BindingAction> dict)
        => dict.ToDictionary(kv => kv.Key, kv => System.Text.Json.JsonSerializer.Serialize(kv.Value));

    private static string SerializeAction(BindingAction? action)
        => action is null ? "∅" : System.Text.Json.JsonSerializer.Serialize(action);

    /// <summary>Recomputes a row's "unsaved" marker by comparing its current value to the last-saved snapshot.</summary>
    private void OnRowChanged(SlotRow row)
    {
        if (_currentProfileKey is null || row.IsGlobalOverride)
        {
            row.SetDirty(false);
            return;
        }

        string current = SerializeAction(row.BuildAction());
        string saved = _snapshot.TryGetValue(_currentProfileKey, out var d) && d.TryGetValue(row.Slot.Id, out var s)
            ? s
            : "∅";

        row.SetDirty(current != saved);
    }

    /// <summary>Called after a successful Save: re-baselines the snapshot and clears all unsaved markers.</summary>
    public void MarkSaved()
    {
        CaptureSnapshot();
        foreach (var row in _currentRows)
            row.SetDirty(false);
    }

    private void OnProfileSelectionChanged(object? sender, EventArgs e)
    {
        CommitCurrentProfile();

        var selected = _profileList.SelectedItem as string;
        _currentProfileKey = selected switch
        {
            "Global" => "Global",
            "Default" => "default",
            null => null,
            _ => selected,
        };

        RebindSlotRows();
    }

    private Dictionary<string, BindingAction>? GetTargetDict(string? profileKey)
    {
        if (profileKey is null)
            return null;

        if (profileKey == "Global")
            return Config.Global;

        if (!Config.Profiles.TryGetValue(profileKey, out var dict))
        {
            dict = new Dictionary<string, BindingAction>();
            Config.Profiles[profileKey] = dict;
        }

        return dict;
    }

    private void RebindSlotRows()
    {
        var target = GetTargetDict(_currentProfileKey);
        if (target is null)
            return;

        bool isGlobalView = _currentProfileKey == "Global";

        _slotsPanel.SuspendLayout();
        try
        {
            foreach (var row in _currentRows)
            {
                bool globalOverride = !isGlobalView && Config.Global.ContainsKey(row.Slot.Id);
                var source = globalOverride ? Config.Global : target;
                source.TryGetValue(row.Slot.Id, out var existing);

                row.Rebind(existing, globalOverride);
                OnRowChanged(row);   // refresh the unsaved marker against the saved snapshot
            }
        }
        finally
        {
            _slotsPanel.ResumeLayout(true);
        }
    }

    private void AddRow(SlotRow row)
    {
        int r = _slotsPanel.RowCount;
        _slotsPanel.RowCount = r + 1;
        _slotsPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _slotsPanel.Controls.Add(row.Label, 0, r);
        _slotsPanel.Controls.Add(row.TypeCombo, 1, r);
        _slotsPanel.Controls.Add(row.ValueHost, 2, r);
        _slotsPanel.Controls.Add(row.UnsetButton, 3, r);
    }

    private void OnResetAllClicked(object? sender, EventArgs e)
    {
        var profileName = _profileList.SelectedItem as string ?? "this profile";

        var result = MessageBox.Show(
            $"Clear all bindings in \"{profileName}\"?",
            "MouseRemapper",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);

        if (result != DialogResult.Yes)
            return;

        foreach (var row in _currentRows)
        {
            if (!row.IsGlobalOverride)
                row.ResetToUnset();
        }
    }

    /// <summary>Writes the currently displayed rows back into the config's working dictionary.</summary>
    public void CommitCurrentProfile()
    {
        if (_currentProfileKey is null)
            return;

        var target = GetTargetDict(_currentProfileKey);
        if (target is null)
            return;

        bool isGlobalView = _currentProfileKey == "Global";

        foreach (var row in _currentRows)
        {
            if (row.IsGlobalOverride)
                continue; // read-only display, don't write back

            var action = row.BuildAction();

            if (action is null)
            {
                target.Remove(row.Slot.Id);
            }
            else
            {
                target[row.Slot.Id] = action;
            }
        }

        // Global view never has "global override" rows by definition; nothing else to do.
        _ = isGlobalView;
    }

    private void OnAddProfileClicked(object? sender, EventArgs e)
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Select game/app executable",
            Filter = "Executables (*.exe)|*.exe",
        };

        if (dialog.ShowDialog() != DialogResult.OK)
            return;

        var processName = Path.GetFileName(dialog.FileName);

        if (!Config.Profiles.ContainsKey(processName))
            Config.Profiles[processName] = new Dictionary<string, BindingAction>();

        RefreshProfileList();
        _profileList.SelectedItem = processName;
    }

    private void OnRemoveProfileClicked(object? sender, EventArgs e)
    {
        var selected = _profileList.SelectedItem as string;
        if (selected is null || selected == "Global" || selected == "Default")
            return;

        Config.Profiles.Remove(selected);
        Config.ProfileNames.Remove(selected);
        _currentProfileKey = null;
        RefreshProfileList();
        _profileList.SelectedIndex = 0;
    }
}

/// <summary>TableLayoutPanel doesn't expose DoubleBuffered; flickers badly on bulk row rebuilds without it.</summary>
internal sealed class DoubleBufferedTableLayoutPanel : TableLayoutPanel
{
    public DoubleBufferedTableLayoutPanel()
    {
        DoubleBuffered = true;
    }
}

/// <summary>UI controls + state for a single slot's binding row.</summary>
internal sealed class SlotRow
{
    public SlotDefinition Slot { get; }
    public Label Label { get; }
    public ComboBox TypeCombo { get; }
    public Button UnsetButton { get; }
    public ComboBox SendBox { get; }
    public NumericUpDown IntervalNumeric { get; }
    public Button EditStepsButton { get; }
    public FlowLayoutPanel ValueHost { get; }
    public Label DirtyMarker { get; }
    public bool IsGlobalOverride { get; private set; }

    /// <summary>Raised when the user changes this row (not during programmatic Rebind).</summary>
    public event Action? Changed;

    private readonly Label _unitLabel;
    private readonly ToolTip _typeTip = new();
    private List<SequenceStep> _steps = new();
    private string _holdKey = "";
    private int? _keyHoldMs;
    private int? _settleMs;
    private bool _suppressChange;
    private readonly (string Display, string Type, string Help)[] _actionTypes;
    private readonly SequenceLibrary _library;
    private readonly ComboBox _seqRefCombo;

    public SlotRow(SlotDefinition slot, (string Display, string Type, string Help)[] actionTypes, SequenceLibrary library)
    {
        Slot = slot;
        _actionTypes = actionTypes;
        _library = library;

        Label = new Label
        {
            Text = slot.Label,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
        };

        TypeCombo = new ComboBox
        {
            Dock = DockStyle.Fill,
            DropDownStyle = ComboBoxStyle.DropDownList,
        };
        foreach (var (display, _, _) in actionTypes)
            TypeCombo.Items.Add(display);
        // The control itself is column-clamped to ~110px; widen just the drop-down list so long
        // labels like "Toggle (hold until pressed again)" aren't clipped.
        TypeCombo.DropDownWidth = actionTypes.Max(t => TextRenderer.MeasureText(t.Display, TypeCombo.Font).Width) + 30;

        UnsetButton = new Button { Text = "Reset binding", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3) };
        UnsetButton.Click += (_, _) => ResetToUnset();

        // Value controls share one left-to-right host; only the relevant ones are visible
        // per type, so the active control sits right after the type box (no empty gaps).
        SendBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDown,                 // editable: pick a named key OR type anything
            AutoCompleteMode = AutoCompleteMode.Suggest,            // Suggest, not SuggestAppend (append eats keystrokes)
            AutoCompleteSource = AutoCompleteSource.ListItems,
            Sorted = true,
            Margin = new Padding(0, 2, 4, 2),
        };
        SendBox.Items.AddRange(InputSender.KeyNameSuggestions);
        SendBox.TextChanged += (_, _) => { UpdateSendBoxWidth(); RaiseChanged(); };
        // WinForms re-selects the combo's text *after* Leave fires, so a synchronous clear gets
        // overwritten and the box stays highlighted. Defer the clear so it runs last.
        SendBox.Leave += (_, _) =>
        {
            if (SendBox.IsHandleCreated)
                SendBox.BeginInvoke(new Action(() =>
                {
                    SendBox.SelectionStart = SendBox.Text.Length;
                    SendBox.SelectionLength = 0;
                }));
        };

        IntervalNumeric = new NumericUpDown
        {
            Width = 70,
            Minimum = 1,
            Maximum = 60000,
            Value = 100,
            Margin = new Padding(0, 2, 3, 2),
        };
        IntervalNumeric.ValueChanged += (_, _) => RaiseChanged();

        _unitLabel = new Label { AutoSize = true, Text = "ms", Margin = new Padding(0, 6, 6, 0) };

        EditStepsButton = new Button { Text = "Edit Steps...", AutoSize = true, Margin = new Padding(0, 1, 3, 1) };
        EditStepsButton.Click += OnEditStepsClicked;

        // Picker for "Named sequence" bindings — lists the shared library by name.
        _seqRefCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 160,
            Margin = new Padding(0, 2, 4, 2),
        };
        _seqRefCombo.SelectedIndexChanged += (_, _) => { UpdateSeqRefColor(); RaiseChanged(); };
        PopulateSeqNames(null);

        DirtyMarker = new Label
        {
            AutoSize = true,
            Text = "● unsaved",
            ForeColor = Color.DarkOrange,
            Visible = false,
            Margin = new Padding(4, 6, 3, 0),
        };

        ValueHost = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(3),
            Anchor = AnchorStyles.Left,
        };
        ValueHost.Controls.Add(SendBox);
        ValueHost.Controls.Add(_seqRefCombo);
        ValueHost.Controls.Add(IntervalNumeric);
        ValueHost.Controls.Add(_unitLabel);
        ValueHost.Controls.Add(EditStepsButton);
        ValueHost.Controls.Add(DirtyMarker);

        TypeCombo.SelectedIndexChanged += (_, _) => { UpdateVisibility(); UpdateTypeTooltip(); RaiseChanged(); };

        Rebind(null, false);
    }

    private void RaiseChanged()
    {
        if (!_suppressChange)
            Changed?.Invoke();
    }

    /// <summary>Shows/hides this row's "unsaved" marker (never shown for read-only global-override rows).</summary>
    public void SetDirty(bool dirty) => DirtyMarker.Visible = dirty && !IsGlobalOverride;

    private void UpdateTypeTooltip()
    {
        int i = TypeCombo.SelectedIndex;
        if (i >= 0)
            _typeTip.SetToolTip(TypeCombo, _actionTypes[i].Help);
    }

    /// <summary>Repopulates this row's controls for a different profile's binding (rows are reused across profile switches).</summary>
    public void Rebind(BindingAction? existing, bool isGlobalOverride)
    {
        _suppressChange = true;  // programmatic repopulation must not mark the row "unsaved"
        try
        {
            IsGlobalOverride = isGlobalOverride;
            Label.Text = isGlobalOverride ? $"{Slot.Label}  (set globally)" : Slot.Label;

            _steps = new List<SequenceStep>();
            _holdKey = "";
            _keyHoldMs = null;
            _settleMs = null;
            SendBox.Text = "";
            _seqRefCombo.SelectedIndex = -1;
            IntervalNumeric.Value = 100;

            LoadExisting(existing);
            UpdateVisibility();

            TypeCombo.Enabled = !isGlobalOverride;
            UnsetButton.Enabled = !isGlobalOverride;
            SendBox.Enabled = !isGlobalOverride;
            _seqRefCombo.Enabled = !isGlobalOverride;
            IntervalNumeric.Enabled = !isGlobalOverride;
            EditStepsButton.Enabled = !isGlobalOverride;

            // Setting .Text auto-selects the value; clear it so the box isn't left highlighted on profile switch.
            SendBox.SelectionStart = SendBox.Text.Length;
            SendBox.SelectionLength = 0;
        }
        finally
        {
            _suppressChange = false;
        }
    }

    /// <summary>Clears this row back to "(unset)" (removing the binding on next commit).</summary>
    public void ResetToUnset()
    {
        TypeCombo.SelectedIndex = 0;
        SendBox.Text = "";
        _seqRefCombo.SelectedIndex = -1;
        IntervalNumeric.Value = 100;
        _steps = new List<SequenceStep>();
        _holdKey = "";
        _keyHoldMs = null;
        _settleMs = null;
    }

    private void LoadExisting(BindingAction? existing)
    {
        if (existing is null)
        {
            TypeCombo.SelectedIndex = 0; // "(unset)"
            return;
        }

        // "combo" was merged into "key" (same engine) — map old configs onto the merged option.
        var lookupType = existing.Type == "combo" ? "key" : existing.Type;
        int index = Array.FindIndex(_actionTypes, t => t.Type == lookupType);
        TypeCombo.SelectedIndex = index >= 0 ? index : 0;

        SendBox.Text = existing.Send ?? "";

        if (existing.IntervalMs is { } interval)
            IntervalNumeric.Value = Math.Clamp(interval, (int)IntervalNumeric.Minimum, (int)IntervalNumeric.Maximum);

        if (existing.Dpi is { } dpi)
            IntervalNumeric.Value = Math.Clamp(dpi, (int)IntervalNumeric.Minimum, (int)IntervalNumeric.Maximum);

        if (existing.Steps is not null)
            _steps = existing.Steps.Select(s => new SequenceStep { Send = s.Send, DelayAfterMs = s.DelayAfterMs }).ToList();

        _holdKey = existing.HoldKey ?? "";
        _keyHoldMs = existing.KeyHoldMs;
        _settleMs = existing.HoldKeySettleMs;

        if (existing.Type == "sequence-ref")
            PopulateSeqNames(existing.SequenceName);
    }

    private void UpdateVisibility()
    {
        var type = SelectedType();

        SendBox.Visible = type is "key" or "combo" or "toggle" or "hold-repeat";
        _seqRefCombo.Visible = type == "sequence-ref";
        bool showNumeric = type is "hold-repeat" or "dpi-hold";
        IntervalNumeric.Visible = showNumeric;
        _unitLabel.Visible = showNumeric;
        _unitLabel.Text = type == "dpi-hold" ? "DPI" : "ms";
        EditStepsButton.Visible = type == "sequence";

        UpdateSendBoxWidth();
    }

    /// <summary>Sizes the value dropdown to fit its text (plus room for the dropdown arrow) instead of stretching the row.</summary>
    private void UpdateSendBoxWidth()
    {
        int textWidth = TextRenderer.MeasureText(SendBox.Text, SendBox.Font).Width;
        SendBox.Width = Math.Max(120, textWidth + 44);   // + dropdown arrow + padding
    }

    private string SelectedType()
    {
        int index = TypeCombo.SelectedIndex;
        return index >= 0 ? _actionTypes[index].Type : "none";
    }

    private void OnEditStepsClicked(object? sender, EventArgs e)
    {
        using var editor = new MacroStepEditor(_steps, _holdKey, _keyHoldMs, _settleMs, _library.Defaults);
        if (editor.ShowDialog() == DialogResult.OK)
        {
            _steps = editor.Steps;
            _holdKey = editor.HoldKey;
            _keyHoldMs = editor.KeyHoldMs;
            _settleMs = editor.HoldKeySettleMs;
            RaiseChanged();
        }
    }

    /// <summary>Rebuilds the named-sequence dropdown from the library, keeping the current selection
    /// (a now-deleted name stays as an item so it remains visible and gets flagged red).</summary>
    public void RefreshSequenceNames() => PopulateSeqNames(_seqRefCombo.SelectedItem as string);

    private void PopulateSeqNames(string? selected)
    {
        bool prevSuppress = _suppressChange;
        _suppressChange = true;   // repopulation isn't a user edit
        try
        {
            _seqRefCombo.BeginUpdate();
            _seqRefCombo.Items.Clear();
            foreach (var name in _library.Sequences.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                _seqRefCombo.Items.Add(name);

            if (!string.IsNullOrEmpty(selected))
            {
                if (!_library.Sequences.ContainsKey(selected))
                    _seqRefCombo.Items.Add(selected);   // keep a deleted reference visible & selectable
                _seqRefCombo.SelectedItem = selected;
            }
            else
            {
                _seqRefCombo.SelectedIndex = -1;
            }

            _seqRefCombo.EndUpdate();
        }
        finally
        {
            _suppressChange = prevSuppress;
        }

        UpdateSeqRefColor();
    }

    private void UpdateSeqRefColor()
    {
        var name = _seqRefCombo.SelectedItem as string;
        bool missing = !string.IsNullOrEmpty(name) && !_library.Sequences.ContainsKey(name);
        _seqRefCombo.ForeColor = missing ? Color.Firebrick : SystemColors.WindowText;
    }

    /// <summary>Builds the BindingAction for this row, or null if unset.</summary>
    public BindingAction? BuildAction()
    {
        var type = SelectedType();

        if (type == "none")
            return null;

        var action = new BindingAction { Type = type };

        switch (type)
        {
            case "key":
            case "combo":
            case "toggle":
                action.Send = SendBox.Text.Trim();
                break;

            case "hold-repeat":
                action.Send = SendBox.Text.Trim();
                action.IntervalMs = (int)IntervalNumeric.Value;
                break;

            case "sequence":
                action.Steps = _steps.Count > 0 ? _steps : new List<SequenceStep>();
                action.HoldKey = string.IsNullOrWhiteSpace(_holdKey) ? null : _holdKey.Trim();
                action.KeyHoldMs = _keyHoldMs;
                action.HoldKeySettleMs = _settleMs;
                break;

            case "sequence-ref":
                action.SequenceName = _seqRefCombo.SelectedItem as string;
                break;

            case "dpi-hold":
                action.Dpi = (int)IntervalNumeric.Value;
                break;
        }

        return action;
    }
}
