using System.Drawing;
using System.Windows.Forms;
using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Application;
using CameraGuard.Infrastructure.Configuration;
using CameraGuard.Infrastructure.Storage;
using CameraGuard.Recording.Devices;


namespace CameraGuard.App;


public sealed class SettingsView : UserControl
{
    private sealed record DeviceEntry(string Id, string Name, bool Available, string? DisplayName = null)
    {
        public override string ToString()
        {
            var label = DisplayName ?? Name;
            return Available ? label : $"{label} (indisponível)";
        }
    }


    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly FfmpegDeviceDiscovery _discovery;
    private readonly StartupRegistrationService _startup;
    private readonly string _executablePath;
    private readonly Func<bool> _isRecording;
    private readonly StorageRootMigrationService? _rootMigration;
    private readonly string? _runtimeStorageRootOverride;
    private readonly string? _runtimeArchiveRootOverride;


    private readonly CheckedListBox _cameras = new() { CheckOnClick = true, Dock = DockStyle.Fill };
    private readonly CheckedListBox _microphones = new() { CheckOnClick = true, Dock = DockStyle.Fill };
    private readonly Button _refreshDevices = new() { Text = "Atualizar dispositivos", AutoSize = true, Height = 28, FlatStyle = FlatStyle.System };
    private readonly Label _deviceStatus = new() { AutoSize = true, ForeColor = Color.FromArgb(75, 75, 75), Padding = new Padding(0, 7, 0, 0) };


    private readonly NumericUpDown _width = new() { Minimum = 320, Maximum = 3840, Increment = 160, Width = 110 };
    private readonly NumericUpDown _height = new() { Minimum = 240, Maximum = 2160, Increment = 90, Width = 110 };
    private readonly NumericUpDown _fps = new() { Minimum = 5, Maximum = 60, Width = 110 };
    private readonly ComboBox _quality = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    private readonly ComboBox _codec = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
    private readonly NumericUpDown _videoBitrate = new() { Minimum = 500, Maximum = 12000, Increment = 100, Width = 110, ThousandsSeparator = true };
    private readonly NumericUpDown _videoMaxBitrate = new() { Minimum = 800, Maximum = 20000, Increment = 100, Width = 110, ThousandsSeparator = true };
    private readonly NumericUpDown _fragmentSeconds = new() { Minimum = 5, Maximum = 60, Increment = 5, Width = 110 };
    private readonly CheckBox _audioEnabled = new() { Text = "Gravar áudio" };
    private readonly NumericUpDown _audioBitrate = new() { Minimum = 32, Maximum = 320, Increment = 16, Width = 110 };
    private readonly NumericUpDown _audioChannels = new() { Minimum = 1, Maximum = 2, Width = 110 };
    private readonly CheckBox _timestamp = new() { Text = "Data/hora na imagem" };
    private readonly CheckBox _adaptiveRecording = new() { Text = "Gravação adaptativa" };
    private readonly ComboBox _motionProfile = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 170 };
    private readonly NumericUpDown _adaptiveMinFps = new() { Minimum = 1, Maximum = 10, Width = 110 };
    private readonly NumericUpDown _adaptiveKeyframeSeconds = new() { Minimum = 2, Maximum = 30, Width = 110 };
    private readonly CheckBox _lowMemoryMode = new() { Text = "Modo PC fraco" };
    private readonly Label _recordingSummary = new() { AutoSize = true, ForeColor = UiStyle.Muted, MaximumSize = new Size(460, 0) };
    private readonly Button _advancedRecordingToggle = new() { Text = "Ajustes avançados  ▾", AutoSize = false, Height = 30, TextAlign = ContentAlignment.MiddleLeft };
    private bool _bindingSettings;


    private readonly TextBox _root = new() { Width = 330 };
    private readonly Button _rootBrowse = new() { Text = "Escolher...", AutoSize = true, Height = 28, FlatStyle = FlatStyle.System };
    private readonly ComboBox _retentionMode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210 };
    private readonly NumericUpDown _retentionDays = new() { Minimum = 1, Maximum = 3650, Width = 100 };
    private readonly NumericUpDown _maxLocalGb = new() { Minimum = 2, Maximum = 2048, Increment = 1, Width = 100 };
    private readonly NumericUpDown _minFreeGb = new() { Minimum = 1, Maximum = 2048, Width = 100 };
    private readonly NumericUpDown _protectMinutes = new() { Minimum = 15, Maximum = 360, Increment = 15, Width = 100 };
    private readonly CheckBox _backupEnabled = new() { Text = "Criar backup diário em pasta sincronizada" };
    private readonly TextBox _backupDirectory = new() { Width = 300, ReadOnly = true };
    private readonly Button _backupBrowse = new() { Text = "Escolher...", AutoSize = true, Height = 28, FlatStyle = FlatStyle.System };
    private readonly CheckBox _requireBackupBeforeDelete = new() { Text = "Não apagar um dia local antes de confirmar o backup" };
    private readonly CheckBox _cloudArchiveEnabled = new() { Text = "Arquivar continuamente em pasta sincronizada" };
    private readonly TextBox _cloudArchiveDirectory = new() { Width = 300, ReadOnly = true };
    private readonly Button _cloudArchiveBrowse = new() { Text = "Escolher...", AutoSize = true, Height = 28, FlatStyle = FlatStyle.System };
    private readonly CheckBox _removeLocalAfterArchive = new() { Text = "Liberar dias antigos do buffer somente após arquivamento confirmado" };
    private readonly NumericUpDown _cloudArchiveBufferGb = new() { Minimum = 2, Maximum = 64, Width = 80 };
    private readonly NumericUpDown _playbackCacheGb = new() { Minimum = 1, Maximum = 20, Width = 80 };
    private readonly Button _googleAccountButton = new() { Text = "Conectar Google", AutoSize = true };
    private readonly Label _googleAccountStatus = new() { AutoSize = true, ForeColor = UiStyle.Muted, MaximumSize = new Size(480, 0) };
    private CancellationTokenSource? _googleLogin;


    private readonly CheckBox _startWithWindows = new() { Text = "Iniciar com o Windows" };
    private readonly CheckBox _startMinimized = new() { Text = "Abrir minimizado na bandeja" };
    private readonly CheckBox _autoStartRecording = new() { Text = "Iniciar gravação automaticamente" };
    private readonly CheckBox _preventSleep = new() { Text = "Impedir suspensão enquanto grava (a tela pode apagar)" };
    private readonly CheckBox _batterySafety = new() { Text = "Finalizar gravação com segurança quando a bateria estiver muito baixa" };
    private readonly NumericUpDown _batteryStopPercent = new() { Minimum = 3, Maximum = 30, Width = 80 };


    public SettingsView(
        AppSettings settings,
        SettingsStore store,
        FfmpegDeviceDiscovery discovery,
        StartupRegistrationService startup,
        string executablePath,
        Func<bool> isRecording,
        StorageRootMigrationService? rootMigration = null,
        string? runtimeStorageRootOverride = null,
        string? runtimeArchiveRootOverride = null)
    {
        _settings = settings;
        _store = store;
        _discovery = discovery;
        _startup = startup;
        _executablePath = executablePath;
        _isRecording = isRecording;
        _rootMigration = rootMigration;
        _runtimeStorageRootOverride = runtimeStorageRootOverride;
        _runtimeArchiveRootOverride = runtimeArchiveRootOverride;


        Dock = DockStyle.Fill;
        Font = new Font("Segoe UI", 9F);
        BackColor = UiStyle.Surface;
        UiStyle.StyleButton(_refreshDevices);
        UiStyle.StyleButton(_rootBrowse);
        UiStyle.StyleButton(_backupBrowse);
        UiStyle.StyleButton(_cloudArchiveBrowse);
        UiStyle.StyleButton(_advancedRecordingToggle, quiet: true);

        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(10, 4) };
        tabs.TabPages.Add(BuildDevicesTab());
        tabs.TabPages.Add(BuildRecordingTab());
        tabs.TabPages.Add(BuildStorageTab());
        tabs.TabPages.Add(BuildApplicationTab());
        tabs.Selected += (_, _) => RefreshGoogleAccount();
        Disposed += (_, _) => _googleLogin?.Cancel();


        var save = new Button { Text = "Salvar", Width = 92, Height = 28 };
        var reload = new Button { Text = "Descartar", Width = 92, Height = 28 };
        UiStyle.StyleButton(save, primary: true);
        UiStyle.StyleButton(reload, quiet: true);
        save.Click += async (_, _) => await SaveAsync();
        reload.Click += (_, _) => BindCurrentSettings();


        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 38,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(5)
        };
        footer.Controls.Add(save);
        footer.Controls.Add(reload);


        var title = new Label
        {
            Text = "Configurações", Dock = DockStyle.Top, Height = 53,
            Padding = new Padding(12, 0, 0, 0), TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI Semibold", 19F)
        };
        Controls.Add(tabs);
        Controls.Add(footer);
        Controls.Add(title);
        UiStyle.ApplyWorkspaceTheme(this);
        UiStyle.StyleWorkspaceTabs(tabs);


        BindCurrentSettings();
        Load += async (_, _) => await RefreshDevicesAsync(showErrors: false);
    }


    private TabPage BuildDevicesTab()
    {
        var tab = new TabPage("Dispositivos");
        var table = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Padding = new Padding(6) };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));


        table.Controls.Add(new Label { Text = "Câmeras — ordem de prioridade", AutoSize = true, Font = new Font(this.Font, FontStyle.Bold) }, 0, 0);
        table.Controls.Add(new Label { Text = "Microfones — ordem de prioridade", AutoSize = true, Font = new Font(this.Font, FontStyle.Bold) }, 1, 0);
        table.Controls.Add(_cameras, 0, 1);
        table.Controls.Add(_microphones, 1, 1);


        var camButtons = BuildReorderPanel(_cameras);
        var micButtons = BuildReorderPanel(_microphones);
        table.Controls.Add(camButtons, 0, 2);
        table.Controls.Add(micButtons, 1, 2);


        _refreshDevices.Click += async (_, _) => await RefreshDevicesAsync(showErrors: true);
        var footer = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 34, ColumnCount = 2 };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _deviceStatus.Dock = DockStyle.Fill;
        footer.Controls.Add(_deviceStatus, 0, 0);
        footer.Controls.Add(_refreshDevices, 1, 0);


        var outer = new Panel { Dock = DockStyle.Fill };
        outer.Controls.Add(table);
        outer.Controls.Add(footer);
        tab.Controls.Add(outer);
        return tab;
    }


    private static FlowLayoutPanel BuildReorderPanel(CheckedListBox list)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var up = new Button { Text = "↑ Prioridade", AutoSize = true, Height = 28 };
        var down = new Button { Text = "↓ Prioridade", AutoSize = true, Height = 28 };
        UiStyle.StyleButton(up, quiet: true);
        UiStyle.StyleButton(down, quiet: true);
        up.Click += (_, _) => MoveSelected(list, -1);
        down.Click += (_, _) => MoveSelected(list, 1);
        panel.Controls.Add(up);
        panel.Controls.Add(down);
        return panel;
    }


    private TabPage BuildRecordingTab()
    {
        var tab = new TabPage("Gravação") { BackColor = UiStyle.Surface };
        _quality.Items.AddRange(["Econômica", "Equilibrada", "Alta", "CFTV / Vigilância", "Personalizada"]);
        _codec.Items.AddRange(["hevc", "h264"]);
        _motionProfile.Items.AddRange(["Mais fluida", "Equilibrada", "Mais econômica"]);

        _quality.SelectedIndexChanged += (_, _) =>
        {
            if (!_bindingSettings) ApplyQualityPreset();
            UpdateRecordingSummary();
        };
        _adaptiveRecording.CheckedChanged += (_, _) => { UpdateAdaptiveControls(); UpdateRecordingSummary(); };
        _motionProfile.SelectedIndexChanged += (_, _) => UpdateRecordingSummary();
        _lowMemoryMode.CheckedChanged += (_, _) => UpdateRecordingSummary();
        _fps.ValueChanged += (_, _) => UpdateRecordingSummary();
        _width.ValueChanged += (_, _) => UpdateRecordingSummary();
        _height.ValueChanged += (_, _) => UpdateRecordingSummary();
        _videoBitrate.ValueChanged += (_, _) => UpdateRecordingSummary();
        _videoMaxBitrate.ValueChanged += (_, _) => UpdateRecordingSummary();

        var basic = NewRecordingGrid();
        AddSetting(basic, "Perfil", _quality);
        AddSetting(basic, "Adaptativo", _adaptiveRecording);
        AddSetting(basic, "Movimento", _motionProfile);
        AddSetting(basic, "Desempenho", _lowMemoryMode);

        var summaryBox = new Panel
        {
            Dock = DockStyle.Top,
            Height = 48,
            BackColor = UiStyle.Background,
            Padding = new Padding(10, 7, 10, 7),
            Margin = new Padding(6, 4, 6, 6)
        };
        _recordingSummary.Dock = DockStyle.Fill;
        summaryBox.Controls.Add(_recordingSummary);

        var advanced = NewRecordingGrid();
        AddSetting(advanced, "Resolução", BuildInline(_width, new Label { Text = "×", AutoSize = true, Padding = new Padding(4, 6, 4, 0) }, _height));
        AddSetting(advanced, "FPS máximo", _fps);
        AddSetting(advanced, "FPS mínimo parado", _adaptiveMinFps);
        AddSetting(advanced, "Keyframe máximo (s)", _adaptiveKeyframeSeconds);
        AddSetting(advanced, "Codec preferencial", _codec);
        AddSetting(advanced, "Vídeo alvo / máximo", BuildInline(_videoBitrate, new Label { Text = "/", AutoSize = true, Padding = new Padding(4, 6, 4, 0) }, _videoMaxBitrate, new Label { Text = "kbps", AutoSize = true, Padding = new Padding(4, 6, 0, 0) }));
        AddSetting(advanced, "Fragmento (s)", _fragmentSeconds);
        AddSetting(advanced, "Áudio", _audioEnabled);
        AddSetting(advanced, "Áudio bitrate / canais", BuildInline(_audioBitrate, new Label { Text = "kbps /", AutoSize = true, Padding = new Padding(4, 6, 4, 0) }, _audioChannels));
        AddSetting(advanced, "Sobreposição", _timestamp);
        advanced.Visible = false;

        _advancedRecordingToggle.Dock = DockStyle.Top;
        _advancedRecordingToggle.Margin = new Padding(6, 2, 6, 2);
        _advancedRecordingToggle.Padding = new Padding(8, 0, 4, 0);
        _advancedRecordingToggle.FlatAppearance.BorderSize = 0;
        _advancedRecordingToggle.BackColor = UiStyle.Surface;
        _advancedRecordingToggle.ForeColor = UiStyle.Accent;

        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            RowCount = 4,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(4, 2, 4, 8),
            Margin = new Padding(0),
            BackColor = UiStyle.Surface
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.Controls.Add(summaryBox, 0, 0);
        content.Controls.Add(basic, 0, 1);
        content.Controls.Add(_advancedRecordingToggle, 0, 2);
        content.Controls.Add(advanced, 0, 3);

        var scroll = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = UiStyle.Surface,
            Padding = new Padding(0),
            Margin = new Padding(0)
        };
        scroll.Controls.Add(content);

        _advancedRecordingToggle.Click += (_, _) =>
        {
            advanced.Visible = !advanced.Visible;
            _advancedRecordingToggle.Text = advanced.Visible
                ? "Ajustes avançados  ▴"
                : "Ajustes avançados  ▾";
        };

        tab.Controls.Add(scroll);
        return tab;
    }


    private static TableLayoutPanel NewRecordingGrid()
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(10, 4, 10, 4),
            Margin = new Padding(0),
            BackColor = UiStyle.Surface,
            GrowStyle = TableLayoutPanelGrowStyle.AddRows
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150F));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        return grid;
    }


    private static FlowLayoutPanel BuildInline(params Control[] controls)
    {
        var panel = new FlowLayoutPanel
        {
            AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0)
        };
        panel.Controls.AddRange(controls);
        return panel;
    }

    private void UpdateRecordingSummary()
    {
        var profile = _quality.SelectedItem?.ToString() ?? "Personalizada";
        var adaptive = _adaptiveRecording.Checked ? $"adaptativo • {_motionProfile.SelectedItem ?? "Equilibrada"}" : "FPS fixo";
        var memory = _lowMemoryMode.Checked ? "PC fraco" : "normal";
        _recordingSummary.Text = $"{profile}  •  {_width.Value:0}×{_height.Value:0}  •  até {_fps.Value:0} FPS  •  {_videoBitrate.Value:0}–{_videoMaxBitrate.Value:0} kbps  •  {adaptive}  •  {memory}";
    }


    private void ApplyQualityPreset()
    {
        switch (_quality.SelectedIndex)
        {
            case 0: // Econômica
                _width.Value = 1280;
                _height.Value = 720;
                _fps.Value = 15;
                _videoBitrate.Value = 1000;
                _videoMaxBitrate.Value = 1600;
                _audioBitrate.Value = 48;
                break;
            case 1: // Equilibrada
                _width.Value = 1920;
                _height.Value = 1080;
                _fps.Value = 20;
                _videoBitrate.Value = 1800;
                _videoMaxBitrate.Value = 2800;
                _audioBitrate.Value = 64;
                break;
            case 2: // Alta
                _width.Value = 1920;
                _height.Value = 1080;
                _fps.Value = 25;
                _videoBitrate.Value = 3000;
                _videoMaxBitrate.Value = 4500;
                _audioBitrate.Value = 96;
                break;
            case 3: // CFTV / Vigilância
                // Perfil voltado a gravação contínua em armazenamento pequeno:
                // 720p com teto de 20 FPS; o modo adaptativo reduz quadros redundantes
                // em cenas estáticas sem limitar a fluidez quando há movimento real.
                _width.Value = 1280;
                _height.Value = 720;
                _fps.Value = 20;
                _videoBitrate.Value = 500;
                _videoMaxBitrate.Value = 800;
                _audioBitrate.Value = 32;
                _audioChannels.Value = 1;
                _codec.SelectedItem = "hevc";
                _adaptiveRecording.Checked = true;
                // Calibração 29/09: a configuração Econômica ficou em ~5–8 FPS úteis
                // mesmo com movimento humano normal. O CFTV passa a usar Equilibrada,
                // mantendo economia estática sem deixar o movimento visualmente pobre.
                _motionProfile.SelectedIndex = 1; // Equilibrada
                _adaptiveMinFps.Value = 2;
                _adaptiveKeyframeSeconds.Value = Math.Min(10, (int)_fragmentSeconds.Value);
                _lowMemoryMode.Checked = true;
                _audioEnabled.Checked = true;
                _timestamp.Checked = true;
                break;
        }
    }


    private void UpdateAdaptiveControls()
    {
        var enabled = _adaptiveRecording.Checked;
        _motionProfile.Enabled = enabled;
        _adaptiveMinFps.Enabled = enabled;
        _adaptiveKeyframeSeconds.Enabled = enabled;
        // O bitrate alvo continua relevante no modo adaptativo: ele funciona como
        // orçamento médio enquanto o limite máximo protege o armazenamento.
        _videoBitrate.Enabled = true;
    }


    private static string MotionProfileKey(int selectedIndex) => selectedIndex switch
    {
        0 => "conservative",
        2 => "economy",
        _ => "balanced"
    };


    private static string QualityKey(int selectedIndex) => selectedIndex switch
    {
        0 => "economy",
        1 => "balanced",
        2 => "high",
        3 => "surveillance",
        _ => "custom"
    };


    private TabPage BuildStorageTab()
    {
        var tab = new TabPage("Armazenamento");
        _retentionMode.Items.Clear();
        _retentionMode.Items.AddRange(["Por espaço (recomendado)", "Por dias"]);
        _retentionMode.SelectedIndexChanged += (_, _) => UpdateRetentionModeControls();
        _backupEnabled.CheckedChanged += (_, _) => UpdateBackupControls();
        _backupBrowse.Click += (_, _) => BrowseBackupDirectory();
        _cloudArchiveEnabled.CheckedChanged += (_, _) => UpdateCloudArchiveControls();
        _removeLocalAfterArchive.CheckedChanged += (_, _) => UpdateCloudArchiveControls();
        _cloudArchiveBrowse.Click += (_, _) => BrowseCloudArchiveDirectory();
        _rootBrowse.Click += (_, _) => BrowseRoot();
        _rootBrowse.Enabled = _rootMigration is not null && string.IsNullOrWhiteSpace(_runtimeStorageRootOverride);


        var rootPanel = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false
        };
        var rootPicker = BuildResponsivePathPicker(_root, _rootBrowse);
        rootPanel.Controls.Add(rootPicker);
        rootPanel.Controls.Add(new Label
        {
            Text = "Cole o caminho da pasta base ou use Escolher. As gravações ficam na subpasta Gravacoes. " +
                   "Se você já moveu manualmente a árvore Gravacoes para o novo destino e a origem estiver vazia, " +
                   "o CameraGuard pode adotar essa árvore no próximo início sem recopiá-la. Caso contrário, faz migração verificada.",
            AutoSize = true,
            MaximumSize = new Size(520, 0),
            ForeColor = Color.FromArgb(90, 90, 90)
        });
        if (!string.IsNullOrWhiteSpace(_runtimeStorageRootOverride))
        {
            rootPanel.Controls.Add(new Label
            {
                Text = "MODO DE TESTE: o FFmpeg grava primeiro em um buffer local. " +
                       "Os fragments fechados são enviados continuamente ao Google Drive do projeto sem alterar a pasta definitiva do usuário.",
                AutoSize = true,
                MaximumSize = new Size(520, 0),
                ForeColor = UiStyle.Warning
            });
        }


        var backupPathPanel = BuildResponsivePathPicker(_backupDirectory, _backupBrowse);
        var cloudPathPanel = BuildResponsivePathPicker(_cloudArchiveDirectory, _cloudArchiveBrowse);


        var grid = NewSettingsGrid();
        var googleAccount = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        UiStyle.StyleButton(_googleAccountButton);
        _googleAccountButton.Click += async (_, _) => await ChangeGoogleAccountAsync();
        googleAccount.Controls.Add(_googleAccountButton);
        googleAccount.Controls.Add(_googleAccountStatus);
        AddSetting(grid, "Google Drive · recortes", googleAccount);
        RefreshGoogleAccount();

        AddSetting(grid, "Pasta base do CameraGuard", rootPanel);
        AddSetting(grid, "Modo de retenção", _retentionMode);
        AddSetting(grid, "Limite local geral (GB)", _maxLocalGb);
        AddSetting(grid, "Retenção (dias)", _retentionDays);
        AddSetting(grid, "Reserva mínima livre (GB)", _minFreeGb);
        AddSetting(grid, "Proteger última aula (min)", _protectMinutes);
        AddSetting(grid, "Arquivo na nuvem", _cloudArchiveEnabled);
        AddSetting(grid, "Pasta do arquivo", cloudPathPanel);
        AddSetting(grid, "Após arquivar", _removeLocalAfterArchive);
        AddSetting(grid, "Buffer local com nuvem (GB)", _cloudArchiveBufferGb);
        AddSetting(grid, "Cache de reprodução (GB)", _playbackCacheGb);
        AddSetting(grid, "Backup ZIP diário", _backupEnabled);
        AddSetting(grid, "Pasta de backup", backupPathPanel);
        AddSetting(grid, "Segurança do backup", _requireBackupBeforeDelete);
        AddSetting(grid, "", new Label
        {
            Text = "Arquivo na nuvem: o FFmpeg grava no buffer local e cada arquivo fechado é copiado e verificado na pasta sincronizada. " +
                   "O dia em andamento continua local por segurança; o buffer padrão de 4 GB mantém folga para uma jornada de aulas e dias antigos só são liberados pelo catálogo depois da confirmação. " +
                   "Ao assistir um dia que está somente no Google Drive em modo streaming, o Windows hidrata apenas os arquivos necessários e o CameraGuard usa cache local limitado. " +
                   "O backup ZIP diário continua disponível como cópia adicional opcional.",
            AutoSize = true,
            MaximumSize = new Size(520, 0),
            ForeColor = Color.FromArgb(90, 90, 90)
        });
        tab.Controls.Add(grid);
        return tab;
    }


    private void RefreshGoogleAccount()
    {
        if (_googleLogin is not null || IsDisposed || Disposing) return;

        try
        {
            using var drive = new GoogleDriveDirectArchive(string.Empty, _ => { });
            var canConnect = GoogleDriveDirectArchive.ClientConfigured;
            _googleAccountButton.Enabled = drive.Authorized || canConnect;
            _googleAccountButton.Text = drive.Authorized ? "Desconectar Google" : "Conectar Google";
            _googleAccountStatus.Text = drive.Authorized
                ? "Autorização salva para enviar recortes."
                : canConnect
                    ? "Escolha a conta no navegador para autorizar o envio de recortes."
                    : "O login Google não está disponível nesta instalação do CameraGuard.";
        }
        catch (Exception)
        {
            _googleAccountButton.Enabled = false;
            _googleAccountStatus.Text = "O CameraGuard não conseguiu carregar a configuração da conta Google.";
        }
    }

    private async Task ChangeGoogleAccountAsync()
    {
        if (_googleLogin is not null)
        {
            _googleLogin.Cancel();
            return;
        }

        string? feedback = null;
        try
        {
            using var drive = new GoogleDriveDirectArchive(string.Empty, _ => { });
            if (drive.Authorized)
            {
                drive.Disconnect();
            }
            else
            {
                using var login = new CancellationTokenSource();
                _googleLogin = login;
                _googleAccountButton.Text = "Cancelar login";
                _googleAccountStatus.Text = "Conclua a autorização na janela do Google.";
                try { await drive.ConnectAsync(login.Token); }
                catch (OperationCanceledException) when (login.IsCancellationRequested) { feedback = "Login cancelado."; }
                finally { _googleLogin = null; }
            }
        }
        catch (Exception ex)
        {
            feedback = "Não foi possível atualizar a conexão com o Google. " + ex.Message;
        }

        RefreshGoogleAccount();
        if (feedback is not null && !IsDisposed && !Disposing)
            _googleAccountStatus.Text = feedback;
    }


    private void UpdateRetentionModeControls()
    {
        var byDays = _retentionMode.SelectedIndex == 1;
        _retentionDays.Enabled = byDays;
        _maxLocalGb.Enabled = !byDays;
    }


    private void UpdateBackupControls()
    {
        _backupDirectory.Enabled = _backupEnabled.Checked;
        _backupBrowse.Enabled = _backupEnabled.Checked;
        _requireBackupBeforeDelete.Enabled = _backupEnabled.Checked;
    }


    private void UpdateCloudArchiveControls()
    {
        var forced = !string.IsNullOrWhiteSpace(_runtimeArchiveRootOverride);
        var enabled = forced || _cloudArchiveEnabled.Checked;
        _cloudArchiveEnabled.Enabled = !forced;
        _cloudArchiveDirectory.Enabled = enabled;
        _cloudArchiveBrowse.Enabled = enabled && !forced;
        _removeLocalAfterArchive.Enabled = enabled;
        _cloudArchiveBufferGb.Enabled = enabled && _removeLocalAfterArchive.Checked;
        _playbackCacheGb.Enabled = enabled;
    }


    private void BrowseCloudArchiveDirectory()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Escolha uma pasta sincronizada pelo Google Drive Desktop. O CameraGuard manterá a captura no buffer local e arquivará os arquivos fechados aqui.",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(_cloudArchiveDirectory.Text) ? _cloudArchiveDirectory.Text : string.Empty,
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) _cloudArchiveDirectory.Text = dialog.SelectedPath;
    }


    private void BrowseBackupDirectory()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Escolha a pasta de backup. Pode ser uma pasta sincronizada pelo Google Drive Desktop.",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(_backupDirectory.Text) ? _backupDirectory.Text : string.Empty,
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) _backupDirectory.Text = dialog.SelectedPath;
    }


    private TabPage BuildApplicationTab()
    {
        var tab = new TabPage("Aplicativo");
        var panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(10),
            AutoScroll = true
        };
        panel.Controls.Add(_startWithWindows);
        panel.Controls.Add(_startMinimized);
        panel.Controls.Add(_autoStartRecording);
        panel.Controls.Add(_preventSleep);
        panel.Controls.Add(_batterySafety);
        var batteryPanel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        batteryPanel.Controls.Add(new Label { Text = "Parar gravação em:", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        batteryPanel.Controls.Add(_batteryStopPercent);
        batteryPanel.Controls.Add(new Label { Text = "% (somente quando estiver usando bateria)", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        panel.Controls.Add(batteryPanel);
        panel.Controls.Add(new Label
        {
            Text = "O CameraGuard nunca mantém a tela ligada à força. Durante a gravação, apenas impede a suspensão do sistema.",
            AutoSize = true,
            MaximumSize = new Size(620, 0),
            Padding = new Padding(0, 18, 0, 0)
        });
        tab.Controls.Add(panel);
        return tab;
    }


    private static TableLayoutPanel BuildResponsivePathPicker(TextBox pathBox, Button browseButton)
    {
        pathBox.Dock = DockStyle.Fill;
        pathBox.Margin = new Padding(0, 2, 8, 2);
        browseButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        browseButton.Margin = new Padding(0, 0, 0, 0);

        var picker = new TableLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Top,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        picker.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        picker.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        picker.Controls.Add(pathBox, 0, 0);
        picker.Controls.Add(browseButton, 1, 0);
        return picker;
    }


    private static TableLayoutPanel NewSettingsGrid()
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true, Padding = new Padding(7) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 36));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 64));
        return grid;
    }


    private static void AddSetting(TableLayoutPanel grid, string label, Control control)
    {
        var row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var l = new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = UiStyle.Text, Padding = new Padding(0, 3, 0, 3) };
        control.Anchor = AnchorStyles.Left;
        grid.Controls.Add(l, 0, row);
        grid.Controls.Add(control, 1, row);
    }


    private void BindCurrentSettings()
    {
        _bindingSettings = true;
        try
        {
            _width.Value = Clamp(_settings.Recording.Width, _width);
            _height.Value = Clamp(_settings.Recording.Height, _height);
            _fps.Value = Clamp(_settings.Recording.Fps, _fps);
            _quality.SelectedIndex = _settings.Recording.QualityPreset.ToLowerInvariant() switch
            {
                "economy" => 0,
                "balanced" => 1,
                "high" => 2,
                "surveillance" => 3,
                _ => 4
            };
            _codec.SelectedItem = _settings.Recording.PreferredCodec.Equals("h264", StringComparison.OrdinalIgnoreCase) ? "h264" : "hevc";
            _videoBitrate.Value = Clamp(_settings.Recording.VideoBitrateKbps, _videoBitrate);
            _videoMaxBitrate.Value = Clamp(Math.Max(_settings.Recording.VideoMaxBitrateKbps, _settings.Recording.VideoBitrateKbps), _videoMaxBitrate);
            _fragmentSeconds.Value = Clamp(_settings.Recording.FragmentSeconds, _fragmentSeconds);
            _audioEnabled.Checked = _settings.Recording.AudioEnabled;
            _audioBitrate.Value = Clamp(_settings.Recording.AudioBitrateKbps, _audioBitrate);
            _audioChannels.Value = Clamp(_settings.Recording.AudioChannels, _audioChannels);
            _timestamp.Checked = _settings.Recording.TimestampOverlay;
            _adaptiveRecording.Checked = _settings.Recording.AdaptiveRecordingEnabled;
            _adaptiveMinFps.Value = Clamp(_settings.Recording.AdaptiveMinFps, _adaptiveMinFps);
            _adaptiveKeyframeSeconds.Value = Clamp(_settings.Recording.AdaptiveKeyframeSeconds, _adaptiveKeyframeSeconds);
            _motionProfile.SelectedIndex = _settings.Recording.AdaptiveMotionProfile.ToLowerInvariant() switch
            {
                "conservative" => 0,
                "economy" => 2,
                _ => 1
            };
            _lowMemoryMode.Checked = _settings.Recording.LowMemoryMode;
            UpdateAdaptiveControls();
            UpdateRecordingSummary();
        _root.Text = _runtimeStorageRootOverride ?? _settings.Storage.RootDirectory;
        _root.ReadOnly = !string.IsNullOrWhiteSpace(_runtimeStorageRootOverride);
        _retentionMode.SelectedIndex = string.Equals(_settings.Storage.RetentionMode, "days", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        _retentionDays.Value = Clamp(_settings.Storage.RetentionDays, _retentionDays);
        _maxLocalGb.Value = Clamp(_settings.Storage.MaxLocalStorageGB, _maxLocalGb);
        _minFreeGb.Value = Clamp(_settings.Storage.MinimumFreeSpaceGB, _minFreeGb);
        _protectMinutes.Value = Clamp(_settings.Storage.ProtectLastClassMinutes, _protectMinutes);
        _backupEnabled.Checked = _settings.Storage.BackupEnabled;
        _backupDirectory.Text = _settings.Storage.BackupDirectory;
        _requireBackupBeforeDelete.Checked = _settings.Storage.RequireBackupBeforeDelete;
        _cloudArchiveEnabled.Checked = !string.IsNullOrWhiteSpace(_runtimeArchiveRootOverride) || _settings.Storage.CloudArchiveEnabled;
        _cloudArchiveDirectory.Text = _runtimeArchiveRootOverride ?? _settings.Storage.CloudArchiveDirectory;
        _removeLocalAfterArchive.Checked = _settings.Storage.RemoveLocalAfterArchive;
        _cloudArchiveBufferGb.Value = Clamp(_settings.Storage.CloudArchiveBufferGB <= 0 ? 4 : _settings.Storage.CloudArchiveBufferGB, _cloudArchiveBufferGb);
        _playbackCacheGb.Value = Clamp(_settings.Storage.PlaybackCacheGB <= 0 ? 2 : _settings.Storage.PlaybackCacheGB, _playbackCacheGb);
        UpdateRetentionModeControls();
        UpdateBackupControls();
        UpdateCloudArchiveControls();
        _startWithWindows.Checked = _settings.Application.StartWithWindows;
        _startWithWindows.Enabled = string.IsNullOrWhiteSpace(_runtimeStorageRootOverride);
        _startMinimized.Checked = _settings.Application.StartMinimized;
        _autoStartRecording.Checked = _settings.Application.AutoStartRecording;
        _autoStartRecording.Enabled = string.IsNullOrWhiteSpace(_runtimeStorageRootOverride);
        _preventSleep.Checked = _settings.Application.PreventSleepWhileRecording;
        _batterySafety.Checked = _settings.Application.BatterySafetyEnabled;
        _batteryStopPercent.Value = Clamp(_settings.Application.BatteryStopPercent, _batteryStopPercent);
            LoadSavedPlaceholders(_cameras, _settings.Devices.Cameras);
            LoadSavedPlaceholders(_microphones, _settings.Devices.Microphones);
        }
        finally
        {
            _bindingSettings = false;
        }
    }


    private static decimal Clamp(int value, NumericUpDown control)
        => Math.Min(control.Maximum, Math.Max(control.Minimum, value));


    private static void LoadSavedPlaceholders(CheckedListBox list, IEnumerable<DevicePreference> preferences)
    {
        list.Items.Clear();
        foreach (var pref in preferences.OrderBy(x => x.Priority))
            list.Items.Add(new DeviceEntry(pref.Id, pref.Name, false), pref.Enabled);
    }


    public async Task RefreshDevicesAsync(bool showErrors = true)
    {
        _refreshDevices.Enabled = false;
        try
        {
            _deviceStatus.Text = "Procurando câmeras e microfones...";
            var devices = await _discovery.DiscoverAsync();
            var cameras = devices.Where(x => x.Kind == CaptureDeviceKind.Camera).ToArray();
            var microphones = devices.Where(x => x.Kind == CaptureDeviceKind.Microphone).ToArray();
            MergeDeviceList(_cameras, _settings.Devices.Cameras, cameras);
            MergeDeviceList(_microphones, _settings.Devices.Microphones, microphones);
            _deviceStatus.Text = $"Detectados: {cameras.Length} câmera(s) e {microphones.Length} microfone(s).";
        }
        catch (Exception ex)
        {
            if (showErrors)
                MessageBox.Show($"Não foi possível atualizar os dispositivos:\n{ex.Message}", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _refreshDevices.Enabled = true; }
    }


    private static void MergeDeviceList(CheckedListBox list, IReadOnlyList<DevicePreference> saved, IEnumerable<CaptureDevice> discovered)
    {
        var discoveredArray = discovered.ToArray();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nameCounts = discoveredArray
            .GroupBy(x => x.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var displayOrdinals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in discoveredArray.GroupBy(x => x.FriendlyName, StringComparer.OrdinalIgnoreCase))
        {
            var ordinal = 1;
            foreach (var device in group) displayOrdinals[device.Id] = ordinal++;
        }
        list.Items.Clear();


        DeviceEntry FromDevice(CaptureDevice device)
        {
            var duplicated = nameCounts.TryGetValue(device.FriendlyName, out var count) && count > 1;
            var display = duplicated
                ? $"{device.FriendlyName} — dispositivo {displayOrdinals[device.Id]}"
                : device.FriendlyName;
            return new DeviceEntry(device.Id, device.FriendlyName, true, display);
        }


        foreach (var pref in saved.OrderBy(x => x.Priority))
        {
            var match = discoveredArray.FirstOrDefault(x => x.Id.Equals(pref.Id, StringComparison.OrdinalIgnoreCase));
            if (match is null && !pref.Id.Contains("|dup=", StringComparison.OrdinalIgnoreCase))
            {
                var byName = discoveredArray.Where(x => x.FriendlyName.Equals(pref.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (byName.Length == 1) match = byName[0];
            }


            var entry = match is null
                ? new DeviceEntry(pref.Id, pref.Name, false)
                : FromDevice(match);
            list.Items.Add(entry, pref.Enabled);
            used.Add(entry.Id);
        }


        foreach (var device in discoveredArray.Where(x => !used.Contains(x.Id)))
            list.Items.Add(FromDevice(device), true);
    }


    private static void MoveSelected(CheckedListBox list, int delta)
    {
        var index = list.SelectedIndex;
        if (index < 0) return;
        var target = index + delta;
        if (target < 0 || target >= list.Items.Count) return;
        var item = list.Items[index];
        var isChecked = list.GetItemChecked(index);
        list.Items.RemoveAt(index);
        list.Items.Insert(target, item);
        list.SetItemChecked(target, isChecked);
        list.SelectedIndex = target;
    }


    private void BrowseRoot()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Escolha a pasta BASE do CameraGuard. As gravações serão armazenadas dentro dela, na subpasta Gravacoes.",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(_root.Text) ? _root.Text : string.Empty,
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) _root.Text = dialog.SelectedPath;
    }


    private async Task SaveAsync()
    {
        if (_isRecording())
        {
            MessageBox.Show("Pare a gravação antes de alterar as configurações.", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }


        var currentRoot = _runtimeStorageRootOverride ?? _settings.Storage.RootDirectory;
        var requestedRoot = _runtimeStorageRootOverride ?? _root.Text.Trim();
        if (string.IsNullOrWhiteSpace(currentRoot) || string.IsNullOrWhiteSpace(requestedRoot))
        {
            MessageBox.Show("A pasta base do CameraGuard não está configurada.", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }


        string currentRootFull;
        string requestedRootFull;
        try
        {
            currentRootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentRoot));
            requestedRootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(requestedRoot));
        }
        catch (Exception ex)
        {
            MessageBox.Show($"A pasta base é inválida:\n{ex.Message}", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }


        var rootChanged = !string.Equals(currentRootFull, requestedRootFull, StringComparison.OrdinalIgnoreCase);
        if (rootChanged && _rootMigration is null)
        {
            MessageBox.Show("A migração da pasta base não está disponível nesta interface.", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }


        try
        {
            Directory.CreateDirectory(requestedRootFull);
            var probe = Path.Combine(requestedRootFull, $".cameraguard-settings-write-test-{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"A pasta base não está gravável:\n{ex.Message}", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }


        if (_cloudArchiveEnabled.Checked || !string.IsNullOrWhiteSpace(_runtimeArchiveRootOverride))
        {
            if (string.IsNullOrWhiteSpace(_cloudArchiveDirectory.Text))
            {
                MessageBox.Show("Escolha a pasta do arquivo em nuvem.", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            try
            {
                var archiveFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_cloudArchiveDirectory.Text));
                if (archiveFull.Equals(requestedRootFull, StringComparison.OrdinalIgnoreCase) ||
                    archiveFull.StartsWith(requestedRootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    requestedRootFull.StartsWith(archiveFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show("A pasta do arquivo em nuvem deve ser separada do buffer local.", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                Directory.CreateDirectory(archiveFull);
                var probe = Path.Combine(archiveFull, $".cameraguard-cloud-write-test-{Guid.NewGuid():N}.tmp");
                await File.WriteAllTextAsync(probe, "ok");
                File.Delete(probe);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"A pasta do arquivo em nuvem não está gravável:\n{ex.Message}", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }


        if (_backupEnabled.Checked)
        {
            if (string.IsNullOrWhiteSpace(_backupDirectory.Text))
            {
                MessageBox.Show("Escolha a pasta de backup ou desative o backup.", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }


            try
            {
                var backupFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_backupDirectory.Text));
                var recordingsRoots = new[] { currentRootFull, requestedRootFull }
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(x => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(x, "Gravacoes"))));
                if (recordingsRoots.Any(recordingsFull =>
                        backupFull.Equals(recordingsFull, StringComparison.OrdinalIgnoreCase) ||
                        backupFull.StartsWith(recordingsFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                {
                    MessageBox.Show("A pasta de backup não pode ficar dentro da pasta Gravacoes atual nem da nova.", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }


                Directory.CreateDirectory(backupFull);
                var probe = Path.Combine(backupFull, $".cameraguard-backup-write-test-{Guid.NewGuid():N}.tmp");
                await File.WriteAllTextAsync(probe, "ok");
                File.Delete(probe);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"A pasta de backup não está gravável:\n{ex.Message}", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }


        _settings.Recording.Width = (int)_width.Value;
        _settings.Recording.Height = (int)_height.Value;
        _settings.Recording.Fps = (int)_fps.Value;
        _settings.Recording.QualityPreset = QualityKey(_quality.SelectedIndex);
        _settings.Recording.PreferredCodec = _codec.SelectedItem?.ToString() ?? "hevc";
        _settings.Recording.VideoBitrateKbps = (int)_videoBitrate.Value;
        _settings.Recording.VideoMaxBitrateKbps = Math.Max((int)_videoMaxBitrate.Value, (int)_videoBitrate.Value);
        _settings.Recording.FragmentSeconds = (int)_fragmentSeconds.Value;
        _settings.Recording.AudioEnabled = _audioEnabled.Checked;
        _settings.Recording.AudioBitrateKbps = (int)_audioBitrate.Value;
        _settings.Recording.AudioChannels = (int)_audioChannels.Value;
        _settings.Recording.TimestampOverlay = _timestamp.Checked;
        _settings.Recording.AdaptiveRecordingEnabled = _adaptiveRecording.Checked;
        _settings.Recording.AdaptiveMinFps = Math.Min((int)_fps.Value, (int)_adaptiveMinFps.Value);
        _settings.Recording.AdaptiveMotionProfile = MotionProfileKey(_motionProfile.SelectedIndex);
        _settings.Recording.AdaptiveKeyframeSeconds = Math.Min((int)_fragmentSeconds.Value, (int)_adaptiveKeyframeSeconds.Value);
        _settings.Recording.LowMemoryMode = _lowMemoryMode.Checked;
        _settings.Devices.Cameras = BuildPreferences(_cameras);
        _settings.Devices.Microphones = BuildPreferences(_microphones);
        _settings.Storage.RetentionMode = _retentionMode.SelectedIndex == 1 ? "days" : "space";
        _settings.Storage.RetentionDays = (int)_retentionDays.Value;
        _settings.Storage.MaxLocalStorageGB = (int)_maxLocalGb.Value;
        _settings.Storage.MinimumFreeSpaceGB = (int)_minFreeGb.Value;
        _settings.Storage.ProtectLastClassMinutes = (int)_protectMinutes.Value;
        _settings.Storage.BackupEnabled = _backupEnabled.Checked;
        _settings.Storage.BackupDirectory = _backupDirectory.Text.Trim();
        _settings.Storage.RequireBackupBeforeDelete = _requireBackupBeforeDelete.Checked;
        if (string.IsNullOrWhiteSpace(_runtimeArchiveRootOverride))
        {
            _settings.Storage.CloudArchiveEnabled = _cloudArchiveEnabled.Checked;
            _settings.Storage.CloudArchiveDirectory = _cloudArchiveDirectory.Text.Trim();
        }
        _settings.Storage.RemoveLocalAfterArchive = _removeLocalAfterArchive.Checked;
        _settings.Storage.CloudArchiveBufferGB = (int)_cloudArchiveBufferGb.Value;
        _settings.Storage.PlaybackCacheGB = (int)_playbackCacheGb.Value;
        if (string.IsNullOrWhiteSpace(_runtimeStorageRootOverride))
        {
            _settings.Application.StartWithWindows = _startWithWindows.Checked;
            _settings.Application.AutoStartRecording = _autoStartRecording.Checked;
        }
        _settings.Application.StartMinimized = _startMinimized.Checked;
        _settings.Application.PreventSleepWhileRecording = _preventSleep.Checked;
        _settings.Application.BatterySafetyEnabled = _batterySafety.Checked;
        _settings.Application.BatteryStopPercent = (int)_batteryStopPercent.Value;


        try
        {
            // A raiz ativa só muda durante o próximo startup, após cópia/verificação/commit.
            // Assim todos os serviços desta execução continuam usando a mesma StorageLayout.
            await _store.SaveAsync(_settings);
            if (rootChanged && string.IsNullOrWhiteSpace(_runtimeStorageRootOverride))
                await _rootMigration!.QueueAsync(currentRootFull, requestedRootFull);
            if (string.IsNullOrWhiteSpace(_runtimeStorageRootOverride))
                _startup.Apply(_settings.Application.StartWithWindows, _executablePath);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Falha ao salvar as configurações:\n{ex.Message}", "CameraGuard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }


        MessageBox.Show(
            rootChanged
                ? "Configurações salvas. A mudança da pasta base foi agendada para o próximo início do CameraGuard. A mídia será copiada e verificada antes de a nova pasta ser confirmada."
                : "Configurações salvas. As prioridades e a qualidade serão usadas na próxima gravação.",
            "CameraGuard",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
        BindCurrentSettings();
        if (rootChanged) _root.Text = requestedRootFull;
        await RefreshDevicesAsync(showErrors: false);
    }


    private static List<DevicePreference> BuildPreferences(CheckedListBox list)
    {
        var result = new List<DevicePreference>();
        for (var i = 0; i < list.Items.Count; i++)
        {
            if (list.Items[i] is not DeviceEntry entry) continue;
            result.Add(new DevicePreference(entry.Id, entry.Name, i + 1, list.GetItemChecked(i)));
        }
        return result;
    }
}