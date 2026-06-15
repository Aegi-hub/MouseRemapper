namespace MouseRemapper;

/// <summary>Small dialog for editing the ordered steps of a "sequence" action.</summary>
internal sealed class MacroStepEditor : Form
{
    private readonly DataGridView _grid;
    private readonly ComboBox _holdBox;
    private readonly NumericUpDown _keyHoldNumeric;
    private readonly NumericUpDown _settleNumeric;
    private readonly int _newStepGap;

    public List<SequenceStep> Steps { get; private set; }

    /// <summary>Optional key/combo held down for the whole sequence (e.g. CTRL for HD2 stratagems). Empty = none.</summary>
    public string HoldKey => _holdBox.Text.Trim();

    /// <summary>How long each key is held down before release, in ms.</summary>
    public int KeyHoldMs => (int)_keyHoldNumeric.Value;

    /// <summary>Pause after the hold key goes down, before the first step, in ms.</summary>
    public int HoldKeySettleMs => (int)_settleNumeric.Value;

    public MacroStepEditor(List<SequenceStep> steps, string? holdKey = null, int? keyHoldMs = null, int? settleMs = null, TimingDefaults? defaults = null)
    {
        Steps = steps.Select(s => new SequenceStep { Send = s.Send, DelayAfterMs = s.DelayAfterMs }).ToList();
        _newStepGap = defaults?.StepGapMs ?? InputSender.DefaultStepGapMs;

        Text = "Edit Sequence Steps";
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Width = 440;
        Height = 470;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;

        _grid = new DataGridView
        {
            Dock = DockStyle.Top,
            Height = 220,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        };
        _grid.Columns.Add("Send", "Send (e.g. F, CTRL+C, VK_F6)");
        _grid.Columns.Add("DelayAfterMs", "Wait after key (ms)");
        // Spell out the timing order so "delay" is unambiguous (it's AFTER the key, not before).
        _grid.Columns[1].ToolTipText =
            "Each step presses its key, holds it, releases it, then waits THIS many ms before the next step.";

        foreach (var step in Steps)
        {
            _grid.Rows.Add(step.Send, step.DelayAfterMs);
        }

        var buttonPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 36,
            FlowDirection = FlowDirection.LeftToRight,
        };

        var addButton = new Button { Text = "Add Step", AutoSize = true };
        addButton.Click += (_, _) => _grid.Rows.Add("", _newStepGap);

        var removeButton = new Button { Text = "Remove Step", AutoSize = true };
        removeButton.Click += (_, _) =>
        {
            if (_grid.CurrentRow is { } row && !row.IsNewRow)
                _grid.Rows.Remove(row);
        };

        var upButton = new Button { Text = "Move Up", AutoSize = true };
        upButton.Click += (_, _) => MoveRow(-1);

        var downButton = new Button { Text = "Move Down", AutoSize = true };
        downButton.Click += (_, _) => MoveRow(1);

        buttonPanel.Controls.Add(addButton);
        buttonPanel.Controls.Add(removeButton);
        buttonPanel.Controls.Add(upButton);
        buttonPanel.Controls.Add(downButton);

        var okButton = new Button { Text = "OK", DialogResult = DialogResult.OK, Width = 80 };
        var cancelButton = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 80 };

        var bottomPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 40,
            FlowDirection = FlowDirection.RightToLeft,
        };
        bottomPanel.Controls.Add(cancelButton);
        bottomPanel.Controls.Add(okButton);

        // Optional "hold this key for the whole sequence" field (e.g. CTRL for HD2 stratagems).
        var holdPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 30,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
        };
        var holdLabel = new Label { Text = "Hold key while running (optional):", AutoSize = true, Margin = new Padding(3, 7, 3, 3) };
        _holdBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDown,
            AutoCompleteMode = AutoCompleteMode.Suggest,
            AutoCompleteSource = AutoCompleteSource.ListItems,
            Sorted = true,
            Width = 140,
            Margin = new Padding(3),
        };
        _holdBox.Items.AddRange(InputSender.KeyNameSuggestions);
        _holdBox.Text = holdKey ?? "";
        holdPanel.Controls.Add(holdLabel);
        holdPanel.Controls.Add(_holdBox);

        // Per-sequence timing. Snappier = lower values; raise them if a game drops inputs.
        var timingPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 32,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
        };
        var keyHoldLabel = new Label { Text = "Hold each key (ms):", AutoSize = true, Margin = new Padding(3, 8, 3, 3) };
        _keyHoldNumeric = new NumericUpDown
        {
            Width = 60,
            Minimum = 0,
            Maximum = 1000,
            Value = keyHoldMs ?? defaults?.KeyHoldMs ?? InputSender.DefaultSequenceKeyHoldMs,
            Margin = new Padding(3, 4, 3, 3),
        };
        var settleLabel = new Label { Text = "Wait after hold key (ms):", AutoSize = true, Margin = new Padding(14, 8, 3, 3) };
        _settleNumeric = new NumericUpDown
        {
            Width = 60,
            Minimum = 0,
            Maximum = 2000,
            Value = settleMs ?? defaults?.HoldKeySettleMs ?? InputSender.DefaultHoldKeySettleMs,
            Margin = new Padding(3, 4, 3, 3),
        };
        var tips = new ToolTip { AutoPopDelay = 15000 };
        tips.SetToolTip(_keyHoldNumeric,
            "How long each key is held down before it's released.\nLower = snappier; raise it if the game misses presses.");
        tips.SetToolTip(_settleNumeric,
            "Pause after the hold key is pressed, before the first step,\nso a menu it opens (e.g. Helldivers 2 stratagems) can appear.\nOnly matters when a hold key is set above.");
        timingPanel.Controls.Add(keyHoldLabel);
        timingPanel.Controls.Add(_keyHoldNumeric);
        timingPanel.Controls.Add(settleLabel);
        timingPanel.Controls.Add(_settleNumeric);

        Controls.Add(_grid);
        Controls.Add(buttonPanel);
        Controls.Add(bottomPanel);
        // These dock top; added last = outermost (highest) edge. Order top-to-bottom:
        // hold key, then timing, then the step grid.
        Controls.Add(timingPanel);
        Controls.Add(holdPanel);

        AcceptButton = okButton;
        CancelButton = cancelButton;

        okButton.Click += (_, _) => CommitSteps();
    }

    private void MoveRow(int direction)
    {
        var row = _grid.CurrentRow;
        if (row is null || row.IsNewRow)
            return;

        int index = row.Index;
        int target = index + direction;
        if (target < 0 || target >= _grid.Rows.Count)
            return;

        var send = row.Cells[0].Value;
        var delay = row.Cells[1].Value;

        var targetRow = _grid.Rows[target];
        var targetSend = targetRow.Cells[0].Value;
        var targetDelay = targetRow.Cells[1].Value;

        row.Cells[0].Value = targetSend;
        row.Cells[1].Value = targetDelay;
        targetRow.Cells[0].Value = send;
        targetRow.Cells[1].Value = delay;

        _grid.CurrentCell = _grid.Rows[target].Cells[0];
    }

    private void CommitSteps()
    {
        var result = new List<SequenceStep>();

        foreach (DataGridViewRow row in _grid.Rows)
        {
            if (row.IsNewRow)
                continue;

            var send = Convert.ToString(row.Cells[0].Value) ?? "";
            if (string.IsNullOrWhiteSpace(send))
                continue;

            int delay = 0;
            if (row.Cells[1].Value is not null)
                int.TryParse(Convert.ToString(row.Cells[1].Value), out delay);

            result.Add(new SequenceStep { Send = send, DelayAfterMs = delay });
        }

        Steps = result;
    }
}
