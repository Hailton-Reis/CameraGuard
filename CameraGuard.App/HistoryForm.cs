using System.Drawing;
using System.Windows.Forms;
using CameraGuard.Infrastructure.Storage;

namespace CameraGuard.App;

public sealed class HistoryForm : Form
{
    private readonly RecordingLibraryService _library;
    private readonly DataGridView _grid = new();
    private readonly Button _play = new() { Text = "Reproduzir", Size = new Size(120, 34) };
    private readonly Label _summary = new() { Dock = DockStyle.Top, Height = 29, ForeColor = UiStyle.WorkspaceMuted };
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
        UiStyle.ApplyGrid(_grid, workspace: true);
        _grid.Columns.Add("date", "Data");
        _grid.Columns.Add("duration", "Duração");
        _grid.Columns.Add("size", "Tamanho");
        _grid.Columns.Add("fragments", "Fragmentos");
        _grid.Columns.Add("location", "Localização");
        _grid.Columns.Add("updated", "Última atualização");
        _grid.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) OpenSelectedPlayer(); };

        var refresh = new Button { Text = "Atualizar", Size = new Size(82, 34) };
        UiStyle.StyleWorkspaceButton(refresh);
        UiStyle.StyleWorkspaceButton(_play, primary: true);
        refresh.Click += (_, _) => RefreshList();
        _play.Click += (_, _) => OpenSelectedPlayer();
        var legacy = new Button { Text = "Player clássico", Size = new Size(112, 34) };
        UiStyle.StyleWorkspaceButton(legacy);
        legacy.Click += (_, _) => OpenSelectedLegacyPlayer();
        var folder = new Button { Text = "Abrir pasta", Size = new Size(92, 34) };
        UiStyle.StyleWorkspaceButton(folder);
        folder.Click += (_, _) => OpenSelectedFolder();
        var root = new Button { Text = "Buffer local", Size = new Size(92, 34) };
        UiStyle.StyleWorkspaceButton(root);
        root.Click += (_, _) => _library.OpenRoot();
        var archive = new Button { Text = "Arquivo", Size = new Size(82, 34) };
        UiStyle.StyleWorkspaceButton(archive);
        archive.Click += (_, _) => _library.OpenArchiveRoot();

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 52, Padding = new Padding(5, 8, 5, 5), WrapContents = false, BackColor = UiStyle.WorkspaceSurface };
        buttons.Controls.Add(refresh);
        buttons.Controls.Add(_play);
        buttons.Controls.Add(legacy);
        buttons.Controls.Add(folder);
        buttons.Controls.Add(root);
        buttons.Controls.Add(archive);
        BackColor = UiStyle.WorkspaceBackground;
        Padding = new Padding(14);
        Controls.Add(_grid);
        Controls.Add(buttons);
        Controls.Add(_summary);
        Controls.Add(new Label
        {
            Text = "Gravações", Dock = DockStyle.Top, Height = 42,
            ForeColor = UiStyle.WorkspaceText, Font = new Font("Segoe UI Semibold", 19F)
        });
        Shown += (_, _) => RefreshList();
    }

    private void RefreshList()
    {
        _entries = _library.ListDays();
        _grid.Rows.Clear();
        _summary.Text = _entries.Count == 0 ? "Nenhuma gravação disponível." :
            $"{_entries.Count} {(_entries.Count == 1 ? "dia disponível" : "dias disponíveis")}";
        foreach (var entry in _entries)
        {
            var row = _grid.Rows.Add(
                entry.Date.ToString("dd/MM/yyyy"),
                FormatDuration(entry.Duration),
                FormatBytes(entry.MediaBytes),
                entry.FragmentCount,
                entry.StorageLocation,
                entry.LastWriteTime.ToString("dd/MM/yyyy HH:mm:ss"));
            _grid.Rows[row].Tag = entry;
        }
    }

    private DailyRecordingEntry? Selected()
    {
        return _grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0].Tag as DailyRecordingEntry : null;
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
