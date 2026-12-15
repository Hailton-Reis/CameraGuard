using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CameraGuard.Infrastructure.Storage;
using Microsoft.Win32;

namespace CameraGuard.App;

/// <summary>
/// G7: WPF shell for the canonical RecordingLibraryService, not the synthetic W40/P25 engine.
/// The archive, recorder, catalog, updater and installer remain outside this window.
/// Export can now produce a verified A-B excerpt within a prepared window; cross-window cuts remain blocked.
/// </summary>
public partial class CameraGuardModernPlayerWindow : Window
{
    private readonly RecordingLibraryService _library;
    private readonly DailyRecordingEntry _entry;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private PreparedPlayback? _prepared;
    private CancellationTokenSource? _windowCts;
    private CancellationTokenSource? _thumbnailCts;
    private CancellationTokenSource? _exportCts;
    private bool _mediaReady;
    private bool _playing;
    private bool _seeking;
    private bool _closed;
    private bool _resumeAfterLoad = true;
    private TimeSpan _requestedPosition;
    private long _windowGeneration;
    private TimeSpan? _markA;
    private TimeSpan? _markB;

    public CameraGuardModernPlayerWindow(RecordingLibraryService library, DailyRecordingEntry entry)
    {
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _entry = entry ?? throw new ArgumentNullException(nameof(entry));
        InitializeComponent();
        // Respect the Windows taskbar: never position lower controls below the usable desktop.
        var working = SystemParameters.WorkArea;
        Height = Math.Max(MinHeight, Math.Min(Height, working.Height - 24));
        Width = Math.Max(MinWidth, Math.Min(Width, working.Width - 24));
        DayText.Text = entry.Date.ToString("dd/MM/yyyy");
        StorageText.Text = entry.StorageLocation;
        DayDurationText.Text = DisplayTime(entry.Duration);
        TotalText.Text = DisplayTime(entry.Duration);
        TimelineSlider.Maximum = Math.Max(1, entry.Duration.TotalSeconds);
        SpeedCombo.SelectedIndex = 1;
        _timer.Tick += (_, _) => RefreshPosition();
        SetBusy(true, "Preparando janela de reprodução...");
        UpdateMarks();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_entry.Duration <= TimeSpan.Zero)
        {
            SetBusy(false, "Esta gravação ainda não contém vídeo reproduzível.");
            return;
        }
        await LoadWindowAsync(TimeSpan.Zero, autoPlay: true);
    }

    private async Task LoadWindowAsync(TimeSpan requested, bool autoPlay)
    {
        if (_closed || _entry.Duration <= TimeSpan.Zero) return;
        var finalMs = Math.Max(0, _entry.Duration.TotalMilliseconds - 250);
        requested = TimeSpan.FromMilliseconds(Math.Clamp(requested.TotalMilliseconds, 0, finalMs));
        // Invalidate late async requests before an old MediaOpened can be accepted.
        var generation = ++_windowGeneration;
        _windowCts?.Cancel();
        _windowCts?.Dispose();
        _windowCts = new CancellationTokenSource();
        var ct = _windowCts.Token;
        _requestedPosition = requested;
        _resumeAfterLoad = autoPlay;
        _mediaReady = false;
        _prepared = null;
        _timer.Stop();
        try { VideoElement.Stop(); VideoElement.Source = null; } catch { }
        SetBusy(true, "Preparando trecho de " + WallClock(requested) + "...");
        try
        {
            var prepared = await _library.PreparePlaybackAsync(_entry, requested, ct);
            if (ct.IsCancellationRequested || _closed || generation != _windowGeneration) return;
            _prepared = prepared;
            VideoElement.Source = new Uri(Path.GetFullPath(prepared.MediaPath));
            _library.WritePlayerEvent("modern.window.load", $"position={requested}; window={prepared.WindowStart}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_closed || ct.IsCancellationRequested || generation != _windowGeneration) return;
            SetBusy(false, "Falha ao preparar a janela: " + ex.Message);
            _library.WritePlayerEvent("modern.window.failed", ex.GetType().Name);
            System.Windows.MessageBox.Show(this, ex.Message, "CameraGuard — revisão", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Video_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (_closed || _prepared is null || VideoElement.Source is null) return;
        try
        {
            if (!string.Equals(Path.GetFullPath(VideoElement.Source.LocalPath), Path.GetFullPath(_prepared.MediaPath), StringComparison.OrdinalIgnoreCase)) return;
            var seek = _requestedPosition - _prepared.WindowStart;
            if (seek < TimeSpan.Zero) seek = TimeSpan.Zero;
            if (VideoElement.NaturalDuration.HasTimeSpan && seek > VideoElement.NaturalDuration.TimeSpan)
                seek = VideoElement.NaturalDuration.TimeSpan;
            VideoElement.Position = seek;
            VideoElement.SpeedRatio = SelectedSpeed();
            _mediaReady = true;
            if (_resumeAfterLoad)
            {
                VideoElement.Play();
                _playing = true;
            }
            else
            {
                VideoElement.Pause();
                _playing = false;
            }
            PlayButton.Content = _playing ? "Pausar" : "Reproduzir";
            PlaybackOverlay.Text = _playing ? "REPRODUZINDO" : "PAUSADO";
            SetBusy(false, _library.LastPlaybackMode + " · " + WallClock(_prepared.WindowStart));
            _timer.Start();
            RefreshPosition();
            _library.WritePlayerEvent("modern.media.opened", $"window={_prepared.WindowStart}; natural={VideoElement.NaturalDuration}");
        }
        catch (Exception ex) { SetBusy(false, ex.Message); }
    }

    private async void Video_MediaEnded(object sender, RoutedEventArgs e)
    {
        if (_closed || _prepared is null) return;
        var next = _prepared.WindowStart + _prepared.Duration;
        if (next < _entry.Duration - TimeSpan.FromMilliseconds(250))
        {
            await LoadWindowAsync(next, autoPlay: true);
        }
        else
        {
            _playing = false;
            PlayButton.Content = "Reproduzir";
            PlaybackOverlay.Text = "FIM DA GRAVAÇÃO";
            _timer.Stop();
        }
    }

    private void Video_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        if (_closed) return;
        _mediaReady = false;
        _playing = false;
        _timer.Stop();
        PlayButton.Content = "Reproduzir";
        SetBusy(false, "O decoder do Windows não abriu o trecho: " + e.ErrorException?.Message);
        _library.WritePlayerEvent("modern.media.failed", e.ErrorException?.GetType().Name ?? "MediaFailed");
    }

    private void RefreshPosition()
    {
        if (_closed || !_mediaReady || _prepared is null) return;
        var global = CurrentPosition();
        if (!_seeking) TimelineSlider.Value = Math.Clamp(global.TotalSeconds, 0, TimelineSlider.Maximum);
        ClockText.Text = DisplayTime(global) + "   ·   " + WallClock(global);
    }

    private TimeSpan CurrentPosition()
    {
        if (_prepared is null) return TimeSpan.Zero;
        var pos = _prepared.WindowStart + (_mediaReady ? VideoElement.Position : TimeSpan.Zero);
        return pos > _entry.Duration ? _entry.Duration : pos;
    }

    private async Task SeekAsync(TimeSpan requested)
    {
        if (_closed || _entry.Duration <= TimeSpan.Zero) return;
        var finalMs = Math.Max(0, _entry.Duration.TotalMilliseconds - 250);
        requested = TimeSpan.FromMilliseconds(Math.Clamp(requested.TotalMilliseconds, 0, finalMs));
        if (_prepared is not null && _mediaReady && requested >= _prepared.WindowStart &&
            requested < _prepared.WindowStart + _prepared.Duration)
        {
            VideoElement.Position = requested - _prepared.WindowStart;
            RefreshPosition();
        }
        else
            await LoadWindowAsync(requested, autoPlay: _playing);
    }

    private void Play_Click(object sender, RoutedEventArgs e) => TogglePlay();
    private void TogglePlay()
    {
        if (_closed || !_mediaReady) return;
        if (_playing) { VideoElement.Pause(); _playing = false; }
        else { VideoElement.Play(); _playing = true; }
        PlayButton.Content = _playing ? "Pausar" : "Reproduzir";
        PlaybackOverlay.Text = _playing ? "REPRODUZINDO" : "PAUSADO";
    }
    private async void Back_Click(object sender, RoutedEventArgs e) => await SeekAsync(CurrentPosition() - TimeSpan.FromSeconds(10));
    private async void Forward_Click(object sender, RoutedEventArgs e) => await SeekAsync(CurrentPosition() + TimeSpan.FromSeconds(10));
    private void Speed_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (VideoElement is not null) VideoElement.SpeedRatio = SelectedSpeed();
    }
    private double SelectedSpeed() => SpeedCombo.SelectedIndex switch { 0 => 0.5, 2 => 1.5, 3 => 2.0, _ => 1.0 };

    private void Timeline_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _seeking = true;
    private async void Timeline_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seeking) return;
        _seeking = false;
        await SeekAsync(TimeSpan.FromSeconds(TimelineSlider.Value));
    }
    private void Timeline_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_seeking || _closed) return;
        _seeking = false;
        _ = SeekAsync(TimeSpan.FromSeconds(TimelineSlider.Value));
    }

    private async void Timeline_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_mediaReady || _closed || _entry.Duration <= TimeSpan.Zero) return;
        if (_seeking) ClockText.Text = DisplayTime(TimeSpan.FromSeconds(TimelineSlider.Value));
        if (e.LeftButton == MouseButtonState.Pressed) return;
        var width = Math.Max(1d, TimelineSlider.ActualWidth);
        var ratio = Math.Clamp(e.GetPosition(TimelineSlider).X / width, 0, 1);
        var target = TimeSpan.FromSeconds(_entry.Duration.TotalSeconds * ratio);
        _thumbnailCts?.Cancel();
        _thumbnailCts?.Dispose();
        _thumbnailCts = new CancellationTokenSource();
        var ct = _thumbnailCts.Token;
        ThumbnailPreviewPanel.Visibility = Visibility.Visible;
        ThumbnailClockText.Text = WallClock(target);
        try
        {
            await Task.Delay(180, ct);
            var path = await _library.GetThumbnailAsync(_entry, target, ct);
            if (ct.IsCancellationRequested || _closed || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(Path.GetFullPath(path));
            bitmap.EndInit();
            if (!ct.IsCancellationRequested && !_closed) ThumbnailImage.Source = bitmap;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _library.WritePlayerEvent("modern.thumbnail.failed", ex.GetType().Name); }
    }
    private void Timeline_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _thumbnailCts?.Cancel();
        ThumbnailPreviewPanel.Visibility = Visibility.Collapsed;
    }

    private void MarkA_Click(object sender, RoutedEventArgs e)
    {
        _markA = CurrentPosition();
        if (_markB.HasValue && _markB <= _markA) _markB = null;
        UpdateMarks();
    }
    private void MarkB_Click(object sender, RoutedEventArgs e)
    {
        var proposed = CurrentPosition();
        if (!_markA.HasValue || proposed <= _markA.Value)
        {
            StatusText.Text = "Marque primeiro A e escolha um ponto B posterior.";
            return;
        }
        _markB = proposed;
        UpdateMarks();
    }
    private void ClearMarks_Click(object sender, RoutedEventArgs e)
    {
        _markA = _markB = null;
        UpdateMarks();
    }
    private void CopyMarks_Click(object sender, RoutedEventArgs e)
    {
        if (!_markA.HasValue || !_markB.HasValue || _markB <= _markA)
        {
            StatusText.Text = "Marque A e B antes de copiar o intervalo.";
            return;
        }
        var edl = $"CameraGuard EDL (marcações de revisão; não é um MP4)\nDia: {_entry.Date:dd/MM/yyyy}\nA: {WallClock(_markA.Value)}\nB: {WallClock(_markB.Value)}\nA_offset: {_markA.Value:c}\nB_offset: {_markB.Value:c}";
        try
        {
            System.Windows.Clipboard.SetText(edl);
            StatusText.Text = "Marcas A–B copiadas. Nenhum arquivo foi modificado.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Não foi possível copiar A–B: " + ex.Message;
        }
    }
    private void UpdateMarks()
    {
        MarkText.Text = "A: " + (_markA.HasValue ? WallClock(_markA.Value) : "—") +
                        "     B: " + (_markB.HasValue ? WallClock(_markB.Value) : "—") +
                        (_markA.HasValue && _markB.HasValue ? "    ·    " + DisplayTime(_markB.Value - _markA.Value) : "");
        CopyMarksButton.IsEnabled = _markA.HasValue && _markB.HasValue && _markB > _markA;
    }

    private async void External_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var p = _prepared ?? await _library.PreparePlaybackAsync(_entry, CurrentPosition());
            _library.OpenExternalPlayer(p);
        }
        catch (Exception ex) { System.Windows.MessageBox.Show(this, ex.Message, "CameraGuard", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void ExportWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_closed || !_mediaReady || _prepared is null || _exportCts is not null) return;
        var prepared = _prepared;
        var oneMarkOnly = _markA.HasValue != _markB.HasValue;
        if (oneMarkOnly)
        {
            StatusText.Text = "Marque ambos os pontos A e B, ou limpe-os para exportar a janela inteira.";
            return;
        }
        var cutAB = _markA.HasValue && _markB.HasValue;
        var a = _markA ?? TimeSpan.Zero;
        var b = _markB ?? TimeSpan.Zero;
        if (cutAB && (a < prepared.WindowStart || b > prepared.WindowStart + prepared.Duration))
        {
            StatusText.Text = "A-B cruza janelas/epochs; selecione os dois marcadores dentro da janela carregada.";
            return;
        }
        var save = new Microsoft.Win32.SaveFileDialog
        {
            Title = cutAB ? "Exportar corte A-B (mesma janela, máximo 2 minutos)" : "Exportar a janela MP4 carregada",
            Filter = "Vídeo MP4 (*.mp4)|*.mp4",
            DefaultExt = ".mp4",
            AddExtension = true,
            FileName = cutAB
                ? $"CameraGuard_AB_{_entry.Date:yyyyMMdd}_{(long)a.TotalSeconds:000000}_{(long)b.TotalSeconds:000000}.mp4"
                : $"CameraGuard_{_entry.Date:yyyyMMdd}_{(long)prepared.WindowStart.TotalSeconds:000000}.mp4",
            OverwritePrompt = true
        };
        if (save.ShowDialog(this) != true) return;
        _exportCts = new CancellationTokenSource();
        ExportWindowButton.IsEnabled = false;
        StatusText.Text = cutAB ? "Gerando recorte A-B e verificando SHA-256..." : "Copiando e verificando o MP4 da janela...";
        try
        {
            var hash = cutAB
                ? await _library.ExportMarkedRangeAsync(prepared, a, b, save.FileName, _exportCts.Token)
                : await _library.ExportPreparedWindowAsync(prepared, save.FileName, _exportCts.Token);
            if (_closed) return;
            StatusText.Text = "MP4 verificado · SHA-256 " + hash;
            if (cutAB && AppContext.GetData("CameraGuard.InstalledReviewRoot") is string reviewRoot)
                File.WriteAllText(Path.Combine(reviewRoot, "product-ab.pass"), "verified");
            if (cutAB && System.Windows.MessageBox.Show(this,
                "O recorte foi salvo. Enviar este MP4 ao Google Drive agora?",
                "CameraGuard — Google Drive", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                try
                {
                    using var drive = new GoogleDriveDirectArchive(string.Empty, _ => { });
                    if (!drive.ClientConfigured)
                    {
                        var picker = new Microsoft.Win32.OpenFileDialog
                        {
                            Title = "Configurar cliente OAuth Desktop",
                            Filter = "Configuração OAuth (*.json)|*.json", CheckFileExists = true
                        };
                        if (picker.ShowDialog(this) != true) return;
                        drive.ImportDesktopClient(picker.FileName);
                    }
                    if (!drive.Authorized) await drive.ConnectAsync(_exportCts.Token);
                    await drive.UploadExportAsync(save.FileName, hash, _exportCts.Token);
            if (AppContext.GetData("CameraGuard.InstalledReviewRoot") is string driveReviewRoot)
                File.WriteAllText(Path.Combine(driveReviewRoot, "product-drive.pass"), "verified");
                    if (!_closed) StatusText.Text = "Cópia verificada no Google Drive. MP4 local preservado.";
                }
                catch (OperationCanceledException) when (_exportCts.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    if (!_closed) System.Windows.MessageBox.Show(this,
                        "O MP4 local foi preservado. " + ex.Message, "CameraGuard — envio",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (_closed) return;
            }
            System.Windows.MessageBox.Show(this,
                (cutAB ? "Trecho A-B exportado e verificado." : "Janela MP4 exportada e verificada.") +
                "\n\n" + Path.GetFileName(save.FileName),
                "CameraGuard — exportação", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException) when (_exportCts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_closed) System.Windows.MessageBox.Show(this, ex.Message, "Falha na exportação", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _exportCts.Dispose();
            _exportCts = null;
            if (!_closed) ExportWindowButton.IsEnabled = _mediaReady;
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.OriginalSource is System.Windows.Controls.TextBox || e.OriginalSource is System.Windows.Controls.ComboBox) return;
        switch (e.Key)
        {
            case Key.Space: TogglePlay(); e.Handled = true; break;
            case Key.Left: _ = SeekAsync(CurrentPosition() - TimeSpan.FromSeconds(5)); e.Handled = true; break;
            case Key.Right: _ = SeekAsync(CurrentPosition() + TimeSpan.FromSeconds(5)); e.Handled = true; break;
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closed = true;
        _timer.Stop();
        _windowCts?.Cancel();
        _thumbnailCts?.Cancel();
        _exportCts?.Cancel();
        try { VideoElement.Stop(); VideoElement.Source = null; } catch { }
        _windowCts?.Dispose();
        _thumbnailCts?.Dispose();
        // Export CTS is disposed by the async export's finally block.
    }

    private void SetBusy(bool busy, string message)
    {
        StatusText.Text = message;
        PlayButton.IsEnabled = BackButton.IsEnabled = ForwardButton.IsEnabled = TimelineSlider.IsEnabled = !busy;
        MarkAButton.IsEnabled = MarkBButton.IsEnabled = !busy;
        ExportWindowButton.IsEnabled = !busy && _mediaReady && _exportCts is null;
        PlaybackOverlay.Text = busy ? "PREPARANDO VÍDEO" : (_playing ? "REPRODUZINDO" : "PRONTO");
    }

    private string WallClock(TimeSpan position)
    {
        var marker = _entry.Timeline.Where(x => x.Offset <= position).OrderByDescending(x => x.Offset).FirstOrDefault();
        if (marker is not null)
        {
            var delta = position - marker.Offset;
            if (delta < TimeSpan.Zero) delta = TimeSpan.Zero;
            if (delta > marker.Duration) delta = marker.Duration;
            return (marker.ProgramTime.ToLocalTime() + delta).ToString("dd/MM/yyyy HH:mm:ss");
        }
        return _entry.Date.Add(position).ToString("dd/MM/yyyy HH:mm:ss");
    }
    private static string DisplayTime(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
}
