using System.Runtime.InteropServices;

namespace MouseRemapper;

/// <summary>
/// Sends synthetic keyboard/mouse input via SendInput, and tracks per-slot state
/// for toggle and hold-repeat action types.
/// </summary>
internal sealed class InputSender
{
    private const int INPUT_MOUSE = 0;
    private const int INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_XDOWN = 0x0080;
    private const uint MOUSEEVENTF_XUP = 0x0100;
    private const uint XBUTTON1 = 0x0001;
    private const uint XBUTTON2 = 0x0002;

    // Toggle state: true = the bound key/button is currently held down by us.
    private readonly Dictionary<string, bool> _toggleActive = new();

    // Hold-repeat timers, keyed by slot key.
    private readonly Dictionary<string, System.Threading.Timer> _holdRepeatTimers = new();

    // Sequence run queue, keyed by slot key, to avoid overlapping sequences on the same slot.
    private readonly Dictionary<string, Task> _sequenceTasks = new();

    /// <summary>
    /// Handles dpi-hold actions: (deviceName, dpi, isPress). Wired up by the app
    /// context, which owns the per-device hardware controllers. Null = dpi-hold ignored.
    /// </summary>
    public Action<string, int, bool>? DpiHoldHandler { get; set; }

    // Slots currently held in dpi-hold, to swallow key auto-repeat presses.
    private readonly HashSet<string> _dpiHoldHeld = new();

    /// <summary>Dispatches a physical press or release for a slot to the appropriate action handler.</summary>
    public void HandleSlotEvent(string slotKey, BindingAction action, bool isPress)
    {
        switch (action.Type)
        {
            case "key":
            case "combo":
                if (isPress)
                    SendComboDown(action.Send);
                else
                    SendComboUp(action.Send);
                break;

            case "sequence":
                if (isPress)
                    RunSequence(slotKey, action.Steps, action.HoldKey, action.KeyHoldMs, action.HoldKeySettleMs);
                break;

            case "sequence-ref":
                if (isPress && action.SequenceName is { } seqName
                    && Library.Sequences.TryGetValue(seqName, out var named))
                    RunSequence(slotKey, named.Steps, named.HoldKey, named.KeyHoldMs, named.HoldKeySettleMs);
                break;

            case "toggle":
                if (isPress)
                    HandleToggle(slotKey, action.Send);
                break;

            case "hold-repeat":
                if (isPress)
                    StartHoldRepeat(slotKey, action.Send, action.IntervalMs ?? 100);
                else
                    StopHoldRepeat(slotKey);
                break;

            case "dpi-hold":
                if (action.Dpi is { } holdDpi)
                {
                    // Swallow auto-repeated key-downs while held; only real transitions count.
                    if (isPress && !_dpiHoldHeld.Add(slotKey))
                        break;
                    if (!isPress && !_dpiHoldHeld.Remove(slotKey))
                        break;

                    // slotKey is "{DeviceName}:{SlotId}".
                    int sep = slotKey.LastIndexOf(':');
                    var deviceName = sep > 0 ? slotKey[..sep] : slotKey;
                    DpiHoldHandler?.Invoke(deviceName, holdDpi, isPress);
                }
                break;

            default:
                // "none" / unrecognized: do nothing.
                break;
        }
    }

    private void HandleToggle(string slotKey, string? send)
    {
        bool active = _toggleActive.TryGetValue(slotKey, out var cur) && cur;

        if (active)
        {
            SendComboUp(send);
            _toggleActive[slotKey] = false;
        }
        else
        {
            SendComboDown(send);
            _toggleActive[slotKey] = true;
        }
    }

    private void StartHoldRepeat(string slotKey, string? send, int intervalMs)
    {
        StopHoldRepeat(slotKey);

        var timer = new System.Threading.Timer(_ =>
        {
            SendComboDown(send);
            SendComboUp(send);
        }, null, 0, Math.Max(1, intervalMs));

        _holdRepeatTimers[slotKey] = timer;
    }

    private void StopHoldRepeat(string slotKey)
    {
        if (_holdRepeatTimers.TryGetValue(slotKey, out var timer))
        {
            timer.Dispose();
            _holdRepeatTimers.Remove(slotKey);
        }
    }

    // Games poll input per frame, so an instantaneous down→up tap is often missed.
    // Hold each tap briefly, and give menus that open on the hold key (e.g. Helldivers 2
    // stratagems open while CTRL is held) a moment to appear before the first direction.
    // These are the fallbacks when a sequence doesn't specify its own (per-sequence) values.
    /// <summary>Shared named-sequence library + timing defaults; set by the host, refreshed on config reload.</summary>
    public SequenceLibrary Library { get; set; } = new();

    public const int DefaultSequenceKeyHoldMs = 25;
    public const int DefaultHoldKeySettleMs = 50;
    // Authoring default for a new step's "wait after key" gap. The engine reads each step's own
    // DelayAfterMs; this is just what a freshly added step starts at in the editor.
    // TODO(sequence-library): make all three of these user-tunable defaults in the library UI.
    public const int DefaultStepGapMs = 30;

    private void RunSequence(string slotKey, List<SequenceStep>? steps, string? holdKey, int? keyHoldMs, int? settleMs)
    {
        int keyHold = keyHoldMs ?? Library.Defaults.KeyHoldMs;
        int settle = settleMs ?? Library.Defaults.HoldKeySettleMs;

        if (steps is null || steps.Count == 0)
            return;

        // Chain onto any in-flight sequence for this slot so presses don't interleave.
        var previous = _sequenceTasks.TryGetValue(slotKey, out var existing) ? existing : Task.CompletedTask;

        var next = previous.ContinueWith(async _ =>
        {
            bool hasHold = !string.IsNullOrWhiteSpace(holdKey);
            try
            {
                if (hasHold)
                {
                    SendComboDown(holdKey);        // hold the modifier (e.g. CTRL) down for the whole run
                    await Task.Delay(settle);      // let the menu it opens (HD2 stratagems) appear first
                }

                foreach (var step in steps)
                {
                    SendComboDown(step.Send);
                    await Task.Delay(keyHold);     // hold the tap long enough for the game to register it
                    SendComboUp(step.Send);

                    if (step.DelayAfterMs > 0)
                        await Task.Delay(step.DelayAfterMs);
                }
            }
            finally
            {
                if (hasHold)
                    SendComboUp(holdKey);  // always release, even if a step throws
            }
        }, TaskScheduler.Default).Unwrap();

        _sequenceTasks[slotKey] = next;
    }

    /// <summary>Presses down all keys/buttons in a combo (modifiers first, then the main key), in order.</summary>
    private void SendComboDown(string? send)
    {
        foreach (var vk in ParseCombo(send))
            SendKeyOrButton(vk, down: true);
    }

    /// <summary>Releases all keys/buttons in a combo, in reverse order.</summary>
    private void SendComboUp(string? send)
    {
        var vks = ParseCombo(send);
        for (int i = vks.Count - 1; i >= 0; i--)
            SendKeyOrButton(vks[i], down: false);
    }

    private static void SendKeyOrButton(ushort vk, bool down)
    {
        var input = new INPUT();

        switch (vk)
        {
            case VK_LBUTTON:
                input.type = INPUT_MOUSE;
                input.u.mi.dwFlags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP;
                break;
            case VK_RBUTTON:
                input.type = INPUT_MOUSE;
                input.u.mi.dwFlags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP;
                break;
            case VK_MBUTTON:
                input.type = INPUT_MOUSE;
                input.u.mi.dwFlags = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP;
                break;
            case VK_XBUTTON1:
            case VK_XBUTTON2:
                input.type = INPUT_MOUSE;
                input.u.mi.dwFlags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP;
                input.u.mi.mouseData = vk == VK_XBUTTON1 ? XBUTTON1 : XBUTTON2;
                break;
            default:
                input.type = INPUT_KEYBOARD;
                input.u.ki.wVk = vk;
                input.u.ki.dwFlags = down ? 0 : KEYEVENTF_KEYUP;
                break;
        }

        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    /// <summary>
    /// Parses a "send" string like "ALT+TAB", "CTRL+C", "VK_F6", "MBUTTON", "Q", "1",
    /// or a shifted symbol like "%" (= Shift+5), into an ordered list of VK codes.
    /// </summary>
    private static List<ushort> ParseCombo(string? send)
    {
        var result = new List<ushort>();
        if (string.IsNullOrWhiteSpace(send))
            return result;

        send = send.Trim();

        // A lone shifted symbol (e.g. "%") = Shift + its base key. Handled before the
        // '+' split so a literal "+" doesn't get mistaken for the chord separator.
        if (ShiftedSymbols.TryGetValue(send, out var loneBase))
        {
            result.Add(VK_SHIFT);
            result.Add(loneBase);
            return result;
        }

        foreach (var rawToken in send.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (ShiftedSymbols.TryGetValue(rawToken, out var shiftedBase))
            {
                result.Add(VK_SHIFT);
                result.Add(shiftedBase);
            }
            else if (TryParseToken(rawToken, out var vk))
            {
                result.Add(vk);
            }
        }

        return result;
    }

    // Shifted symbols → their unshifted base key (US layout); emitted as Shift + base.
    private static readonly Dictionary<string, ushort> ShiftedSymbols = new()
    {
        ["!"] = 0x31, ["@"] = 0x32, ["#"] = 0x33, ["$"] = 0x34, ["%"] = 0x35,
        ["^"] = 0x36, ["&"] = 0x37, ["*"] = 0x38, ["("] = 0x39, [")"] = 0x30,
        ["_"] = 0xBD, ["+"] = 0xBB,
        ["{"] = 0xDB, ["}"] = 0xDD, ["|"] = 0xDC,
        [":"] = 0xBA, ["\""] = 0xDE,
        ["<"] = 0xBC, [">"] = 0xBE, ["?"] = 0xBF, ["~"] = 0xC0,
    };

    private static bool TryParseToken(string token, out ushort vk)
    {
        var name = token.ToUpperInvariant();
        if (name.StartsWith("VK_"))
            name = name[3..];

        if (VkMap.TryGetValue(name, out vk))
            return true;

        // Single digit, e.g. "1" -> VK '1' (0x30 + n)
        if (name.Length == 1 && char.IsDigit(name[0]))
        {
            vk = (ushort)(0x30 + (name[0] - '0'));
            return true;
        }

        // Single letter, e.g. "Q" -> VK 'Q'
        if (name.Length == 1 && char.IsLetter(name[0]))
        {
            vk = (ushort)char.ToUpperInvariant(name[0]);
            return true;
        }

        vk = 0;
        return false;
    }

    private const ushort VK_LBUTTON = 0x01;
    private const ushort VK_RBUTTON = 0x02;
    private const ushort VK_MBUTTON = 0x04;
    private const ushort VK_XBUTTON1 = 0x05;
    private const ushort VK_XBUTTON2 = 0x06;
    private const ushort VK_SHIFT = 0x10;

    /// <summary>Named keys (and symbols) offered in the Settings value dropdown. Plain letters/digits
    /// are omitted on purpose — you just type those. Everything here is also accepted when typed.</summary>
    public static readonly string[] KeyNameSuggestions =
    {
        "SPACE", "ENTER", "TAB", "ESC", "BACKSPACE", "DELETE", "INSERT",
        "HOME", "END", "PAGEUP", "PAGEDOWN", "UP", "DOWN", "LEFT", "RIGHT",
        "SHIFT", "CTRL", "ALT", "WIN", "LSHIFT", "RSHIFT", "LCTRL", "RCTRL", "LALT", "RALT",
        "CAPSLOCK", "NUMLOCK", "SCROLLLOCK", "PRINTSCREEN", "APPS",
        "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12",
        "F13", "F14", "F15", "F16", "F17", "F18", "F19", "F20", "F21", "F22", "F23", "F24",
        "MEDIA_PLAY_PAUSE", "MEDIA_NEXT", "MEDIA_PREV", "MEDIA_STOP",
        "VOLUME_UP", "VOLUME_DOWN", "VOLUME_MUTE",
        "BROWSER_BACK", "BROWSER_FORWARD", "BROWSER_REFRESH", "BROWSER_HOME",
        "LAUNCH_MAIL", "LAUNCH_APP1", "LAUNCH_APP2",
        "MBUTTON", "XBUTTON1", "XBUTTON2",
        "NUMPAD0", "NUMPAD1", "NUMPAD2", "NUMPAD3", "NUMPAD4",
        "NUMPAD5", "NUMPAD6", "NUMPAD7", "NUMPAD8", "NUMPAD9",
        "NUMPAD_ADD", "NUMPAD_SUBTRACT", "NUMPAD_MULTIPLY", "NUMPAD_DIVIDE", "NUMPAD_DECIMAL",
        "MINUS", "EQUALS", "SEMICOLON", "SLASH", "BACKTICK",
        "LBRACKET", "RBRACKET", "BACKSLASH", "QUOTE", "COMMA", "PERIOD",
        "!", "@", "#", "$", "%", "^", "&", "*", "(", ")", "_", "+",
        "{", "}", "|", ":", "\"", "<", ">", "?", "~",
    };

    private static readonly Dictionary<string, ushort> VkMap = BuildVkMap();

    private static Dictionary<string, ushort> BuildVkMap()
    {
        var map = new Dictionary<string, ushort>
        {
            ["LBUTTON"] = VK_LBUTTON,
            ["RBUTTON"] = VK_RBUTTON,
            ["MBUTTON"] = VK_MBUTTON,
            ["XBUTTON1"] = VK_XBUTTON1,
            ["XBUTTON2"] = VK_XBUTTON2,

            ["BACKSPACE"] = 0x08,
            ["TAB"] = 0x09,
            ["ENTER"] = 0x0D,
            ["RETURN"] = 0x0D,
            ["SHIFT"] = 0x10,
            ["CTRL"] = 0x11,
            ["CONTROL"] = 0x11,
            ["ALT"] = 0x12,
            ["PAUSE"] = 0x13,
            ["CAPSLOCK"] = 0x14,
            ["ESC"] = 0x1B,
            ["ESCAPE"] = 0x1B,
            ["SPACE"] = 0x20,
            ["PAGEUP"] = 0x21,
            ["PAGEDOWN"] = 0x22,
            ["END"] = 0x23,
            ["HOME"] = 0x24,
            ["LEFT"] = 0x25,
            ["UP"] = 0x26,
            ["RIGHT"] = 0x27,
            ["DOWN"] = 0x28,
            ["PRINTSCREEN"] = 0x2C,
            ["INSERT"] = 0x2D,
            ["DELETE"] = 0x2E,
            ["DEL"] = 0x2E,

            ["WIN"] = 0x5B,
            ["LWIN"] = 0x5B,
            ["RWIN"] = 0x5C,

            ["NUMPAD0"] = 0x60,
            ["NUMPAD1"] = 0x61,
            ["NUMPAD2"] = 0x62,
            ["NUMPAD3"] = 0x63,
            ["NUMPAD4"] = 0x64,
            ["NUMPAD5"] = 0x65,
            ["NUMPAD6"] = 0x66,
            ["NUMPAD7"] = 0x67,
            ["NUMPAD8"] = 0x68,
            ["NUMPAD9"] = 0x69,

            ["OEM_MINUS"] = 0xBD,
            ["MINUS"] = 0xBD,
            ["OEM_PLUS"] = 0xBB,
            ["PLUS"] = 0xBB,
            ["EQUALS"] = 0xBB,

            // Punctuation / OEM (unshifted base keys)
            ["SEMICOLON"] = 0xBA,
            ["SLASH"] = 0xBF,
            ["BACKTICK"] = 0xC0,
            ["TILDE"] = 0xC0,
            ["LBRACKET"] = 0xDB,
            ["BACKSLASH"] = 0xDC,
            ["RBRACKET"] = 0xDD,
            ["QUOTE"] = 0xDE,
            ["COMMA"] = 0xBC,
            ["PERIOD"] = 0xBE,

            // Left/right-specific modifiers
            ["LSHIFT"] = 0xA0,
            ["RSHIFT"] = 0xA1,
            ["LCTRL"] = 0xA2,
            ["RCTRL"] = 0xA3,
            ["LALT"] = 0xA4,
            ["RALT"] = 0xA5,

            // Media / volume
            ["VOLUME_MUTE"] = 0xAD,
            ["VOLUME_DOWN"] = 0xAE,
            ["VOLUME_UP"] = 0xAF,
            ["MEDIA_NEXT"] = 0xB0,
            ["MEDIA_PREV"] = 0xB1,
            ["MEDIA_STOP"] = 0xB2,
            ["MEDIA_PLAY_PAUSE"] = 0xB3,

            // Browser / launch
            ["BROWSER_BACK"] = 0xA6,
            ["BROWSER_FORWARD"] = 0xA7,
            ["BROWSER_REFRESH"] = 0xA8,
            ["BROWSER_STOP"] = 0xA9,
            ["BROWSER_SEARCH"] = 0xAA,
            ["BROWSER_FAVORITES"] = 0xAB,
            ["BROWSER_HOME"] = 0xAC,
            ["LAUNCH_MAIL"] = 0xB4,
            ["LAUNCH_MEDIA"] = 0xB5,
            ["LAUNCH_APP1"] = 0xB6,
            ["LAUNCH_APP2"] = 0xB7,

            // Numpad operators + locks + menu key
            ["NUMPAD_MULTIPLY"] = 0x6A,
            ["NUMPAD_ADD"] = 0x6B,
            ["NUMPAD_SUBTRACT"] = 0x6D,
            ["NUMPAD_DECIMAL"] = 0x6E,
            ["NUMPAD_DIVIDE"] = 0x6F,
            ["NUMLOCK"] = 0x90,
            ["SCROLLLOCK"] = 0x91,
            ["APPS"] = 0x5D,
        };

        for (int i = 1; i <= 24; i++)
            map[$"F{i}"] = (ushort)(0x70 + (i - 1));

        return map;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
}
