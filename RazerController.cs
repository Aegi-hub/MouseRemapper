using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MouseRemapper;

/// <summary>
/// Talks to a Razer device over HID feature reports using the protocol documented
/// by the OpenRazer project: 90-byte reports (prefixed with a 0x00 HID report ID)
/// sent to the interface exposing 91-byte feature reports.
///
/// Wireless note: the HyperSpeed receiver answers status 0x04 (timeout) whenever the
/// mouse's radio link is parked (idle/asleep). Callers should only invoke this right
/// after seeing input from the device, which guarantees the link is up.
/// </summary>
internal sealed class RazerController : IDisposable
{
    // Transaction ID for the Naga V2 HyperSpeed receiver per OpenRazer (razermouse_driver.c).
    private const byte TransactionId = 0x1f;
    private const byte VarStore = 0x01;
    private const byte NoStore = 0x00;

    private const byte StatusSuccess = 0x02;
    private const byte StatusNotSupported = 0x05;

    private readonly string _vidPid;
    private readonly object _lock = new();
    private SafeFileHandle? _handle;

    public RazerController(string vidPid)
    {
        // Raw-input style "VID_1532&PID_00B4" -> HID path style "vid_1532&pid_00b4".
        _vidPid = vidPid.ToLowerInvariant();
    }

    public bool TrySetDpi(int dpi)
    {
        dpi = Math.Clamp(dpi, 100, 30000);
        var args = new byte[]
        {
            VarStore,
            (byte)(dpi >> 8), (byte)(dpi & 0xFF),  // X, big-endian
            (byte)(dpi >> 8), (byte)(dpi & 0xFF),  // Y
            0x00, 0x00,
        };
        return RoundTrip(commandClass: 0x04, commandId: 0x05, dataSize: 0x07, args, out _);
    }

    public bool TryGetDpi(out int dpi)
    {
        dpi = 0;
        if (!RoundTrip(commandClass: 0x04, commandId: 0x85, dataSize: 0x07, new[] { NoStore }, out var response))
            return false;

        dpi = (response[10] << 8) | response[11];
        return dpi > 0;
    }

    public bool TrySetPollingRate(int hz)
    {
        // Encoding is the divisor of 1000 Hz. 250 (0x04) isn't in OpenRazer's list,
        // but Synapse offers it for this mouse; verified working via read-back.
        byte encoded = hz switch
        {
            1000 => 0x01,
            500 => 0x02,
            250 => 0x04,
            125 => 0x08,
            _ => 0x00,
        };
        if (encoded == 0x00)
            return false;

        return RoundTrip(commandClass: 0x00, commandId: 0x05, dataSize: 0x01, new[] { encoded }, out _);
    }

    public bool TryGetPollingRate(out int hz)
    {
        hz = 0;
        if (!RoundTrip(commandClass: 0x00, commandId: 0x85, dataSize: 0x01, Array.Empty<byte>(), out var response))
            return false;

        hz = response[9] switch { 0x01 => 1000, 0x02 => 500, 0x04 => 250, 0x08 => 125, _ => 0 };
        return hz > 0;
    }

    /// <summary>
    /// Writes the onboard DPI stage list (max 5) and the active stage (1-based).
    /// Stored with VARSTORE so the mouse's own DPI up/down buttons cycle these stages.
    /// </summary>
    public bool TrySetDpiStages(IReadOnlyList<int> stages, int activeStage)
    {
        if (stages.Count == 0)
            return false;

        int count = Math.Min(stages.Count, 5);
        activeStage = Math.Clamp(activeStage, 1, count);

        var args = new byte[3 + count * 7];
        args[0] = VarStore;
        args[1] = (byte)activeStage;
        args[2] = (byte)count;

        for (int i = 0; i < count; i++)
        {
            int dpi = Math.Clamp(stages[i], 100, 30000);
            int o = 3 + i * 7;
            args[o] = (byte)(i + 1);
            args[o + 1] = (byte)(dpi >> 8);
            args[o + 2] = (byte)(dpi & 0xFF);
            args[o + 3] = (byte)(dpi >> 8);
            args[o + 4] = (byte)(dpi & 0xFF);
        }

        return RoundTrip(commandClass: 0x04, commandId: 0x06, dataSize: 0x26, args, out _);
    }

    public bool TryGetDpiStages(out List<int> stages, out int activeStage)
    {
        stages = new List<int>();
        activeStage = 1;

        if (!RoundTrip(commandClass: 0x04, commandId: 0x86, dataSize: 0x26, new[] { VarStore }, out var response))
            return false;

        activeStage = response[10];
        int count = Math.Min((int)response[11], 5);

        for (int i = 0; i < count; i++)
        {
            int o = 12 + i * 7;
            stages.Add((response[o + 1] << 8) | response[o + 2]);
        }

        return stages.Count > 0;
    }

    /// <summary>Reads the mouse battery level as a 0-100 percentage (class 0x07 cmd 0x80).</summary>
    public bool TryGetBattery(out int percent)
    {
        percent = 0;
        if (!RoundTrip(commandClass: 0x07, commandId: 0x80, dataSize: 0x02, new byte[] { 0x00, 0x00 }, out var response))
            return false;

        percent = (int)Math.Round(response[10] / 255.0 * 100.0);
        return true;
    }

    /// <summary>
    /// Sends a command and reads the response, retrying through transient 0x04
    /// timeouts. Returns false if the device can't be found/opened, the command
    /// is unsupported, or no success within the retry budget (~1.5s).
    /// </summary>
    private bool RoundTrip(byte commandClass, byte commandId, byte dataSize, byte[] args, out byte[] response)
    {
        const int maxAttempts = 6;
        response = Array.Empty<byte>();

        lock (_lock)
        {
            var handle = EnsureOpen();
            if (handle is null)
                return false;

            var report = BuildReport(commandClass, commandId, dataSize, args);

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                if (!HidD_SetFeature(handle, report, report.Length))
                {
                    // Handle may be stale (dongle replugged) — re-enumerate once.
                    CloseHandle();
                    handle = EnsureOpen();
                    if (handle is null || !HidD_SetFeature(handle, report, report.Length))
                        return false;
                }

                Thread.Sleep(80);

                var buf = new byte[91];
                if (!HidD_GetFeature(handle, buf, buf.Length))
                    return false;

                if (buf[1] == StatusSuccess)
                {
                    response = buf;
                    return true;
                }

                if (buf[1] == StatusNotSupported)
                    return false;

                Thread.Sleep(150);
            }
        }

        return false;
    }

    private SafeFileHandle? EnsureOpen()
    {
        if (_handle is { IsInvalid: false, IsClosed: false })
            return _handle;

        var path = FindControlInterfacePath();
        if (path is null)
            return null;

        var handle = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            return null;

        _handle = handle;
        return handle;
    }

    private void CloseHandle()
    {
        _handle?.Dispose();
        _handle = null;
    }

    /// <summary>Finds this device's HID interface with 91-byte feature reports (the Razer control collection).</summary>
    private string? FindControlInterfacePath()
    {
        foreach (var path in HidEnumeration.EnumerateHidDevicePaths())
        {
            if (!path.Contains(_vidPid, StringComparison.OrdinalIgnoreCase))
                continue;

            using var handle = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid)
                continue;

            if (!HidD_GetPreparsedData(handle, out var preparsed))
                continue;

            try
            {
                HidP_GetCaps(preparsed, out var caps);
                if (caps.FeatureReportByteLength == 91)
                    return path;
            }
            finally
            {
                HidD_FreePreparsedData(preparsed);
            }
        }

        return null;
    }

    /// <summary>
    /// 91-byte buffer: [0] HID report ID 0x00, then the 90-byte razer_report.
    /// CRC = XOR of razer_report bytes 2..87 (buffer indices 3..88), stored at buffer[89].
    /// </summary>
    private static byte[] BuildReport(byte commandClass, byte commandId, byte dataSize, byte[] args)
    {
        var buf = new byte[91];
        buf[2] = TransactionId;
        buf[6] = dataSize;
        buf[7] = commandClass;
        buf[8] = commandId;
        Array.Copy(args, 0, buf, 9, args.Length);

        byte crc = 0;
        for (int i = 3; i <= 88; i++)
            crc ^= buf[i];
        buf[89] = crc;

        return buf;
    }

    public void Dispose() => CloseHandle();

    // ---- P/Invoke ----

    private const uint FILE_SHARE_READ = 0x01;
    private const uint FILE_SHARE_WRITE = 0x02;
    private const uint OPEN_EXISTING = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
}
