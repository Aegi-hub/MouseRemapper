using System.Runtime.InteropServices;

namespace MouseRemapper;

/// <summary>
/// Hidden window that registers for raw keyboard and mouse input, matches incoming
/// events against the interfaces/slots of registered devices, and raises
/// <see cref="SlotInput"/> for presses and releases on recognized slots.
/// </summary>
internal sealed class RawInputListener : NativeWindow, IDisposable
{
    private const int WM_INPUT = 0x00FF;
    private const int RIDEV_INPUTSINK = 0x00000100;
    private const int RID_INPUT = 0x10000003;
    private const int RIM_TYPEMOUSE = 0;
    private const int RIM_TYPEKEYBOARD = 1;
    private const ushort RI_KEY_BREAK = 1;
    private const ushort RI_MOUSE_HWHEEL = 0x0800;
    private const uint RIDI_DEVICENAME = 0x20000007;

    private readonly List<DeviceRegistryEntry> _devices;

    // The wheel auto-repeats HWHEEL events (~every 50-100ms) while tilted, so a brief
    // tilt would otherwise fire the bound action several times. Suppress repeats
    // arriving within this window of the last accepted event, per slot.
    private const long HWheelThrottleMs = 150;
    private readonly Dictionary<string, long> _lastHWheelFire = new();

    /// <param name="device">The device whose slot fired.</param>
    /// <param name="slot">The slot definition that matched.</param>
    /// <param name="isPress">True for press/down, false for release/up.</param>
    public event Action<DeviceRegistryEntry, SlotDefinition, bool>? SlotInput;

    /// <summary>
    /// Raised on any input (including plain movement) from a registered device.
    /// Used as a "the device is awake right now" signal for hardware control.
    /// </summary>
    public event Action<DeviceRegistryEntry>? DeviceActivity;

    public RawInputListener(IEnumerable<DeviceRegistryEntry> devices)
    {
        _devices = devices.ToList();

        var cp = new CreateParams
        {
            Caption = "MouseRemapperRawInput",
            X = 0,
            Y = 0,
            Width = 0,
            Height = 0,
            Style = 0,
        };
        CreateHandle(cp);

        var rid = new RAWINPUTDEVICE[2];
        rid[0].usUsagePage = 0x01; // Generic Desktop
        rid[0].usUsage = 0x06;     // Keyboard
        rid[0].dwFlags = RIDEV_INPUTSINK;
        rid[0].hwndTarget = Handle;

        rid[1].usUsagePage = 0x01; // Generic Desktop
        rid[1].usUsage = 0x02;     // Mouse
        rid[1].dwFlags = RIDEV_INPUTSINK;
        rid[1].hwndTarget = Handle;

        if (!RegisterRawInputDevices(rid, (uint)rid.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
        {
            throw new InvalidOperationException("Failed to register for raw input.");
        }
    }

    /// <summary>Replaces the set of devices to match against (e.g. after a config reload or Add Device).</summary>
    public void UpdateDevices(IEnumerable<DeviceRegistryEntry> devices)
    {
        _devices.Clear();
        _devices.AddRange(devices);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_INPUT)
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

            var match = MatchDevice(devicePath);
            if (match is null)
                return;

            var (device, iface) = match.Value;

            DeviceActivity?.Invoke(device);

            if (raw.header.dwType == RIM_TYPEKEYBOARD)
            {
                HandleKeyboard(device, iface, raw.data.keyboard);
            }
            else if (raw.header.dwType == RIM_TYPEMOUSE)
            {
                HandleMouse(device, iface, raw.data.mouse);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void HandleKeyboard(DeviceRegistryEntry device, string iface, RAWKEYBOARD kb)
    {
        bool isPress = (kb.Flags & RI_KEY_BREAK) == 0;

        var slot = device.Slots.FirstOrDefault(s =>
            s.Interface == iface && s.InputType == "key" && s.VKey == kb.VKey);

        if (slot is not null)
        {
            SlotInput?.Invoke(device, slot, isPress);
        }
    }

    private void HandleMouse(DeviceRegistryEntry device, string iface, RAWMOUSE ms)
    {
        if (ms.usButtonFlags == 0)
            return;

        // Horizontal wheel tilt: momentary, no separate release event from the device.
        if ((ms.usButtonFlags & RI_MOUSE_HWHEEL) != 0)
        {
            short delta = unchecked((short)ms.usButtonData);
            int direction = delta > 0 ? 1 : -1;

            var tiltSlot = device.Slots.FirstOrDefault(s =>
                s.Interface == iface && s.InputType == "mouse-hwheel" && s.HWheelDirection == direction);

            if (tiltSlot is not null)
            {
                string throttleKey = $"{device.Name}:{tiltSlot.Id}";
                long now = Environment.TickCount64;

                if (_lastHWheelFire.TryGetValue(throttleKey, out var last) && now - last < HWheelThrottleMs)
                    return;

                _lastHWheelFire[throttleKey] = now;
                SlotInput?.Invoke(device, tiltSlot, true);
                SlotInput?.Invoke(device, tiltSlot, false);
            }
            return;
        }

        // Button down/up: by convention, the "up" flag is the "down" flag shifted left by one bit.
        foreach (var slot in device.Slots.Where(s => s.Interface == iface && s.InputType == "mouse-button"))
        {
            if ((ms.usButtonFlags & slot.ButtonFlags) != 0)
            {
                SlotInput?.Invoke(device, slot, true);
            }
            else if ((ms.usButtonFlags & (slot.ButtonFlags << 1)) != 0)
            {
                SlotInput?.Invoke(device, slot, false);
            }
        }
    }

    private (DeviceRegistryEntry device, string iface)? MatchDevice(string devicePath)
    {
        foreach (var device in _devices)
        {
            if (!devicePath.Contains(device.VidPid, StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var iface in device.Interfaces)
            {
                if (devicePath.Contains(iface, StringComparison.OrdinalIgnoreCase))
                    return (device, iface);
            }
        }

        return null;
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

    public void Dispose()
    {
        if (Handle != IntPtr.Zero)
            DestroyHandle();
    }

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
