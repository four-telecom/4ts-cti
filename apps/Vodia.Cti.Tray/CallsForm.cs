using System.Drawing;
using static Vodia.Cti.Tray.UiText;

namespace Vodia.Cti.Tray;

/// <summary>
/// Call list with filter/search, call notes (auto-saved), call back and CSV export.
/// Updates live while calls come in; active calls can be annotated during the conversation.
/// </summary>
internal sealed class CallsForm : Form
{
    public enum Filter { All, Incoming, Missed, Outgoing }

    private readonly CallHistory _history;
    private readonly Func<string, Task> _callBack;
    private readonly ComboBox _filter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
    private readonly TextBox _search = new() { Width = 220, PlaceholderText = T("Suchen (Nummer, Name, Notiz)", "Search (number, name, note)") };
    private readonly Button _export = new() { AutoSize = true, Text = T("Exportieren (CSV) …", "Export (CSV) …") };
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false };
    private readonly Label _details = new() { Dock = DockStyle.Top, Height = 44, Padding = new Padding(2, 6, 2, 0) };
    private readonly TextBox _note = new() { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true, Enabled = false };
    private readonly Button _call = new() { AutoSize = true, Text = T("Zurückrufen", "Call back") };
    private readonly Button _copy = new() { AutoSize = true, Text = T("Nummer kopieren", "Copy number") };
    private readonly Label _saved = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Padding = new Padding(8, 8, 0, 0) };
    private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 800 };
    private CallRecord? _selected;
    private bool _loading;

    public CallsForm(CallHistory history, Func<string, Task> callBack, Filter filter = Filter.All, Guid? select = null)
    {
        _history = history;
        _callBack = callBack;
        Responsive.EnableDpiScaling(this);
        Text = T("4TS CTI – Anrufe", "4TS CTI – Calls");
        Icon = Branding.AppIcon;
        Size = new Size(820, 600);
        MinimumSize = new Size(460, 360);
        StartPosition = FormStartPosition.CenterScreen;
        Font = SystemFonts.MessageBoxFont!;

        _filter.Items.AddRange([T("Alle", "All"), T("Eingehend", "Incoming"), T("Verpasst", "Missed"), T("Ausgehend", "Outgoing")]);
        _filter.SelectedIndex = (int)filter;
        _list.Columns.Add(T("Zeit", "Time"), 125);
        _list.Columns.Add("", 34);
        _list.Columns.Add(T("Nummer", "Number"), 130);
        _list.Columns.Add(T("Name", "Name"), 160);
        _list.Columns.Add(T("Dauer", "Duration"), 65);
        _list.Columns.Add(T("Notiz", "Note"), 260);

        // Tool bars wrap onto a second line in narrow windows instead of cutting off buttons.
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(6, 6, 6, 0), WrapContents = true };
        top.Controls.AddRange([_filter, _search, _export]);

        var noteButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true };
        noteButtons.Controls.AddRange([_call, _copy, _saved]);
        var notesLabel = new Label { Dock = DockStyle.Top, Height = 20, Text = T("Gesprächsnotiz (wird automatisch gespeichert):", "Call note (saved automatically):") };
        var bottom = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6) };
        bottom.Controls.Add(_note);
        bottom.Controls.Add(notesLabel);
        bottom.Controls.Add(_details);
        bottom.Controls.Add(noteButtons);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 300 };
        split.Panel1.Controls.Add(_list);
        split.Panel2.Controls.Add(bottom);
        Controls.Add(split);
        Controls.Add(top);
        Load += (_, _) =>
        {
            Responsive.FitToScreen(this);
            split.SplitterDistance = Math.Max(80, split.Height * 55 / 100); // list ~55 %, note ~45 % of any window height
        };

        _filter.SelectedIndexChanged += (_, _) => Reload();
        _search.TextChanged += (_, _) => Reload();
        _list.SelectedIndexChanged += (_, _) => SelectFromList();
        _list.DoubleClick += async (_, _) => await CallBackAsync();
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) DeleteSelected(); };
        _call.Click += async (_, _) => await CallBackAsync();
        _copy.Click += (_, _) => { if (_selected is not null) Clipboard.SetText(_selected.Number); };
        _export.Click += (_, _) => Export();
        _note.TextChanged += (_, _) =>
        {
            if (_loading) return;
            _saved.Text = "";
            _saveTimer.Stop();
            _saveTimer.Start();
        };
        _saveTimer.Tick += (_, _) => SaveNote();
        _history.Changed += OnHistoryChanged;
        FormClosing += (_, _) => SaveNote();
        FormClosed += (_, _) => { _history.Changed -= OnHistoryChanged; _saveTimer.Dispose(); };

        var menu = new ContextMenuStrip();
        menu.Items.Add(T("Zurückrufen", "Call back"), null, async (_, _) => await CallBackAsync());
        menu.Items.Add(T("Nummer kopieren", "Copy number"), null, (_, _) => { if (_selected is not null) Clipboard.SetText(_selected.Number); });
        menu.Items.Add(T("Eintrag löschen", "Delete entry"), null, (_, _) => DeleteSelected());
        _list.ContextMenuStrip = menu;

        Reload(select);
    }

    /// <summary>Selects a record (e.g. from an incoming-call notification) and focuses its note.</summary>
    public void Focus(Guid id, Filter filter = Filter.All)
    {
        _filter.SelectedIndex = (int)filter;
        Reload(id);
        _note.Focus();
    }

    private IEnumerable<CallRecord> Filtered()
    {
        var q = _search.Text.Trim();
        return _history.Items
            .Where(r => (Filter)_filter.SelectedIndex switch
            {
                Filter.Incoming => r.Direction == "IN",
                Filter.Missed => r.Missed,
                Filter.Outgoing => r.Direction == "OUT",
                _ => true,
            })
            .Where(r => q.Length == 0 || r.Number.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || (r.Name?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (r.Note?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderByDescending(r => r.Active).ThenByDescending(r => r.Start);
    }

    private void Reload(Guid? select = null)
    {
        SaveNote();
        var keep = select ?? _selected?.Id;
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var r in Filtered())
        {
            var item = new ListViewItem([r.Start.ToString("g"), Arrow(r), r.Number, r.Name ?? "",
                r.Active ? T("läuft", "active") : AgentConnection.FormatDuration(r.Duration), FirstLine(r.Note)]) { Tag = r };
            if (r.Missed) item.ForeColor = Color.FromArgb(0xC6, 0x28, 0x28);
            if (r.Active) item.Font = new Font(_list.Font, FontStyle.Bold);
            _list.Items.Add(item);
            if (r.Id == keep) item.Selected = true;
        }
        _list.EndUpdate();
        if (_list.SelectedItems.Count > 0) _list.SelectedItems[0].EnsureVisible();
        else ShowRecord(null);
    }

    private void SelectFromList()
    {
        SaveNote();
        ShowRecord(_list.SelectedItems.Count == 1 ? _list.SelectedItems[0].Tag as CallRecord : null);
    }

    private void ShowRecord(CallRecord? r)
    {
        _loading = true;
        _selected = r;
        _note.Enabled = _call.Enabled = _copy.Enabled = r is not null;
        _note.Text = r?.Note ?? "";
        _saved.Text = r?.NoteChanged is { } t ? T($"gespeichert {t:g}", $"saved {t:g}") : "";
        _details.Text = r is null ? T("Kein Gespräch ausgewählt.", "No call selected.") : Describe(r);
        _loading = false;
    }

    private void SaveNote()
    {
        _saveTimer.Stop();
        if (_selected is null || _loading || _note.Text == (_selected.Note ?? "")) return;
        _history.SetNote(_selected, _note.Text);
        _saved.Text = T($"gespeichert {DateTime.Now:t}", $"saved {DateTime.Now:t}");
    }

    private void OnHistoryChanged(CallRecord? changed)
    {
        // Our own note edits do not need a full reload (it would reset the caret).
        if (changed is not null && changed == _selected && !_note.Focused) { Reload(); return; }
        if (changed is null || changed != _selected) Reload();
        else _details.Text = Describe(changed);
    }

    private async Task CallBackAsync()
    {
        if (_selected is null) return;
        SaveNote();
        await _callBack(_selected.Number);
    }

    private void DeleteSelected()
    {
        if (_selected is null) return;
        if (MessageBox.Show(this, T("Diesen Eintrag samt Notiz löschen?", "Delete this entry including its note?"), Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        var r = _selected;
        ShowRecord(null);
        _history.Remove(r);
    }

    private void Export()
    {
        SaveNote();
        using var dlg = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"Anrufe-{DateTime.Now:yyyy-MM-dd}.csv" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        File.WriteAllText(dlg.FileName, CallHistory.ToCsv(Filtered()), new System.Text.UTF8Encoding(true));
    }

    private static string Arrow(CallRecord r) => r.Direction == "IN" ? (r.Missed ? "✖" : "←") : "→";

    private static string FirstLine(string? note)
    {
        if (string.IsNullOrEmpty(note)) return "";
        var line = note.Split('\n')[0].Trim();
        return line.Length > 60 ? line[..60] + "…" : line;
    }

    private static string Describe(CallRecord r)
    {
        var who = string.IsNullOrEmpty(r.Name) ? r.Number : $"{r.Name}  ({r.Number})";
        var kind = r.Direction == "IN"
            ? (r.Active ? T("Eingehendes Gespräch – läuft", "Incoming call – in progress") : r.Missed ? T("Verpasster Anruf", "Missed call") : T("Eingehendes Gespräch", "Incoming call"))
            : (r.Active ? T("Ausgehendes Gespräch – läuft", "Outgoing call – in progress") : r.Answered ? T("Ausgehendes Gespräch", "Outgoing call") : T("Ausgehend, nicht zustande gekommen", "Outgoing, not connected"));
        var duration = r.Duration is { } d ? "   " + T("Dauer ", "Duration ") + AgentConnection.FormatDuration(d) : "";
        return $"{who}\n{kind}   {r.Start:dddd, d. MMMM yyyy HH:mm}{duration}";
    }
}
