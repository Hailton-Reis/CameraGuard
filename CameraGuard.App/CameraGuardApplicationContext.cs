using System.Drawing;
using System.Windows.Forms;
using CameraGuard.Core.Recording;
using CameraGuard.Recording;

namespace CameraGuard.App;

public sealed class CameraGuardApplicationContext : ApplicationContext
{
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly MainForm _mainForm;
    private readonly RecorderCoordinator _recorder;
    private readonly ToolStripMenuItem _recordItem;
    private readonly ToolStripMenuItem _settingsItem;
    private readonly ToolStripMenuItem _testItem;

    private int _exitStarted;
    private bool _trayDisposed;

    private bool ExitStarted => Volatile.Read(ref _exitStarted) != 0;
    private bool MainFormAlive => !_mainForm.IsDisposed && !_mainForm.Disposing;

    public CameraGuardApplicationContext(MainForm mainForm, RecorderCoordinator recorder, bool startMinimized)
    {
        _mainForm = mainForm;
        _recorder = recorder;

        _mainForm.FormClosing += OnMainFormClosing;
        _mainForm.FormClosed += OnMainFormClosed;
        _recorder.StatusChanged += OnStatusChanged;

        _recordItem = new ToolStripMenuItem("Iniciar gravação");
        _recordItem.Click += async (_, _) => await RunMainFormActionAsync(() => _mainForm.ToggleFromTrayAsync());

        _settingsItem = new ToolStripMenuItem("Configurações");
        _settingsItem.Click += (_, _) => RunMainFormAction(_mainForm.OpenSettings);

        _testItem = new ToolStripMenuItem("Testar sistema");
        _testItem.Click += async (_, _) => await RunMainFormActionAsync(() => _mainForm.RunPreflightAsync());

        _menu = BuildMenu();
        _tray = new NotifyIcon
        {
            Visible = true,
            Icon = SystemIcons.Application,
            Text = "CameraGuard — parado",
            ContextMenuStrip = _menu
        };
        _tray.DoubleClick += (_, _) => ShowMainWindow();

        if (!startMinimized) ShowMainWindow();
        UpdateMenu(_recorder.Status);
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();

        menu.Items.Add("Abrir CameraGuard", null, (_, _) => ShowMainWindow());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_recordItem);

        menu.Items.Add(
            "Proteger última aula",
            null,
            async (_, _) => await RunMainFormActionAsync(() => _mainForm.ProtectLastClassAsync()));

        menu.Items.Add("Gravações", null, (_, _) => RunMainFormAction(_mainForm.OpenHistory));
        menu.Items.Add("Abrir pasta de gravações", null, (_, _) => RunMainFormAction(_mainForm.OpenRecordingsFolder));

        menu.Items.Add(
            "Criar pacote de suporte",
            null,
            async (_, _) => await RunMainFormActionAsync(() => _mainForm.CreateSupportBundleAsync()));

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_settingsItem);
        menu.Items.Add(_testItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, async (_, _) => await RequestExitAsync(confirmRecording: true));

        return menu;
    }

    private void OnStatusChanged(RecordingStatus status)
    {
        if (ExitStarted || _trayDisposed) return;

        if (!MainFormAlive)
        {
            ExitAfterUnexpectedFormDisposal();
            return;
        }

        if (_mainForm.IsHandleCreated && _mainForm.InvokeRequired)
        {
            try
            {
                _mainForm.BeginInvoke(new Action(() => OnStatusChanged(status)));
            }
            catch (ObjectDisposedException)
            {
                ExitAfterUnexpectedFormDisposal();
            }
            catch (InvalidOperationException) when (!MainFormAlive || ExitStarted)
            {
                ExitAfterUnexpectedFormDisposal();
            }
            return;
        }

        if (_trayDisposed) return;

        _tray.Text = status.State switch
        {
            RecordingState.RecordingPrimary => "CameraGuard — GRAVANDO",
            RecordingState.RecordingFallback => "CameraGuard — GRAVANDO (reserva)",
            RecordingState.Reconnecting => "CameraGuard — reconectando câmera",
            RecordingState.ErrorNoCamera => "CameraGuard — SEM CÂMERA",
            RecordingState.ErrorRecording => "CameraGuard — falha na gravação",
            RecordingState.Starting => "CameraGuard — iniciando",
            RecordingState.Stopping => "CameraGuard — finalizando",
            _ => "CameraGuard — parado"
        };

        UpdateMenu(status);

        if (status.State is RecordingState.ErrorNoCamera or RecordingState.ErrorRecording)
            _tray.ShowBalloonTip(
                8000,
                status.State == RecordingState.ErrorNoCamera ? "CameraGuard — sem câmera" : "CameraGuard — falha na gravação",
                status.Message ?? "Confira o diagnóstico no CameraGuard.",
                ToolTipIcon.Error);
    }

    private void UpdateMenu(RecordingStatus status)
    {
        if (ExitStarted || _trayDisposed) return;

        var recordingLike = global::CameraGuard.App.MainForm.IsRecordingLike(status.State);
        _recordItem.Text = recordingLike ? "Parar gravação" : "Iniciar gravação";
        _settingsItem.Enabled = !recordingLike;
        _testItem.Enabled = !recordingLike;
    }

    private void OnMainFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (ExitStarted) return;

        // Shutdown/logoff real: não esconder a janela; finalizar o HLS dentro do prazo do Windows.
        if (e.CloseReason is CloseReason.WindowsShutDown or CloseReason.TaskManagerClosing or CloseReason.ApplicationExitCall)
        {
            if (!TryBeginExit()) return;

            DisableTrayDuringExit();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                Task.Run(
                        () => MainFormAlive ? _mainForm.StopForExitAsync(cts.Token) : Task.CompletedTask,
                        CancellationToken.None)
                    .Wait(cts.Token);
            }
            catch
            {
                // Boot recovery tratará eventual finalização incompleta.
            }
            finally
            {
                UnsubscribeRuntimeEvents();
                DisposeTray();
                ExitThread();
            }
            return;
        }

        if (global::CameraGuard.App.MainForm.IsRecordingLike(_recorder.Status.State))
        {
            // Regra de produto: durante gravação, X apenas esconde para a bandeja.
            e.Cancel = true;
            if (MainFormAlive) _mainForm.Hide();
            return;
        }

        // Parado: X significa sair do aplicativo.
        // Cancela este fechamento e agenda a saída centralizada para que a bandeja seja
        // desmontada ANTES de a MainForm ser descartada.
        e.Cancel = true;
        QueueExitWithoutPrompt();
    }

    private void OnMainFormClosed(object? sender, FormClosedEventArgs e)
    {
        // Rede de segurança: se a janela foi descartada por qualquer caminho inesperado,
        // nunca mantenha um NotifyIcon apontando para uma MainForm morta.
        Interlocked.Exchange(ref _exitStarted, 1);
        UnsubscribeRuntimeEvents();
        DisposeTray();
        ExitThread();
    }

    public void ShowWarning(string title, string message)
    {
        if (ExitStarted || _trayDisposed) return;

        if (!MainFormAlive)
        {
            ExitAfterUnexpectedFormDisposal();
            return;
        }

        if (_mainForm.IsHandleCreated && _mainForm.InvokeRequired)
        {
            try
            {
                _mainForm.BeginInvoke(new Action(() => ShowWarning(title, message)));
            }
            catch (ObjectDisposedException)
            {
                ExitAfterUnexpectedFormDisposal();
            }
            catch (InvalidOperationException) when (!MainFormAlive || ExitStarted)
            {
                ExitAfterUnexpectedFormDisposal();
            }
            return;
        }

        if (!_trayDisposed)
            _tray.ShowBalloonTip(10000, title, message, ToolTipIcon.Warning);
    }

    private void ShowMainWindow()
    {
        if (ExitStarted || _trayDisposed) return;

        if (!MainFormAlive)
        {
            ExitAfterUnexpectedFormDisposal();
            return;
        }

        try
        {
            _mainForm.Show();
            if (_mainForm.WindowState == FormWindowState.Minimized)
                _mainForm.WindowState = FormWindowState.Normal;
            _mainForm.Activate();
        }
        catch (ObjectDisposedException)
        {
            ExitAfterUnexpectedFormDisposal();
        }
        catch (InvalidOperationException) when (!MainFormAlive || ExitStarted)
        {
            ExitAfterUnexpectedFormDisposal();
        }
    }

    private async Task RequestExitAsync(bool confirmRecording)
    {
        if (ExitStarted) return;

        if (confirmRecording && global::CameraGuard.App.MainForm.IsRecordingLike(_recorder.Status.State))
        {
            var result = MessageBox.Show(
                "A gravação está em andamento. Deseja parar a gravação e sair?",
                "CameraGuard",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (result != DialogResult.Yes) return;
        }

        if (!TryBeginExit()) return;
        DisableTrayDuringExit();

        try
        {
            if (MainFormAlive)
                await _mainForm.StopForExitAsync();
        }
        catch
        {
            // A saída deve continuar mesmo se a parada já estiver parcialmente concluída.
            // O boot recovery cobre eventual sessão interrompida.
        }
        finally
        {
            UnsubscribeRuntimeEvents();
            DisposeTray();

            if (MainFormAlive)
            {
                _mainForm.FormClosing -= OnMainFormClosing;
                _mainForm.FormClosed -= OnMainFormClosed;
                _mainForm.Close();
            }

            ExitThread();
        }
    }

    private void QueueExitWithoutPrompt()
    {
        if (ExitStarted) return;

        try
        {
            if (MainFormAlive && _mainForm.IsHandleCreated)
            {
                _mainForm.BeginInvoke(new Action(() => _ = RequestExitAsync(confirmRecording: false)));
            }
            else
            {
                _ = RequestExitAsync(confirmRecording: false);
            }
        }
        catch (ObjectDisposedException)
        {
            ExitAfterUnexpectedFormDisposal();
        }
        catch (InvalidOperationException)
        {
            ExitAfterUnexpectedFormDisposal();
        }
    }

    private async Task RunMainFormActionAsync(Func<Task> action)
    {
        if (ExitStarted || !MainFormAlive) return;

        try
        {
            await action();
        }
        catch (ObjectDisposedException)
        {
            ExitAfterUnexpectedFormDisposal();
        }
        catch (InvalidOperationException) when (!MainFormAlive || ExitStarted)
        {
            ExitAfterUnexpectedFormDisposal();
        }
    }

    private void RunMainFormAction(Action action)
    {
        if (ExitStarted || !MainFormAlive) return;

        try
        {
            action();
        }
        catch (ObjectDisposedException)
        {
            ExitAfterUnexpectedFormDisposal();
        }
        catch (InvalidOperationException) when (!MainFormAlive || ExitStarted)
        {
            ExitAfterUnexpectedFormDisposal();
        }
    }

    private bool TryBeginExit()
        => Interlocked.CompareExchange(ref _exitStarted, 1, 0) == 0;

    private void DisableTrayDuringExit()
    {
        if (_trayDisposed) return;

        try
        {
            _menu.Enabled = false;
            _menu.Close();
        }
        catch { }

        try { _tray.Text = "CameraGuard — saindo"; } catch { }
    }

    private void UnsubscribeRuntimeEvents()
    {
        try { _recorder.StatusChanged -= OnStatusChanged; } catch { }
        try { _mainForm.FormClosing -= OnMainFormClosing; } catch { }
        try { _mainForm.FormClosed -= OnMainFormClosed; } catch { }
    }

    private void DisposeTray()
    {
        if (_trayDisposed) return;
        _trayDisposed = true;

        try { _tray.Visible = false; } catch { }
        try { _tray.ContextMenuStrip = null; } catch { }
        try { _menu.Close(); } catch { }
        try { _menu.Dispose(); } catch { }
        try { _tray.Dispose(); } catch { }
    }

    private void ExitAfterUnexpectedFormDisposal()
    {
        if (!TryBeginExit() && _trayDisposed) return;

        UnsubscribeRuntimeEvents();
        DisposeTray();
        ExitThread();
    }
}
