using System.Drawing;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using CameraGuard.Infrastructure.Storage;
using MediaElement = System.Windows.Controls.MediaElement;
using MediaState = System.Windows.Controls.MediaState;
using Stretch = System.Windows.Media.Stretch;

namespace CameraGuard.App;

public sealed class CameraGuardPlayerForm : Form
{
    private readonly RecordingLibraryService _library;
    private readonly DailyRecordingEntry _entry;
    private readonly MediaElement _media = new()
    {
        LoadedBehavior = MediaState.Manual,
        UnloadedBehavior = MediaState.Manual,
        Stretch = Stretch.Uniform,
        ScrubbingEnabled = true,
        Volume = 1.0
    };
    private readonly ElementHost _host = new() { Dock = DockStyle.Fill, BackColor = Color.Black };
    private readonly TrackBar _timeline = new() { Dock = DockStyle.Fill, Minimum = 0, Maximum = 10000, TickStyle = TickStyle.None };
    private readonly Button _playPause = new() { Text = "Pausar", Width = 78, Height = 28 };
    private readonly Button _back10 = new() { Text = "−10 s", Width = 60, Height = 28 };
    private readonly Button _forward10 = new() { Text = "+10 s", Width = 60, Height = 28 };
    private readonly Button _external = new() { Text = "VLC", Width = 58, Height = 28 };
    private readonly ComboBox _speed = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 72 };
    private readonly Label _current = new() { AutoSize = true, Text = "00:00:00", Padding = new Padding(0, 6, 0, 0) };
    private readonly Label _duration = new() { AutoSize = true, Text = "00:00:00", Padding = new Padding(0, 6, 0, 0) };
    private readonly Label _status = new() { AutoSize = true, ForeColor = Color.FromArgb(80, 80, 80), Padding = new Padding(8, 6, 0, 0) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 200 };
    private readonly ThumbnailPopup _preview = new();

    private PreparedPlayback? _prepared;
    private CancellationTokenSource? _windowCts;
    private CancellationTokenSource? _thumbnailCts;
    private bool _playing;
    private bool _dragging;
    private bool _mediaOpened;
    private bool _resumeAfterLoad = true;
    private TimeSpan _pendingGlobalPosition;

    public CameraGuardPlayerForm(RecordingLibraryService library, DailyRecordingEntry entry)
    {
        _library = library;
        _entry = entry;

        Text = $"CameraGuard Player — {entry.Date:dd/MM/yyyy}";
        UiStyle.ApplyForm(this, new Size(900, 580), new Size(700, 480));
        StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;

        UiStyle.StyleButton(_playPause, primary: true);
        UiStyle.StyleButton(_back10, quiet: true);
        UiStyle.StyleButton(_forward10, quiet: true);
        UiStyle.StyleButton(_external, quiet: true);
        _host.Child = _media;
        Controls.Add(BuildLayout());
        UiStyle.ApplyWorkspaceTheme(this);

        _speed.Items.AddRange(["0,5x", "1x", "2x"]);
        _speed.SelectedIndex = 1;
        _speed.SelectedIndexChanged += (_, _) =>
        {
            _media.SpeedRatio = _speed.SelectedIndex switch { 0 => 0.5, 2 => 2.0, _ => 1.0 };
        };

        _playPause.Click += (_, _) => TogglePlayback();
        _back10.Click += async (_, _) => await SeekRelativeAsync(TimeSpan.FromSeconds(-10));
        _forward10.Click += async (_, _) => await SeekRelativeAsync(TimeSpan.FromSeconds(10));
        _external.Click += async (_, _) => await OpenExternalAsync();

        _timeline.MouseDown += (_, _) => _dragging = true;
        _timeline.MouseUp += async (_, e) =>
        {
            SetTimelineFromMouse(e.X);
            _dragging = false;
            await SeekToGlobalAsync(PositionFromTimeline());
        };
        _timeline.Scroll += (_, _) =>
        {
            if (_dragging) UpdatePositionLabel(PositionFromTimeline());
        };
        _timeline.MouseMove += async (_, e) => await ShowThumbnailAsync(e.X);
        _timeline.MouseLeave += (_, _) => HideThumbnail();

        _media.MediaOpened += (_, _) => OnMediaOpened();
        _media.MediaEnded += async (_, _) => await OnMediaEndedAsync();
        _media.MediaFailed += (_, e) => OnMediaFailed(e.ErrorException);

        _timer.Tick += (_, _) => RefreshPosition();
        Shown += async (_, _) => await LoadWindowAsync(TimeSpan.Zero, autoPlay: true);
        FormClosing += (_, _) => Cleanup();
        KeyDown += OnKeyDown;
    }

    private Control BuildLayout()
    {
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(6), BackColor = UiStyle.Background };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var video = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black, MinimumSize = new Size(320, 240) };
        video.Controls.Add(_host);
        root.Controls.Add(video, 0, 0);

        var timelineRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Height = 42, Margin = new Padding(0, 4, 0, 0) };
        timelineRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        timelineRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        timelineRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        timelineRow.Controls.Add(_current, 0, 0);
        timelineRow.Controls.Add(_timeline, 1, 0);
        timelineRow.Controls.Add(_duration, 2, 0);
        root.Controls.Add(timelineRow, 0, 1);

        var controls = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false, Padding = new Padding(0, 1, 0, 1), BackColor = UiStyle.Background };
        controls.Controls.Add(_back10);
        controls.Controls.Add(_playPause);
        controls.Controls.Add(_forward10);
        controls.Controls.Add(new Label { Text = "Velocidade:", AutoSize = true, Padding = new Padding(8, 6, 0, 0) });
        controls.Controls.Add(_speed);
        controls.Controls.Add(_external);
        controls.Controls.Add(_status);
        root.Controls.Add(controls, 0, 2);

        root.Controls.Add(new Label
        {
            AutoSize = true,
            ForeColor = Color.FromArgb(95, 95, 95),
            Text = "Espaço: play/pause  •  ←/→: 5 s  •  passe o mouse na linha do tempo para miniaturas.",
            Padding = new Padding(0, 4, 0, 2)
        }, 0, 3);

        return root;
    }

    private async Task LoadWindowAsync(TimeSpan globalPosition, bool autoPlay)
    {
        if (_entry.Duration <= TimeSpan.Zero) return;
        if (globalPosition < TimeSpan.Zero) globalPosition = TimeSpan.Zero;
        if (globalPosition >= _entry.Duration)
            globalPosition = _entry.Duration - TimeSpan.FromMilliseconds(Math.Min(250, _entry.Duration.TotalMilliseconds));

        _windowCts?.Cancel();
        _windowCts?.Dispose();
        _windowCts = new CancellationTokenSource();
        var ct = _windowCts.Token;

        _pendingGlobalPosition = globalPosition;
        _resumeAfterLoad = autoPlay;
        _mediaOpened = false;
        _timer.Stop();
        try { _media.Stop(); } catch { }
        SetBusy(true, $"Preparando trecho de {FormatWallClock(globalPosition)}...");

        try
        {
            _prepared = await _library.PreparePlaybackAsync(_entry, globalPosition, ct);
            if (ct.IsCancellationRequested) return;
            _duration.Text = FormatTime(_entry.Duration);
            _media.Source = new Uri(_prepared.MediaPath);
            _library.WritePlayerEvent("player.window.load", $"start={_prepared.WindowStart}; target={globalPosition}; source={_prepared.MediaPath}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _status.Text = "Falha ao preparar trecho";
            SetBusy(false, _status.Text);
            _library.WritePlayerEvent("player.prepare.failed", ex.ToString());
            MessageBox.Show(
                $"Não foi possível preparar o trecho no CameraGuard Player.\n\n{ex.Message}\n\nVocê ainda pode tentar 'Abrir no VLC'.",
                "CameraGuard Player",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void OnMediaOpened()
    {
        if (_prepared is null || _media.Source is null) return;
        try
        {
            if (!string.Equals(Path.GetFullPath(_media.Source.LocalPath), Path.GetFullPath(_prepared.MediaPath), StringComparison.OrdinalIgnoreCase)) return;
        }
        catch { return; }
        _mediaOpened = true;
        var relative = _pendingGlobalPosition - _prepared.WindowStart;
        if (relative < TimeSpan.Zero) relative = TimeSpan.Zero;
        if (_media.NaturalDuration.HasTimeSpan && relative > _media.NaturalDuration.TimeSpan)
            relative = _media.NaturalDuration.TimeSpan;
        _media.Position = relative;

        if (_resumeAfterLoad)
        {
            _media.Play();
            _playing = true;
            _playPause.Text = "Pausar";
        }
        else
        {
            _media.Pause();
            _playing = false;
            _playPause.Text = "Reproduzir";
        }

        _status.Text = $"{_library.LastPlaybackMode} • {FormatWallClock(_prepared.WindowStart)}";
        SetBusy(false, _status.Text);
        _timer.Start();
        RefreshPosition();
        _library.WritePlayerEvent("player.media.opened", $"window={_prepared.WindowStart}; natural={_media.NaturalDuration}");
    }

    private async Task OnMediaEndedAsync()
    {
        if (_prepared is null) return;
        var next = _prepared.WindowStart + _prepared.Duration;
        if (next < _entry.Duration - TimeSpan.FromMilliseconds(250))
        {
            await LoadWindowAsync(next, autoPlay: true);
            return;
        }

        _playing = false;
        _playPause.Text = "Reproduzir";
        _timer.Stop();
    }

    private void OnMediaFailed(Exception? ex)
    {
        _mediaOpened = false;
        _playing = false;
        _timer.Stop();
        _playPause.Text = "Reproduzir";
        _status.Text = "Decoder do Windows não conseguiu abrir este trecho";
        SetBusy(false, _status.Text);
        _library.WritePlayerEvent("player.media.failed", ex?.ToString() ?? "MediaFailed sem exceção.");
    }

    private void TogglePlayback()
    {
        if (_prepared is null || !_mediaOpened) return;
        if (_playing)
        {
            _media.Pause();
            _playing = false;
            _playPause.Text = "Reproduzir";
        }
        else
        {
            _media.Play();
            _playing = true;
            _playPause.Text = "Pausar";
        }
    }

    private void RefreshPosition()
    {
        if (_prepared is null || !_mediaOpened || _dragging || _entry.Duration <= TimeSpan.Zero) return;
        var global = _prepared.WindowStart + _media.Position;
        if (global > _entry.Duration) global = _entry.Duration;
        var ratio = Math.Clamp(global.TotalMilliseconds / _entry.Duration.TotalMilliseconds, 0, 1);
        _timeline.Value = Math.Clamp((int)Math.Round(ratio * _timeline.Maximum), _timeline.Minimum, _timeline.Maximum);
        UpdatePositionLabel(global);
    }

    private async Task SeekToGlobalAsync(TimeSpan target)
    {
        if (_entry.Duration <= TimeSpan.Zero) return;
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        if (target >= _entry.Duration)
            target = _entry.Duration - TimeSpan.FromMilliseconds(Math.Min(250, _entry.Duration.TotalMilliseconds));

        var wasPlaying = _playing;
        if (_prepared is not null && _mediaOpened &&
            target >= _prepared.WindowStart &&
            target < _prepared.WindowStart + _prepared.Duration)
        {
            _media.Position = target - _prepared.WindowStart;
            UpdatePositionLabel(target);
            _library.WritePlayerEvent("player.seek", $"target={target.TotalSeconds:0.000}s; wall={FormatWallClock(target)}; cached=true");
            return;
        }

        _library.WritePlayerEvent("player.seek", $"target={target.TotalSeconds:0.000}s; wall={FormatWallClock(target)}; cached=false");
        await LoadWindowAsync(target, wasPlaying);
    }

    private async Task SeekRelativeAsync(TimeSpan delta)
    {
        var current = CurrentGlobalPosition();
        await SeekToGlobalAsync(current + delta);
    }

    private TimeSpan CurrentGlobalPosition()
        => _prepared is null ? TimeSpan.Zero : _prepared.WindowStart + (_mediaOpened ? _media.Position : TimeSpan.Zero);

    private void SetTimelineFromMouse(int x)
    {
        var usable = Math.Max(1, _timeline.ClientSize.Width - 1);
        var ratio = Math.Clamp(x / (double)usable, 0, 1);
        _timeline.Value = Math.Clamp((int)Math.Round(ratio * _timeline.Maximum), 0, _timeline.Maximum);
    }

    private TimeSpan PositionFromTimeline()
    {
        if (_entry.Duration <= TimeSpan.Zero) return TimeSpan.Zero;
        var ratio = _timeline.Value / (double)_timeline.Maximum;
        return TimeSpan.FromMilliseconds(_entry.Duration.TotalMilliseconds * ratio);
    }

    private async Task ShowThumbnailAsync(int x)
    {
        if (_entry.Duration <= TimeSpan.Zero) return;
        var usable = Math.Max(1, _timeline.ClientSize.Width - 1);
        var ratio = Math.Clamp(x / (double)usable, 0, 1);
        var position = TimeSpan.FromMilliseconds(_entry.Duration.TotalMilliseconds * ratio);

        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = new CancellationTokenSource();
        var ct = _thumbnailCts.Token;

        var location = _timeline.PointToScreen(new Point(x - 120, -168));
        var screen = Screen.FromPoint(location).WorkingArea;
        location.X = Math.Clamp(location.X, screen.Left, Math.Max(screen.Left, screen.Right - _preview.Width));
        location.Y = Math.Clamp(location.Y, screen.Top, Math.Max(screen.Top, screen.Bottom - _preview.Height));
        _preview.SetTime(FormatWallClock(position), loading: true);
        if (!_preview.Visible) _preview.Show(this);
        _preview.Location = location;

        try
        {
            await Task.Delay(120, ct);
            var path = await _library.GetThumbnailAsync(_entry, position, ct);
            if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            using var bytes = new MemoryStream(await File.ReadAllBytesAsync(path, ct));
            using var decoded = Image.FromStream(bytes);
            _preview.SetImage(new Bitmap(decoded), FormatWallClock(position));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _library.WritePlayerEvent("player.thumbnail.failed", ex.Message);
            _preview.SetTime(FormatWallClock(position), loading: false);
        }
    }

    private void HideThumbnail()
    {
        _thumbnailCts?.Cancel();
        _preview.Hide();
    }

    private async Task OpenExternalAsync()
    {
        try
        {
            var prepared = _prepared ?? await _library.PreparePlaybackAsync(_entry, CurrentGlobalPosition());
            _library.OpenExternalPlayer(prepared);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void UpdatePositionLabel(TimeSpan position)
    {
        _current.Text = $"{FormatTime(position)}  •  {FormatWallClock(position)}";
    }

    private string FormatWallClock(TimeSpan position)
    {
        var marker = _entry.Timeline
            .Where(x => x.Offset <= position)
            .OrderByDescending(x => x.Offset)
            .FirstOrDefault();

        if (marker is not null)
        {
            var delta = position - marker.Offset;
            if (delta < TimeSpan.Zero) delta = TimeSpan.Zero;
            if (delta > marker.Duration) delta = marker.Duration;
            return (marker.ProgramTime.ToLocalTime() + delta).ToString("dd/MM/yyyy HH:mm:ss");
        }

        return _entry.Date.Add(position).ToString("dd/MM/yyyy HH:mm:ss");
    }

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space)
        {
            TogglePlayback();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Left)
        {
            await SeekRelativeAsync(TimeSpan.FromSeconds(-5));
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Right)
        {
            await SeekRelativeAsync(TimeSpan.FromSeconds(5));
            e.Handled = true;
        }
    }

    private void SetBusy(bool busy, string text)
    {
        UseWaitCursor = busy;
        _playPause.Enabled = !busy;
        _back10.Enabled = !busy;
        _forward10.Enabled = !busy;
        _timeline.Enabled = !busy;
        _status.Text = text;
    }

    private void Cleanup()
    {
        _windowCts?.Cancel();
        _thumbnailCts?.Cancel();
        _timer.Stop();
        try { _media.Stop(); } catch { }
        _media.Source = null;
        _host.Child = null;
        _preview.Close();
        _windowCts?.Dispose();
        _thumbnailCts?.Dispose();
    }

    private static string FormatTime(TimeSpan value)
        => $"{(int)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}";

    private sealed class ThumbnailPopup : Form
    {
        private readonly PictureBox _picture = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black };
        private readonly Label _label = new() { Dock = DockStyle.Bottom, Height = 24, TextAlign = ContentAlignment.MiddleCenter, BackColor = Color.FromArgb(32, 32, 32), ForeColor = Color.White };

        public ThumbnailPopup()
        {
            FormBorderStyle = FormBorderStyle.FixedSingle;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Size = new Size(250, 165);
            Controls.Add(_picture);
            Controls.Add(_label);
        }

        protected override bool ShowWithoutActivation => true;

        public void SetTime(string time, bool loading)
        {
            _label.Text = loading ? $"{time}  •  carregando..." : time;
        }

        public void SetImage(Image image, string time)
        {
            var old = _picture.Image;
            _picture.Image = image;
            old?.Dispose();
            _label.Text = time;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _picture.Image?.Dispose();
            base.Dispose(disposing);
        }
    }
}
