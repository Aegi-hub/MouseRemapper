using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace MouseRemapper;

/// <summary>
/// "Add Device" wizard: captures raw input from a new device while the user presses
/// its buttons/wheel, lets them confirm/rename the detected slots, and writes a new
/// entry + empty config file to the device registry.
/// </summary>
internal sealed partial class DeviceRegistration : Form
{
    private const int WM_INPUT = 0x00FF;
    private const int RIDEV_INPUTSINK = 0x00000100;
    private const int RID_INPUT = 0x10000003;
    private const int RIM_TYPEMOUSE = 0;
    private const int RIM_TYPEKEYBOARD = 1;
    private const ushort RI_KEY_BREAK = 1;
    private const ushort RI_MOUSE_HWHEEL = 0x0800;
    private const uint RIDI_DEVICENAME = 0x20000007;

    private readonly DeviceRegistry _registry;
    private readonly List<CapturedInput> _captured = new();
    private bool _capturing = true;

    private readonly ListBox _logBox;
    private readonly DataGridView _grid;
    private readonly TextBox _nameBox;
    private readonly Button _doneButton;
    private readonly Button _saveButton;

    public DeviceRegistration(DeviceRegistry registry)
    {
        _registry = registry;

        Text = "Add Device";
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Width = 600;
        Height = 520;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;

        var instructions = new Label
        {
            Dock = DockStyle.Top,
            Height = 50,
            Text = "Press the grid buttons, mouse buttons, and/or scroll tilt directions you want to remap " +
                   "on the new device. Each unique input will be listed below. Click 'Done Capturing' when finished.",
            Padding = new Padding(8),
        };

        _logBox = new ListBox { Dock = DockStyle.Top, Height = 180 };

        _grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            Visible = false,
        };
        _grid.Columns.Add("Id", "Slot ID");
        _grid.Columns.Add("Label", "Label");
        _grid.Columns.Add("Info", "Detected Input");
        _grid.Columns["Info"].ReadOnly = true;

        var namePanel = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, Visible = false };
        namePanel.Controls.Add(new Label { Text = "Device name:", AutoSize = true, Padding = new Padding(0, 8, 8, 0) });
        _nameBox = new TextBox { Width = 200 };
        namePanel.Controls.Add(_nameBox);
        _namePanel = namePanel;

        var buttonPanel = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft };
        _saveButton = new Button { Text = "Save", Width = 80, Visible = false };
        var cancelButton = new Button { Text = "Cancel", Width = 80, DialogResult = DialogResult.Cancel };
        _doneButton = new Button { Text = "Done Capturing", Width = 110 };

        _saveButton.Click += OnSaveClicked;
        _doneButton.Click += OnDoneClicked;

        buttonPanel.Controls.Add(cancelButton);
        buttonPanel.Controls.Add(_saveButton);
        buttonPanel.Controls.Add(_doneButton);

        Controls.Add(_grid);
        Controls.Add(namePanel);
        Controls.Add(buttonPanel);
        Controls.Add(_logBox);
        Controls.Add(instructions);

        CancelButton = cancelButton;

        Load += OnLoad;
    }

    private readonly FlowLayoutPanel _namePanel;

    private void OnLoad(object? sender, EventArgs e)
    {
        var rid = new RAWINPUTDEVICE[2];
        rid[0].usUsagePage = 0x01;
        rid[0].usUsage = 0x06; // Keyboard
        rid[0].dwFlags = RIDEV_INPUTSINK;
        rid[0].hwndTarget = Handle;

        rid[1].usUsagePage = 0x01;
        rid[1].usUsage = 0x02; // Mouse
        rid[1].dwFlags = RIDEV_INPUTSINK;
        rid[1].hwndTarget = Handle;

        RegisterRawInputDevices(rid, (uint)rid.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_INPUT && _capturing)
        {
            HandleRawInput(m.LParam);
        }
        base.WndProc(ref m);
    }

    private void HandleRawInput(IntPtr hRawInput)
    {
        uint size = 0;
        GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>());
        if (size == 0)
            return;

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(hRawInput, RID_INPUT, buffer, ref size, (uint)Marshal.SizeOf<RAWINPUTHEADER>()) != size)
                return;

            var raw = Marshal.PtrToStructure<RAWINPUT>(buffer);
            string devicePath = GetDeviceName(raw.header.hDevice);
            if (string.IsNullOrEmpty(devicePath))
                return;

            var vidPid = VidPidRegex().Match(devicePath) is { Success: true } vm ? vm.Value : null;
            var iface = InterfaceRegex().Match(devicePath) is { Success: true } im ? im.Value : "";

            if (vidPid is null)
                return;

            if (raw.header.dwType == RIM_TYPEKEYBOARD)
            {
                var kb = raw.data.keyboard;
                if ((kb.Flags & RI_KEY_BREAK) != 0)
                    return; // only react to key-down

                AddCapture(new CapturedInput
                {
                    VidPid = vidPid,
                    Interface = iface,
                    InputType = "key",
                    VKey = kb.VKey,
                });
            }
            else if (raw.header.dwType == RIM_TYPEMOUSE)
            {
                var ms = raw.data.mouse;
                if (ms.usButtonFlags == 0)
                    return;

                if ((ms.usButtonFlags & RI_MOUSE_HWHEEL) != 0)
                {
                    short delta = unchecked((short)ms.usButtonData);
                    AddCapture(new CapturedInput
                    {
                        VidPid = vidPid,
                        Interface = iface,
                        InputType = "mouse-hwheel",
                        HWheelDirection = delta > 0 ? 1 : -1,
                    });
                    return;
                }

                // Only react to "down" flags (odd bits: 0x01, 0x04, 0x10, 0x40, 0x100).
                foreach (var flag in new ushort[] { 0x0001, 0x0004, 0x0010, 0x0040, 0x0100 })
                {
                    if ((ms.usButtonFlags & flag) != 0)
                    {
                        AddCapture(new CapturedInput
                        {
                            VidPid = vidPid,
                            Interface = iface,
                            InputType = "mouse-button",
                            ButtonFlags = flag,
                        });
                    }
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void AddCapture(CapturedInput input)
    {
        if (_captured.Any(c => c.Equals(input)))
            return;

        _captured.Add(input);
        _logBox.Items.Add(input.Describe());
    }

    private void OnDoneClicked(object? sender, EventArgs e)
    {
        _capturing = false;
        _doneButton.Enabled = false;

        if (_captured.Count == 0)
        {
            MessageBox.Show("No inputs were captured.", "Add Device", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // If multiple devices' inputs were captured, keep only the most common VidPid.
        var dominantVidPid = _captured
            .GroupBy(c => c.VidPid)
            .OrderByDescending(g => g.Count())
            .First()
            .Key;

        var filtered = _captured.Where(c => c.VidPid == dominantVidPid).ToList();
        _captured.Clear();
        _captured.AddRange(filtered);

        AssignSuggestedIds();

        _grid.Rows.Clear();
        foreach (var c in _captured)
            _grid.Rows.Add(c.SuggestedId, c.SuggestedLabel, c.Describe());

        _logBox.Visible = false;
        _grid.Visible = true;
        _namePanel.Visible = true;
        _saveButton.Visible = true;
    }

    private void AssignSuggestedIds()
    {
        var usedIds = new HashSet<string>();

        foreach (var c in _captured)
        {
            string id = c.InputType switch
            {
                "key" => KeySlotId(c.VKey),
                "mouse-button" => c.ButtonFlags switch
                {
                    0x0001 => "left-click",
                    0x0004 => "right-click",
                    0x0010 => "middle-click",
                    0x0040 => "button4",
                    0x0100 => "button5",
                    _ => "mouse-button",
                },
                "mouse-hwheel" => c.HWheelDirection > 0 ? "tilt-right" : "tilt-left",
                _ => "input",
            };

            string baseId = id;
            int n = 2;
            while (!usedIds.Add(id))
                id = $"{baseId}-{n++}";

            c.SuggestedId = id;
            c.SuggestedLabel = c.InputType switch
            {
                "key" => $"Button (sends '{KeyDisplayChar(c.VKey)}')",
                "mouse-button" => c.ButtonFlags switch
                {
                    0x0001 => "Left Click",
                    0x0004 => "Right Click",
                    0x0010 => "Middle Click",
                    0x0040 => "Mouse Button 4",
                    0x0100 => "Mouse Button 5",
                    _ => "Mouse Button",
                },
                "mouse-hwheel" => c.HWheelDirection > 0 ? "Scroll Tilt Right" : "Scroll Tilt Left",
                _ => "Input",
            };
        }
    }

    private static string KeySlotId(int vkey)
    {
        if (vkey is >= 0x30 and <= 0x39) // '0'-'9'
            return ((char)vkey).ToString();
        if (vkey is >= 0x41 and <= 0x5A) // 'A'-'Z'
            return ((char)vkey).ToString().ToLowerInvariant();
        return vkey switch
        {
            0xBD => "minus",
            0xBB => "equals",
            _ => $"key-{vkey:X2}",
        };
    }

    private static string KeyDisplayChar(int vkey)
    {
        if (vkey is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A)
            return ((char)vkey).ToString();
        return vkey switch
        {
            0xBD => "-",
            0xBB => "=",
            _ => $"0x{vkey:X2}",
        };
    }

    private void OnSaveClicked(object? sender, EventArgs e)
    {
        var deviceName = _nameBox.Text.Trim();
        if (string.IsNullOrEmpty(deviceName))
        {
            MessageBox.Show("Please enter a device name.", "Add Device", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var slots = new List<SlotDefinition>();
        for (int i = 0; i < _grid.Rows.Count; i++)
        {
            var row = _grid.Rows[i];
            if (row.IsNewRow)
                continue;

            var id = Convert.ToString(row.Cells["Id"].Value)?.Trim();
            var label = Convert.ToString(row.Cells["Label"].Value)?.Trim();
            if (string.IsNullOrEmpty(id))
                continue;

            var c = _captured[i];
            slots.Add(new SlotDefinition
            {
                Id = id,
                Label = string.IsNullOrEmpty(label) ? id : label,
                Interface = c.Interface,
                InputType = c.InputType,
                VKey = c.VKey,
                ButtonFlags = c.ButtonFlags,
                HWheelDirection = c.HWheelDirection,
            });
        }

        if (slots.Count == 0)
        {
            MessageBox.Show("No slots to save.", "Add Device", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var configFile = MakeConfigFileName(deviceName);

        var entry = new DeviceRegistryEntry
        {
            Name = deviceName,
            VidPid = _captured[0].VidPid,
            Interfaces = slots.Select(s => s.Interface).Where(i => i.Length > 0).Distinct().ToList(),
            ConfigFile = configFile,
            Slots = slots,
        };

        _registry.Devices.Add(entry);
        ConfigManager.SaveRegistry(_registry);
        ConfigManager.SaveDeviceConfig(configFile, new DeviceConfig());

        DialogResult = DialogResult.OK;
        Close();
    }

    private string MakeConfigFileName(string deviceName)
    {
        var baseName = string.Concat(deviceName.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-'));
        while (baseName.Contains("--"))
            baseName = baseName.Replace("--", "-");
        baseName = baseName.Trim('-');
        if (string.IsNullOrEmpty(baseName))
            baseName = "device";

        var fileName = $"{baseName}.json";
        int n = 2;
        while (_registry.Devices.Any(d => d.ConfigFile == fileName))
            fileName = $"{baseName}-{n++}.json";

        return fileName;
    }

    private static string GetDeviceName(IntPtr hDevice)
    {
        uint size = 0;
        GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, IntPtr.Zero, ref size);
        if (size == 0)
            return "";

        var buffer = Marshal.AllocHGlobal((int)size * 2);
        try
        {
            GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, buffer, ref size);
            return Marshal.PtrToStringUni(buffer) ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [GeneratedRegex(@"VID_[0-9A-Fa-f]{4}&PID_[0-9A-Fa-f]{4}")]
    private static partial Regex VidPidRegex();

    [GeneratedRegex(@"MI_[0-9A-Fa-f]{2}")]
    private static partial Regex InterfaceRegex();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] pRawInputDevices, uint uiNumDevices, uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWMOUSE
    {
        public ushort usFlags;
        public ushort usPadding;
        public ushort usButtonFlags;
        public ushort usButtonData;
        public uint ulRawButtons;
        public int lLastX;
        public int lLastY;
        public uint ulExtraInformation;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct RAWINPUTUNION
    {
        [FieldOffset(0)]
        public RAWMOUSE mouse;
        [FieldOffset(0)]
        public RAWKEYBOARD keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUT
    {
        public RAWINPUTHEADER header;
        public RAWINPUTUNION data;
    }
}

internal sealed class CapturedInput : IEquatable<CapturedInput>
{
    public string VidPid { get; set; } = "";
    public string Interface { get; set; } = "";
    public string InputType { get; set; } = "";
    public int VKey { get; set; }
    public int ButtonFlags { get; set; }
    public int HWheelDirection { get; set; }

    public string SuggestedId { get; set; } = "";
    public string SuggestedLabel { get; set; } = "";

    public string Describe() =>
        $"{VidPid}{(Interface.Length > 0 ? "&" + Interface : "")} - {InputType}" + InputType switch
        {
            "key" => $" VKey=0x{VKey:X2}",
            "mouse-button" => $" Flags=0x{ButtonFlags:X4}",
            "mouse-hwheel" => $" Direction={(HWheelDirection > 0 ? "right" : "left")}",
            _ => "",
        };

    public bool Equals(CapturedInput? other) =>
        other is not null &&
        VidPid == other.VidPid &&
        Interface == other.Interface &&
        InputType == other.InputType &&
        VKey == other.VKey &&
        ButtonFlags == other.ButtonFlags &&
        HWheelDirection == other.HWheelDirection;

    public override bool Equals(object? obj) => Equals(obj as CapturedInput);

    public override int GetHashCode() => HashCode.Combine(VidPid, Interface, InputType, VKey, ButtonFlags, HWheelDirection);
}
