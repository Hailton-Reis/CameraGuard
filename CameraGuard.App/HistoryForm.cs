using System.Drawing;
using System.Windows.Forms;
using CameraGuard.Infrastructure.Storage;

namespace CameraGuard.App;

public sealed class HistoryForm : Form
{
    private readonly RecordingLibraryService _library;
    private readonly DataGridView _grid = new();
    private readonly Button _play = new() { Text = "▶ Player moderno", Size = new Size(145, 28) };
    private readonly Label _playbackStatus = new() { AutoSize = true, ForeColor = UiStyle.Muted, Padding = new Padding(8, 6, 0, 0) };
    private IReadOnlyList<DailyRecordingEntry> _entries = [];

    public HistoryForm(RecordingLibraryService library)
    {
        _library = library;
        Text = "CameraGuard — Gravações";
        UiStyle.ApplyForm(this, new Size(930, 400), new Size(780, 340));
        StartPosition = FormStartPosition.CenterParent;

        _grid.Dock = DockStyle.Fill;
        _grid.ReadOnly = true;
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.MultiSelect = false;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        UiStyle.ApplyGrid(_grid);
        _grid.Columns.Add("date", "Data");
        _grid.Columns.Add("duration", "Duração");
        _grid.Columns.Add("size", "Tamanho");
        _grid.Columns.Add("fragments", "Fragmentos");
        _grid.Columns.Add("location", "Localização");
        _grid.Columns.Add("updated", "Última atualização");
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) OpenSelectedPlayer(); };

        var refresh = new Button { Text = "Atualizar", Size = new Size(82, 28) };
        UiStyle.StyleButton(refresh, quiet: true);
        UiStyle.StyleButton(_play, primary: true);
        refresh.Click += (_, _) => RefreshList();
        _play.Click += (_, _) => OpenSelectedPlayer();
        var legacy = new Button { Text = "Player clássico", Size = new Size(112, 28) };
        UiStyle.StyleButton(legacy, quiet: true);
        legacy.Click += (_, _) => OpenSelectedLegacyPlayer();
        var folder = new Button { Text = "Abrir pasta", Size = new Size(92, 28) };
        UiStyle.StyleButton(folder);
        folder.Click += (_, _) => OpenSelectedFolder();
        var root = new Button { Text = "Buffer local", Size = new Size(92, 28) };
        UiStyle.StyleButton(root);
        root.Click += (_, _) => _library.OpenRoot();
        var archive = new Button { Text = "Arquivo", Size = new Size(82, 28) };
        UiStyle.StyleButton(archive, quiet: true);
        archive.Click += (_, _) => _library.OpenArchiveRoot();

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(5), WrapContents = false, BackColor = UiStyle.Background };
        buttons.Controls.Add(refresh);
        buttons.Controls.Add(_play);
        buttons.Controls.Add(legacy);
        buttons.Controls.Add(folder);
        buttons.Controls.Add(root);
        buttons.Controls.Add(archive);
        // Do not put a long status label into the fixed-width button row.
        // Modern player and classic fallback are both available in this RC.
        // Status is displayed in the window title after opening.

        Controls.Add(_grid);
        Controls.Add(buttons);
        Shown += (_, _) => RefreshList();
    }

    private void RefreshList()
    {
        _entries = _library.ListDays();
        _grid.Rows.Clear();
        foreach (var entry in _entries)
        {
            _grid.Rows.Add(
                entry.Date.ToString("dd/MM/yyyy"),
                FormatDuration(entry.Duration),
                FormatBytes(entry.MediaBytes),
                entry.FragmentCount,
                entry.StorageLocation,
                entry.LastWriteTime.ToString("dd/MM/yyyy HH:mm:ss"));
        }
    }

    private DailyRecordingEntry? Selected()
    {
        if (_grid.SelectedRows.Count == 0) return null;
        var index = _grid.SelectedRows[0].Index;
        return index >= 0 && index < _entries.Count ? _entries[index] : null;
    }

    private void OpenSelectedPlayer()
    {
        var entry = Selected();
        if (entry is null) return;
        try
        {
            // WinForms owns the modal WPF window; recorder/catalog are not opened here.
            var player = new CameraGuardModernPlayerWindow(_library, entry);
            new System.Windows.Interop.WindowInteropHelper(player).Owner = Handle;
            player.ShowDialog();
            _playbackStatus.Text = "Reprodução: Player moderno RC";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OpenSelectedLegacyPlayer()
    {
        var entry = Selected();
        if (entry is null) return;
        try
        {
            var player = new CameraGuardPlayerForm(_library, entry);
            player.FormClosed += (_, _) => player.Dispose();
            player.Show(this);
            _playbackStatus.Text = "Reprodução: CameraGuard Player clássico";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OpenSelectedFolder()
    {
        var entry = Selected();
        if (entry is null) return;
        try { _library.OpenDirectory(entry); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private static string FormatDuration(TimeSpan value)
        => value.TotalHours >= 1 ? $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}" : $"{value.Minutes:00}:{value.Seconds:00}";

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / 1024d / 1024 / 1024:0.00} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / 1024d / 1024:0.0} MB";
        return $"{bytes / 1024d:0.0} KB";
    }
}
