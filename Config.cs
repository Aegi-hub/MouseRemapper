using System.Text.Json;
using System.Text.Json.Serialization;

namespace MouseRemapper;

internal sealed class SlotDefinition
{
    /// <summary>Slot identifier used as the key in per-device config (e.g. "1".."12", "middle-click", "tilt-left").</summary>
    public string Id { get; set; } = "";

    /// <summary>HID interface this input arrives on, e.g. "MI_02" or "MI_00".</summary>
    public string Interface { get; set; } = "";

    /// <summary>One of: key, mouse-button, mouse-hwheel</summary>
    public string InputType { get; set; } = "";

    /// <summary>For InputType "key": the virtual key code the device sends.</summary>
    public int VKey { get; set; }

    /// <summary>For InputType "mouse-button": the RI_MOUSE_*_DOWN flag (the matching _UP flag is assumed to be this value shifted left by 1).</summary>
    public int ButtonFlags { get; set; }

    /// <summary>For InputType "mouse-hwheel": -1 for tilt left, +1 for tilt right.</summary>
    public int HWheelDirection { get; set; }

    /// <summary>Human-readable description shown in the Settings UI, e.g. "Slot 1 (sends '1')" or "Middle Click".</summary>
    public string Label { get; set; } = "";
}

internal sealed class DeviceRegistryEntry
{
    public string Name { get; set; } = "";
    public string VidPid { get; set; } = "";
    public List<string> Interfaces { get; set; } = new();
    public string ConfigFile { get; set; } = "";
    public List<SlotDefinition> Slots { get; set; } = new();

    /// <summary>Vendor protocol for hardware control (DPI/polling). Currently only "razer" is supported; null = no hardware control.</summary>
    public string? ControlProtocol { get; set; }
}

internal sealed class DeviceRegistry
{
    public List<DeviceRegistryEntry> Devices { get; set; } = new();
}

internal sealed class SequenceStep
{
    public string Send { get; set; } = "";
    public int DelayAfterMs { get; set; } = 0;
}

internal sealed class BindingAction
{
    /// <summary>One of: key, combo, sequence, toggle, hold-repeat</summary>
    public string Type { get; set; } = "key";

    /// <summary>Used by key, combo, toggle, hold-repeat. For combo, modifiers are joined with '+', e.g. "CTRL+ALT+T".</summary>
    public string? Send { get; set; }

    /// <summary>Used by sequence.</summary>
    public List<SequenceStep>? Steps { get; set; }

    /// <summary>Used by sequence: optional key/combo held down for the whole sequence and released at the end
    /// (e.g. CTRL for Helldivers 2 stratagems). Sent before the first step, released after the last.</summary>
    public string? HoldKey { get; set; }

    /// <summary>Used by sequence: how long each key is held down before release, in ms. Lower = snappier;
    /// raise if a game misses inputs. Null = engine default (InputSender.DefaultSequenceKeyHoldMs).</summary>
    public int? KeyHoldMs { get; set; }

    /// <summary>Used by sequence with a HoldKey: pause after the hold key goes down before the first step,
    /// in ms — lets a menu it opens (e.g. HD2 stratagem list) appear. Null = engine default.</summary>
    public int? HoldKeySettleMs { get; set; }

    /// <summary>Used by hold-repeat: milliseconds between repeats while held.</summary>
    public int? IntervalMs { get; set; }

    /// <summary>Used by dpi-hold: DPI to hold while the button is pressed (restored on release).</summary>
    public int? Dpi { get; set; }

    /// <summary>Used by sequence-ref: name of a sequence in the shared SequenceLibrary to run.
    /// The slot stores only this reference, so editing the library entry updates every use.</summary>
    public string? SequenceName { get; set; }
}

/// <summary>Hardware settings applied to the mouse itself (requires a ControlProtocol on the device).</summary>
internal sealed class HardwareSettings
{
    /// <summary>Single preferred DPI (legacy/simple mode; ignored when DpiStages is set).</summary>
    public int? Dpi { get; set; }

    /// <summary>Onboard DPI stages (max 5), cycled by the mouse's DPI buttons. Written to device memory.</summary>
    public List<int>? DpiStages { get; set; }

    /// <summary>1-based index into DpiStages selecting the stage active after apply.</summary>
    public int? ActiveStage { get; set; }

    /// <summary>Polling rate in Hz (125/250/500/1000).</summary>
    public int? PollingRateHz { get; set; }
}

internal sealed class DeviceConfig
{
    public HardwareSettings? Hardware { get; set; }
    public Dictionary<string, BindingAction> Global { get; set; } = new();
    public Dictionary<string, Dictionary<string, BindingAction>> Profiles { get; set; } = new();

    /// <summary>Optional friendly display names for profiles, keyed by the profile's match key (process exe).
    /// UI-only — foreground matching still uses the dictionary key. Missing entry = show the raw key.</summary>
    public Dictionary<string, string> ProfileNames { get; set; } = new();

    /// <summary>Optional window-TITLE match patterns, keyed by profile match key → case-insensitive substring.
    /// Used when the foreground process name can't be read (e.g. Helldivers 2: GameGuard makes
    /// GetWindowThreadProcessId return pid 0, so exe matching is impossible — but the title "HELLDIVERS™ 2"
    /// still reads). If a pattern is contained in the active window's title, that profile activates.</summary>
    public Dictionary<string, string> TitleMatches { get; set; } = new();
}

/// <summary>A reusable, named macro stored in the shared library — same shape as a "sequence"
/// binding (steps + optional hold key + optional per-sequence timing overrides).</summary>
internal sealed class NamedSequence
{
    public List<SequenceStep> Steps { get; set; } = new();
    public string? HoldKey { get; set; }
    public int? KeyHoldMs { get; set; }
    public int? HoldKeySettleMs { get; set; }
}

/// <summary>User-tunable default sequence timing, applied when a sequence doesn't override it.</summary>
internal sealed class TimingDefaults
{
    /// <summary>How long each key is held down before release, in ms.</summary>
    public int KeyHoldMs { get; set; } = InputSender.DefaultSequenceKeyHoldMs;

    /// <summary>Pause after a hold key goes down before the first step, in ms.</summary>
    public int HoldKeySettleMs { get; set; } = InputSender.DefaultHoldKeySettleMs;

    /// <summary>Default "wait after key" a freshly added step starts at in the editor, in ms.</summary>
    public int StepGapMs { get; set; } = InputSender.DefaultStepGapMs;
}

/// <summary>Shared, cross-device library of named sequences plus the tunable timing defaults.
/// Stored once at %APPDATA%\MouseRemapper\sequences.json and referenced by name from any device's bindings.</summary>
internal sealed class SequenceLibrary
{
    public Dictionary<string, NamedSequence> Sequences { get; set; } = new();
    public TimingDefaults Defaults { get; set; } = new();
}

internal static class ConfigManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // Stored under %APPDATA% (not next to the .exe) so configs live outside the
    // build output — every build/rebuild/publish shares one binding set and a
    // rebuild can never drop bindings. Created on demand by the Load/Save calls.
    public static string DevicesFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MouseRemapper", "Devices");

    public static string DevicesJsonPath => Path.Combine(DevicesFolder, "devices.json");

    // The shared (cross-device) root holding the sequence library, a sibling of the Devices folder.
    private static string SharedFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MouseRemapper");

    public static string SequenceLibraryPath => Path.Combine(SharedFolder, "sequences.json");

    public static SequenceLibrary LoadSequenceLibrary()
    {
        Directory.CreateDirectory(SharedFolder);

        if (!File.Exists(SequenceLibraryPath))
            return new SequenceLibrary();

        try
        {
            var lib = JsonSerializer.Deserialize<SequenceLibrary>(File.ReadAllText(SequenceLibraryPath), JsonOptions)
                      ?? new SequenceLibrary();
            // Names are matched case-insensitively so "Reinforce" and "reinforce" don't split.
            lib.Sequences = new Dictionary<string, NamedSequence>(lib.Sequences, StringComparer.OrdinalIgnoreCase);
            return lib;
        }
        catch
        {
            return new SequenceLibrary();
        }
    }

    public static void SaveSequenceLibrary(SequenceLibrary library)
    {
        Directory.CreateDirectory(SharedFolder);
        File.WriteAllText(SequenceLibraryPath, JsonSerializer.Serialize(library, JsonOptions));
    }

    public static DeviceRegistry LoadRegistry()
    {
        Directory.CreateDirectory(DevicesFolder);

        if (!File.Exists(DevicesJsonPath))
        {
            var empty = new DeviceRegistry();
            SaveRegistry(empty);
            return empty;
        }

        var json = File.ReadAllText(DevicesJsonPath);
        return JsonSerializer.Deserialize<DeviceRegistry>(json, JsonOptions) ?? new DeviceRegistry();
    }

    public static void SaveRegistry(DeviceRegistry registry)
    {
        Directory.CreateDirectory(DevicesFolder);
        var json = JsonSerializer.Serialize(registry, JsonOptions);
        File.WriteAllText(DevicesJsonPath, json);
    }

    public static DeviceConfig LoadDeviceConfig(string configFile)
    {
        var path = Path.Combine(DevicesFolder, configFile);

        if (!File.Exists(path))
        {
            var empty = new DeviceConfig();
            SaveDeviceConfig(configFile, empty);
            return empty;
        }

        var json = File.ReadAllText(path);
        var config = JsonSerializer.Deserialize<DeviceConfig>(json, JsonOptions) ?? new DeviceConfig();

        // Profile keys are process names ("Notepad.exe"); casing from the file picker
        // and from Process.ProcessName don't reliably agree, so match case-insensitively.
        config.Profiles = new Dictionary<string, Dictionary<string, BindingAction>>(
            config.Profiles, StringComparer.OrdinalIgnoreCase);

        return config;
    }

    public static void SaveDeviceConfig(string configFile, DeviceConfig config)
    {
        Directory.CreateDirectory(DevicesFolder);
        var path = Path.Combine(DevicesFolder, configFile);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(path, json);
    }
}
