namespace MouseRemapper;

/// <summary>Manager for the shared, cross-device sequence library: create / rename / delete / edit
/// named macros, and tune the global sequence-timing defaults. Edits a working copy and commits to
/// the live library (and disk) only on OK.</summary>
internal sealed class SequenceLibraryForm : Form
{
    private readonly SequenceLibrary _live;
    private readonly SequenceLibrary _working;
    private readonly ListBox _list;
    private readonly NumericUpDown _defKeyHold;
    private readonly NumericUpDown _defSettle;
    private readonly NumericUpDown _defGap;

    public SequenceLibraryForm(SequenceLibrary library)
    {
        _live = library;
        _working = Clone(library);

        Text = "Sequence Library";
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Width = 460;
        Height = 460;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;

        var intro = new Label
        {
            Text = "Saved sequences — reusable across every profile and mouse. Edit one here and every bind that uses it updates.",
            Dock = DockStyle.Top,
            Height = 34,
            Padding = new Padding(4, 4, 4, 0),
        };

        _list = new ListBox { Dock = DockStyle.Fill, IntegralHeight = false };
        _list.DoubleClick += (_, _) => EditSelectedSteps();

        var listButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 36, FlowDirection = FlowDirection.LeftToRight };
        var addButton = new Button { Text = "Add...", AutoSize = true };
        addButton.Click += OnAdd;
        var renameButton = new Button { Text = "Rename...", AutoSize = true };
        renameButton.Click += OnRename;
        var deleteButton = new Button { Text = "Delete", AutoSize = true };
        deleteButton.Click += OnDelete;
        var editButton = new Button { Text = "Edit Steps...", AutoSize = true };
        editButton.Click += (_, _) => EditSelectedSteps();
        listButtons.Controls.Add(addButton);
        listButtons.Controls.Add(renameButton);
        listButtons.Controls.Add(deleteButton);
        listButtons.Controls.Add(editButton);

        // Timing defaults block (the engine uses these when a sequence doesn't override them).
        var timing = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 64, FlowDirection = FlowDirection.LeftToRight, WrapContents = true, Padding = new Padding(4, 4, 4, 0) };
        var timingTitle = new Label { Text = "Default sequence timing (snappier = lower; raise if a game drops inputs):", AutoSize = true, Margin = new Padding(3, 6, 3, 6) };
        timing.Controls.Add(timingTitle);
        timing.SetFlowBreak(timingTitle, true);
        _defKeyHold = AddTimingField(timing, "Hold each key (ms):", _working.Defaults.KeyHoldMs, 0, 1000);
        _defSettle = AddTimingField(timing, "Wait after hold key (ms):", _working.Defaults.HoldKeySettleMs, 0, 2000);
        _defGap = AddTimingField(timing, "New-step gap (ms):", _working.Defaults.StepGapMs, 0, 2000);

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, FlowDirection = FlowDirection.RightToLeft };
        var okButton = new Button { Text = "OK", DialogResult = DialogResult.OK, Width = 80 };
        var cancelButton = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 80 };
        bottom.Controls.Add(cancelButton);
        bottom.Controls.Add(okButton);
        okButton.Click += (_, _) => Commit();

        // Dock order: bottom-most first so the list fills what's left up top.
        Controls.Add(_list);
        Controls.Add(listButtons);
        Controls.Add(timing);
        Controls.Add(bottom);
        Controls.Add(intro);

        AcceptButton = okButton;
        CancelButton = cancelButton;

        RefreshList(null);
    }

    private static NumericUpDown AddTimingField(FlowLayoutPanel host, string label, int value, int min, int max)
    {
        host.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(3, 7, 2, 3) });
        var numeric = new NumericUpDown { Width = 60, Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Margin = new Padding(2, 4, 14, 3) };
        host.Controls.Add(numeric);
        return numeric;
    }

    private string? SelectedName() => _list.SelectedItem as string;

    private void RefreshList(string? select)
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var name in _working.Sequences.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            _list.Items.Add(name);
        _list.EndUpdate();

        if (select is not null)
            _list.SelectedItem = select;
        else if (_list.Items.Count > 0)
            _list.SelectedIndex = 0;
    }

    private void OnAdd(object? sender, EventArgs e)
    {
        var name = Prompt("New sequence name", "");
        if (string.IsNullOrWhiteSpace(name))
            return;

        if (_working.Sequences.ContainsKey(name))
        {
            MessageBox.Show($"A sequence named \"{name}\" already exists.", "Sequence Library");
            return;
        }

        _working.Sequences[name] = new NamedSequence();
        RefreshList(name);
        EditSelectedSteps();   // jump straight into editing the new (empty) sequence
    }

    private void OnRename(object? sender, EventArgs e)
    {
        if (SelectedName() is not { } old)
            return;

        var name = Prompt("Rename sequence", old);
        if (string.IsNullOrWhiteSpace(name) || name.Equals(old, StringComparison.OrdinalIgnoreCase))
            return;

        if (_working.Sequences.ContainsKey(name))
        {
            MessageBox.Show($"A sequence named \"{name}\" already exists.", "Sequence Library");
            return;
        }

        var seq = _working.Sequences[old];
        _working.Sequences.Remove(old);
        _working.Sequences[name] = seq;
        RefreshList(name);
    }

    private void OnDelete(object? sender, EventArgs e)
    {
        if (SelectedName() is not { } name)
            return;

        // Bindings reference sequences by name; a deleted one simply stops matching (the bind goes inert
        // and the slot shows "⚠ missing"), so no cascade is needed — just confirm.
        if (MessageBox.Show($"Delete sequence \"{name}\"? Any binding that uses it will stop working until repointed.",
                "Sequence Library", MessageBoxButtons.OKCancel) != DialogResult.OK)
            return;

        _working.Sequences.Remove(name);
        RefreshList(null);
    }

    private void EditSelectedSteps()
    {
        if (SelectedName() is not { } name || !_working.Sequences.TryGetValue(name, out var seq))
            return;

        using var editor = new MacroStepEditor(seq.Steps, seq.HoldKey, seq.KeyHoldMs, seq.HoldKeySettleMs, WorkingDefaults());
        if (editor.ShowDialog() != DialogResult.OK)
            return;

        seq.Steps = editor.Steps;
        seq.HoldKey = string.IsNullOrWhiteSpace(editor.HoldKey) ? null : editor.HoldKey;
        seq.KeyHoldMs = editor.KeyHoldMs;
        seq.HoldKeySettleMs = editor.HoldKeySettleMs;
    }

    private TimingDefaults WorkingDefaults() => new()
    {
        KeyHoldMs = (int)_defKeyHold.Value,
        HoldKeySettleMs = (int)_defSettle.Value,
        StepGapMs = (int)_defGap.Value,
    };

    private void Commit()
    {
        _working.Defaults = WorkingDefaults();

        // Copy the working set back into the live instance the engine already references, then persist.
        _live.Sequences = _working.Sequences;
        _live.Defaults = _working.Defaults;
        ConfigManager.SaveSequenceLibrary(_live);
    }

    private static SequenceLibrary Clone(SequenceLibrary src)
    {
        var copy = new SequenceLibrary
        {
            Defaults = new TimingDefaults
            {
                KeyHoldMs = src.Defaults.KeyHoldMs,
                HoldKeySettleMs = src.Defaults.HoldKeySettleMs,
                StepGapMs = src.Defaults.StepGapMs,
            },
            Sequences = new Dictionary<string, NamedSequence>(StringComparer.OrdinalIgnoreCase),
        };

        foreach (var (name, seq) in src.Sequences)
            copy.Sequences[name] = new NamedSequence
            {
                Steps = seq.Steps.Select(s => new SequenceStep { Send = s.Send, DelayAfterMs = s.DelayAfterMs }).ToList(),
                HoldKey = seq.HoldKey,
                KeyHoldMs = seq.KeyHoldMs,
                HoldKeySettleMs = seq.HoldKeySettleMs,
            };

        return copy;
    }

    private static string? Prompt(string title, string initial)
    {
        using var dlg = new Form
        {
            Text = title,
            Width = 340,
            Height = 150,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
        };
        var textBox = new TextBox { Text = initial, Dock = DockStyle.Top, Margin = new Padding(10) };
        var panel = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, FlowDirection = FlowDirection.RightToLeft };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Width = 76 };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 76 };
        panel.Controls.Add(cancel);
        panel.Controls.Add(ok);
        dlg.Controls.Add(panel);
        dlg.Controls.Add(textBox);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        textBox.Select();
        textBox.SelectAll();

        return dlg.ShowDialog() == DialogResult.OK ? textBox.Text.Trim() : null;
    }
}
