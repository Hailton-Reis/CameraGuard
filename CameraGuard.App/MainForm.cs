using System.Drawing;
using System.Windows.Forms;
using CameraGuard.App.Diagnostics;
using CameraGuard.Core.Recording;
using CameraGuard.Infrastructure.Protection;
using CameraGuard.Infrastructure.Updates;
using CameraGuard.Recording;


namespace CameraGuard.App;


public sealed class MainForm : Form
{
    private const string CurrentPatch = "R016.13";


    private readonly RecorderCoordinator _recorder;
    private readonly ProtectedRangeService _protection;
    private readonly DiagnosticsService _diagnostics;
    private readonly PreflightService _preflight;
    private readonly string _diagnosticsDirectory;
    private readonly Func<SettingsView> _settingsViewFactory;
    private SettingsView? _settingsView;
    private readonly Func<Form> _historyFormFactory;
    private readonly CameraGuard.Infrastructure.Storage.RecordingLibraryService _library;
    private readonly CameraGuard.Infrastructure.Diagnostics.SupportBundleService _support;
    private readonly UpdateChannelService _updates;
    private UpdateRelease? _availableUpdate;
    private StagedUpdateResult? _stagedUpdate;


    private Image? _brandImage;
    private readonly TabControl _tabs = new()
    {
        Dock = DockStyle.Fill, Appearance = TabAppearance.FlatButtons,
        SizeMode = TabSizeMode.Fixed, ItemSize = new Size(0, 1), TabStop = false
    };
    private readonly TabPage _homeTab = new("Início");
    private readonly TabPage _settingsTab = new("Configurações");
    private readonly TabPage _aboutTab = new("Sobre");


    private readonly RecordingOverview _overview = new();
    private readonly Button _updateButton = new();
    private readonly Button _stageUpdateButton = new();
    private readonly Button _installUpdateButton = new();
    private readonly Label _updateStatus = new();


    public MainForm(
        RecorderCoordinator recorder,
        ProtectedRangeService protection,
        DiagnosticsService diagnostics,
        PreflightService preflight,
        string diagnosticsDirectory,
        Func<SettingsView> settingsViewFactory,
        Func<Form> historyFormFactory,
        CameraGuard.Infrastructure.Storage.RecordingLibraryService library,
        CameraGuard.Infrastructure.Diagnostics.SupportBundleService support,
        UpdateChannelService updates)
    {
        _recorder = recorder;
        _protection = protection;
        _diagnostics = diagnostics;
        _preflight = preflight;
        _diagnosticsDirectory = diagnosticsDirectory;
        _settingsViewFactory = settingsViewFactory;
        _historyFormFactory = historyFormFactory;
        _library = library;
        _support = support;
        _updates = updates;
        _recorder.StatusChanged += OnStatusChanged;


        Text = "CameraGuard";
        UiStyle.ApplyForm(this, new Size(1260, 760), new Size(940, 550));
        StartPosition = FormStartPosition.CenterScreen;


        BuildHomeTab();
        BuildSettingsTab();
        BuildAboutTab();


        _tabs.TabPages.Add(_homeTab);
        _tabs.TabPages.Add(_settingsTab);
        _tabs.TabPages.Add(_aboutTab);
        _tabs.Selecting += OnTabSelecting;
        _tabs.Selected += async (_, _) =>
        {
            if (_tabs.SelectedTab == _settingsTab && !IsRecordingLike(_recorder.Status.State))
                await EnsureSettingsView().RefreshDevicesAsync(showErrors: false);
        };


        BuildNavigationShell();
        Render(_recorder.Status);
        Shown += async (_, _) =>
        {
            _ = RefreshOverviewAsync();
            await Task.Delay(900);
            if (!IsDisposed && !Disposing)
                await CheckForUpdatesAsync();
        };
    }


    private async Task RefreshOverviewAsync()
    {
        try
        {
            var days = await Task.Run(_library.ListDays);
            if (IsDisposed || Disposing) return;
            _overview.DayCountText.Text = days.Count.ToString();
            var duration = TimeSpan.FromTicks(days.Sum(day => day.Duration.Ticks));
            _overview.TotalDurationText.Text = $"Duração total: {(long)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
            _overview.RecentList.ItemsSource = days.Take(5).Select(day =>
                $"{day.Date:dd/MM/yyyy}     {day.Duration:hh\\:mm\\:ss}     {day.FragmentCount} fragmentos").ToArray();
            _overview.RecentEmptyText.Visibility = days.Count == 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            if (!IsDisposed && !Disposing)
            {
                _overview.RecentEmptyText.Text = "Não foi possível consultar as gravações.";
                _overview.RecentEmptyText.Visibility = System.Windows.Visibility.Visible;
            }
        }
    }

    private void BuildNavigationShell()
    {
        BackColor = UiStyle.WorkspaceBackground;
        var shell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = UiStyle.WorkspaceBackground };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190));
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var sidebar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            Padding = new Padding(12, 16, 12, 12), BackColor = UiStyle.WorkspaceSurface, AutoScroll = true
        };
        using var resource = typeof(MainForm).Assembly.GetManifestResourceStream("CameraGuard.Brand.png");
        if (resource is not null)
        {
            using var original = Image.FromStream(resource);
            _brandImage = new Bitmap(original);
        }
        sidebar.Controls.Add(new PictureBox { Width = 160, Height = 92, Image = _brandImage, SizeMode = PictureBoxSizeMode.Zoom });
        sidebar.Controls.Add(new Label
        {
            Text = "CameraGuard", Width = 160, Height = 40, TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI Semibold", 14F), ForeColor = UiStyle.WorkspaceText
        });

        var home = AddNavigationButton(sidebar, "Visão geral", () => _tabs.SelectedTab = _homeTab);
        AddNavigationButton(sidebar, "Gravações", OpenHistory);
        var settings = AddNavigationButton(sidebar, "Configurações", OpenSettings);
        var about = AddNavigationButton(sidebar, "Sobre", () => _tabs.SelectedTab = _aboutTab);
        void HighlightSelection()
        {
            home.BackColor = _tabs.SelectedTab == _homeTab ? UiStyle.WorkspaceSelection : UiStyle.WorkspaceSurface;
            settings.BackColor = _tabs.SelectedTab == _settingsTab ? UiStyle.WorkspaceSelection : UiStyle.WorkspaceSurface;
            about.BackColor = _tabs.SelectedTab == _aboutTab ? UiStyle.WorkspaceSelection : UiStyle.WorkspaceSurface;
        }
        _tabs.SelectedIndexChanged += (_, _) => HighlightSelection();
        HighlightSelection();

        shell.Controls.Add(sidebar, 0, 0);
        shell.Controls.Add(_tabs, 1, 0);
        Controls.Add(shell);
    }

    private static Button AddNavigationButton(FlowLayoutPanel sidebar, string text, Action select)
    {
        var button = new Button { Text = text, Width = 160, Height = 44, TextAlign = ContentAlignment.MiddleLeft };
        UiStyle.StyleWorkspaceButton(button);
        button.Click += (_, _) => select();
        sidebar.Controls.Add(button);
        return button;
    }

    private void BuildHomeTab()
    {
        _homeTab.BackColor = UiStyle.WorkspaceBackground;
        _overview.RecordButton.Click += async (_, _) => await ToggleRecordingAsync();
        _overview.ProtectButton.Click += async (_, _) => await ProtectLastClassAsync();
        _overview.SettingsButton.Click += (_, _) => OpenSettings();
        _overview.PreflightButton.Click += async (_, _) => await RunPreflightAsync();
        _overview.StopButton.Click += async (_, _) => await ToggleRecordingAsync();
        _overview.AllRecordingsButton.Click += (_, _) => OpenHistory();
        _overview.HistoryButton.Click += (_, _) => OpenHistory();
        _overview.FolderButton.Click += (_, _) => OpenRecordingsFolder();
        _overview.DiagnosticButton.Click += async (_, _) => await CreateDiagnosticAsync();
        _overview.SupportButton.Click += async (_, _) => await CreateSupportBundleAsync();
        _homeTab.Controls.Add(new System.Windows.Forms.Integration.ElementHost
        {
            Dock = DockStyle.Fill,
            BackColor = UiStyle.WorkspaceBackground,
            Child = _overview
        });
    }

    private static void ConfigureButton(Button button, string text, Func<Task> action)
    {
        button.Text = text;
        button.Dock = DockStyle.Fill;
        button.Margin = new Padding(3);
        UiStyle.StyleWorkspaceButton(button);
        button.Click += async (_, _) => await action();
    }


    private void BuildSettingsTab()
    {
        _settingsTab.Padding = new Padding(4);
        _settingsTab.BackColor = UiStyle.WorkspaceSurface;
        // A árvore de controles de Configurações é grande e não precisa ficar residente
        // quando o CameraGuard trabalha apenas na bandeja. Ela é criada no primeiro acesso.
    }

    private SettingsView EnsureSettingsView()
    {
        if (_settingsView is not null) return _settingsView;
        _settingsView = _settingsViewFactory();
        _settingsView.Dock = DockStyle.Fill;
        _settingsTab.Controls.Add(_settingsView);
        return _settingsView;
    }


    private void BuildAboutTab()
    {
        _aboutTab.Padding = new Padding(10);
        _aboutTab.BackColor = UiStyle.Surface;


        var content = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(8)
        };


        content.Controls.Add(new Label
        {
            Text = "CameraGuard",
            AutoSize = true,
            Font = new Font("Segoe UI Semibold", 16F, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 4)
        });
        content.Controls.Add(new Label
        {
            Text = $"Versão {Application.ProductVersion}  •  Build {CurrentPatch}",
            AutoSize = true,
            ForeColor = Color.FromArgb(80, 80, 80),
            Margin = new Padding(0, 0, 0, 10)
        });
        content.Controls.Add(new Label
        {
            Text = "Gravação local, visível e resiliente para Windows, com prioridade de câmera/microfone, failover e armazenamento por dia.",
            AutoSize = true,
            MaximumSize = new Size(500, 0),
            Margin = new Padding(0, 0, 0, 12)
        });


        var dedicationBox = new GroupBox
        {
            Text = "Dedicatória",
            Width = 500,
            Height = 82,
            Margin = new Padding(0, 0, 0, 18)
        };
        dedicationBox.Controls.Add(new Label
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(10),
            TextAlign = ContentAlignment.MiddleLeft,
            Text = "Com gratidão a Deus e à minha esposa, que inspirou a criação deste projeto e o propósito de tornar nossa rotina mais segura e tranquila."
        });
        content.Controls.Add(dedicationBox);


        _updateButton.Text = "Verificar atualizações";
        _updateButton.AutoSize = true;
        _updateButton.Height = 30;
        _updateButton.Click += async (_, _) => await CheckForUpdatesAsync();
        content.Controls.Add(_updateButton);


        _stageUpdateButton.Text = "Baixar atualização";
        _stageUpdateButton.AutoSize = true;
        _stageUpdateButton.Height = 30;
        _stageUpdateButton.Enabled = false;
        _stageUpdateButton.Click += async (_, _) => await StageUpdateAsync();
        content.Controls.Add(_stageUpdateButton);


        _installUpdateButton.Text = "Instalar atualização";
        _installUpdateButton.AutoSize = true;
        _installUpdateButton.Height = 30;
        _installUpdateButton.Enabled = false;
        _installUpdateButton.Click += async (_, _) => await InstallUpdateAsync();
        content.Controls.Add(_installUpdateButton);


        _updateStatus.AutoSize = true;
        _updateStatus.MaximumSize = new Size(500, 0);
        _updateStatus.ForeColor = Color.FromArgb(70, 70, 70);
        _updateStatus.Margin = new Padding(0, 8, 0, 0);
        _updateStatus.Text = "Atualizações via GitHub Releases. O CameraGuard compara a versão publicada e valida o SHA-256 do Setup informado pelo GitHub antes de instalar.";
        content.Controls.Add(_updateStatus);


        UiStyle.StyleButton(_stageUpdateButton, primary: true);
        _aboutTab.Controls.Add(content);
        UiStyle.ApplyWorkspaceTheme(_aboutTab);
    }


    public RecordingStatus CurrentStatus => _recorder.Status;


    public async Task ToggleFromTrayAsync() => await ToggleRecordingAsync();


    public void OpenSettings()
    {
        if (IsRecordingLike(_recorder.Status.State))
        {
            MessageBox.Show("Pare a gravação antes de alterar configurações de câmera, áudio ou armazenamento.", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }


        EnsureSettingsView();
        // O evento Selected faz a descoberta uma única vez. Evite disparar dois probes
        // FFmpeg concorrentes ao abrir Configurações pelo botão da tela inicial.
        _tabs.SelectedTab = _settingsTab;
    }


    private void OnTabSelecting(object? sender, TabControlCancelEventArgs e)
    {
        if (e.TabPage == _settingsTab && IsRecordingLike(_recorder.Status.State))
        {
            e.Cancel = true;
            MessageBox.Show("As configurações ficam bloqueadas durante a gravação.", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }


    public async Task RunPreflightAsync()
    {
        if (IsRecordingLike(_recorder.Status.State))
        {
            MessageBox.Show("Pare a gravação antes de testar câmeras e capacidades do sistema.", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }


        _overview.PreflightButton.IsEnabled = false;
        try
        {
            var report = await _preflight.RunAsync(probeCameraCapabilities: true);
            var path = await _preflight.SaveReportAsync(report, _diagnosticsDirectory);
            var icon = report.HasFailures ? MessageBoxIcon.Warning : MessageBoxIcon.Information;
            MessageBox.Show(
                $"Teste concluído.\n\nAprovados: {report.PassCount}\nAvisos: {report.WarningCount}\nFalhas: {report.FailCount}\n\nRelatório: {path}",
                "CameraGuard — teste do sistema",
                MessageBoxButtons.OK,
                icon);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Falha no teste do sistema:\n{ex.Message}", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { _overview.PreflightButton.IsEnabled = true; }
    }


    public void OpenHistory()
    {
        using var form = _historyFormFactory();
        form.ShowDialog(this);
    }


    public void OpenRecordingsFolder()
    {
        try { _library.OpenRoot(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }


    public async Task CreateSupportBundleAsync()
    {
        _overview.SupportButton.IsEnabled = false;
        try
        {
            var path = await _support.CreateAsync();
            MessageBox.Show(
                $"Pacote de suporte criado em:\n{path}\n\nNenhum vídeo e nenhum banco de catálogo foram incluídos.",
                "CameraGuard — suporte", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Não foi possível criar o pacote de suporte:\n{ex.Message}", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { _overview.SupportButton.IsEnabled = true; }
    }


    public void ShowLowBatteryNotice(int percent)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;


        void Show()
        {
            if (IsDisposed || Disposing) return;
            MessageBox.Show(
                $"A bateria chegou a {percent}%. A gravação foi finalizada com segurança para reduzir o risco de corromper o fragmento atual.",
                "CameraGuard — bateria baixa", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }


        if (InvokeRequired)
        {
            try { BeginInvoke((Action)Show); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) when (IsDisposed || Disposing || !IsHandleCreated) { }
        }
        else
        {
            Show();
        }
    }


    public async Task ProtectLastClassAsync()
    {
        try
        {
            var range = await _protection.ProtectLastClassAsync(DateTimeOffset.Now, "Proteção solicitada pela interface");
            var localStart = range.StartUtc.ToLocalTime();
            var localEnd = range.EndUtc.ToLocalTime();
            MessageBox.Show($"Protegido: {localStart:dd/MM/yyyy HH:mm:ss} até {localEnd:HH:mm:ss}.", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Não foi possível proteger a aula: {ex.Message}", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }


    public async Task StopForExitAsync(CancellationToken cancellationToken = default)
    {
        if (IsRecordingLike(_recorder.Status.State)) await _recorder.StopAsync(cancellationToken);
    }


    private async Task ToggleRecordingAsync()
    {
        _overview.RecordButton.IsEnabled = false;
        _overview.StopButton.IsEnabled = false;
        try
        {
            if (_recorder.Status.State is RecordingState.Stopped or RecordingState.ErrorNoCamera or RecordingState.ErrorRecording)
                await _recorder.StartAsync();
            else
                await _recorder.StopAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { if (!IsDisposed && !Disposing) Render(_recorder.Status); }
    }


    private async Task CreateDiagnosticAsync()
    {
        try
        {
            var path = await _diagnostics.CreateSnapshotAsync(_diagnosticsDirectory);
            MessageBox.Show($"Diagnóstico salvo em:\n{path}", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Falha ao gerar diagnóstico: {ex.Message}", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }


    private async Task CheckForUpdatesAsync()
    {
        _updateButton.Enabled = false;
        _stageUpdateButton.Enabled = false;
        _availableUpdate = null;
        _stagedUpdate = null;
        _installUpdateButton.Enabled = false;
        _updateStatus.Text = "Consultando a última Release publicada no GitHub...";


        try
        {
            var result = await _updates.CheckAsync();
            _updateStatus.Text = result.Message;


            if (result.Status == UpdateCheckStatus.UpdateAvailable &&
                result.IntegrityAvailable &&
                result.Release is not null)
            {
                _availableUpdate = result.Release;
                _stageUpdateButton.Enabled = !IsRecordingLike(_recorder.Status.State);
                _updateStatus.Text += " O Setup será baixado somente após sua confirmação.";
            }
        }
        catch (Exception ex)
        {
            _updateStatus.Text = $"Não foi possível verificar atualizações no GitHub: {ex.Message}";
        }
        finally
        {
            _updateButton.Enabled = true;
        }
    }


    private async Task StageUpdateAsync()
    {
        if (_availableUpdate is null)
        {
            _updateStatus.Text = "Verifique o GitHub novamente antes de preparar uma atualização.";
            return;
        }


        if (IsRecordingLike(_recorder.Status.State))
        {
            _updateStatus.Text = "Finalize a gravação antes de baixar/preparar uma atualização.";
            return;
        }


        var confirmation = MessageBox.Show(
            $"Baixar e validar {_availableUpdate.Version} ({_availableUpdate.TagName})?\n\n" +
            "O Setup será salvo em cache e validado pelo tamanho e digest SHA-256 publicados pelo GitHub. A instalação só começa quando você clicar em Instalar atualização.",
            "CameraGuard — atualização",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);


        if (confirmation != DialogResult.Yes) return;


        _stageUpdateButton.Enabled = false;
        _updateButton.Enabled = false;
        _updateStatus.Text = "Baixando o Setup da Release e verificando tamanho + SHA-256...";


        try
        {
            var staged = await _updates.StageAsync(_availableUpdate);
            _stagedUpdate = staged;
            _installUpdateButton.Enabled = !IsRecordingLike(_recorder.Status.State);
            _updateStatus.Text =
                $"Setup verificado e pronto: {staged.Version} ({staged.TagName}). " +
                $"Rollback: {staged.RollbackPolicy}; cache={staged.MaxCachedPackages}. " +
                "Clique em Instalar atualização quando quiser aplicar.";
        }
        catch (Exception ex)
        {
            _updateStatus.Text = $"Falha ao preparar atualização: {ex.Message}";
        }
        finally
        {
            _updateButton.Enabled = true;
            _stageUpdateButton.Enabled =
                _availableUpdate is not null && !IsRecordingLike(_recorder.Status.State);
        }
    }


    private async Task InstallUpdateAsync()
    {
        if (_stagedUpdate is null)
        {
            _updateStatus.Text = "Baixe e valide a atualização antes de instalar.";
            return;
        }

        if (IsRecordingLike(_recorder.Status.State))
        {
            _updateStatus.Text = "Finalize a gravação antes de instalar uma atualização.";
            return;
        }

        var confirmation = MessageBox.Show(
            $"Instalar {_stagedUpdate.Version} ({_stagedUpdate.TagName}) agora?\n\n" +
            "O CameraGuard será fechado, o Setup validado será executado e o aplicativo será aberto novamente ao concluir.",
            "CameraGuard — instalar atualização",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (confirmation != DialogResult.Yes) return;

        _installUpdateButton.Enabled = false;
        _stageUpdateButton.Enabled = false;
        _updateButton.Enabled = false;
        _updateStatus.Text = "Preparando instalação segura. O CameraGuard será encerrado...";

        try
        {
            await _updates.PrepareInstallationAsync(_stagedUpdate, Environment.ProcessId);
            Application.Exit();
        }
        catch (Exception ex)
        {
            _updateStatus.Text = $"Não foi possível iniciar a atualização: {ex.Message}";
            _updateButton.Enabled = true;
            _stageUpdateButton.Enabled = _availableUpdate is not null;
            _installUpdateButton.Enabled = _stagedUpdate is not null;
        }
    }


    private void OnStatusChanged(RecordingStatus status)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;


        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed && !Disposing)
                        Render(status);
                }));
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) when (IsDisposed || Disposing || !IsHandleCreated) { }
            return;
        }


        Render(status);
    }


    private void Render(RecordingStatus status)
    {
        _overview.CaptureStatus.Text = status.State switch
        {
            RecordingState.Starting => "● INICIANDO",
            RecordingState.RecordingPrimary => "● GRAVANDO",
            RecordingState.RecordingFallback => "● GRAVANDO — RESERVA",
            RecordingState.Reconnecting => "● RECONECTANDO",
            RecordingState.ErrorNoCamera => "⚠ SEM CÂMERA",
            RecordingState.ErrorRecording => "⚠ FALHA NA GRAVAÇÃO",
            RecordingState.Stopping => "● FINALIZANDO",
            _ => "○ PARADO"
        };


        _overview.CaptureStatus.Foreground = new System.Windows.Media.SolidColorBrush(status.State switch
        {
            RecordingState.RecordingPrimary => System.Windows.Media.Color.FromRgb(255, 132, 132),
            RecordingState.RecordingFallback => System.Windows.Media.Color.FromRgb(255, 204, 122),
            RecordingState.ErrorNoCamera or RecordingState.ErrorRecording => System.Windows.Media.Color.FromRgb(255, 204, 122),
            RecordingState.Reconnecting or RecordingState.Starting or RecordingState.Stopping => System.Windows.Media.Color.FromRgb(255, 204, 122),
            _ => System.Windows.Media.Color.FromRgb(233, 247, 252)
        });


        _overview.CameraHealthText.Text = status.Camera?.FriendlyName ?? "—";
        _overview.AudioHealthText.Text = status.Microphone?.FriendlyName ?? "—";
        _overview.Message.Text = status.Message ?? string.Empty;
        _overview.RecordButton.IsEnabled = !IsRecordingLike(status.State);
        _overview.StopButton.IsEnabled = status.State is RecordingState.RecordingPrimary
            or RecordingState.RecordingFallback or RecordingState.Reconnecting;
        _overview.ProtectButton.IsEnabled = true;
        var idle = !IsRecordingLike(status.State);
        _overview.SettingsButton.IsEnabled = idle;
        if (_settingsView is not null) _settingsView.Enabled = idle;
        _overview.PreflightButton.IsEnabled = idle;
        _stageUpdateButton.Enabled = idle && _availableUpdate is not null;
        _installUpdateButton.Enabled = idle && _stagedUpdate is not null;
    }


    public static bool IsRecordingLike(RecordingState state) => state is
        RecordingState.Starting or RecordingState.RecordingPrimary or RecordingState.RecordingFallback or RecordingState.Reconnecting or RecordingState.Stopping;


    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _recorder.StatusChanged -= OnStatusChanged;
            _brandImage?.Dispose();
        }
        base.Dispose(disposing);
    }
}