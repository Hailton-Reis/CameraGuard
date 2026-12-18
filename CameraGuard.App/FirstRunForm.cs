using System.Drawing;
using System.Windows.Forms;
using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Application;
using CameraGuard.Infrastructure.Configuration;

namespace CameraGuard.App;

public sealed class FirstRunForm : Form
{
    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly StartupRegistrationService _startup;
    private readonly string _executablePath;

    private readonly TextBox _root = new()
    {
        Dock = DockStyle.Fill,
        Font = new Font("Segoe UI", 10F)
    };

    private readonly Label _rootStatus = new()
    {
        AutoSize = true,
        ForeColor = Color.FromArgb(115, 222, 156),
        Font = new Font("Segoe UI", 9F)
    };

    private readonly CheckBox _startWithWindows = new()
    {
        Text = "Iniciar com o Windows",
        AutoSize = true
    };

    private readonly CheckBox _startMinimized = new()
    {
        Text = "Abrir minimizado na bandeja",
        AutoSize = true
    };

    private readonly CheckBox _autoStartRecording = new()
    {
        Text = "Iniciar gravação automaticamente ao abrir",
        AutoSize = true
    };

    private readonly CheckBox _batterySafety = new()
    {
        Text = "Finalizar a gravação com segurança quando a bateria chegar a",
        AutoSize = true
    };

    private readonly NumericUpDown _batteryPercent = new()
    {
        Minimum = 3,
        Maximum = 30,
        Value = 7,
        Width = 64
    };

    private readonly CheckBox _acknowledge = new()
    {
        Text = "Entendi que a gravação deve ser usada de forma transparente no ambiente.",
        AutoSize = true,
        MaximumSize = new Size(350, 0)
    };

    private readonly Button _finish = new()
    {
        Text = "Concluir configuração",
        Width = 170,
        Height = 34,
        FlatStyle = FlatStyle.System
    };

    private bool _rootIsAutomatic = true;
    private bool _changingRootInternally;

    public FirstRunForm(
        AppSettings settings,
        SettingsStore store,
        StartupRegistrationService startup,
        string executablePath)
    {
        _settings = settings;
        _store = store;
        _startup = startup;
        _executablePath = executablePath;

        Text = "CameraGuard — Configuração inicial";
        UiStyle.ApplyForm(this, new Size(670, 590), new Size(620, 500));
        BackColor = UiStyle.Surface;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        UiStyle.StyleButton(_finish, primary: true);

        var title = new Label
        {
            Text = "Vamos preparar o CameraGuard",
            Font = new Font("Segoe UI Semibold", 16F, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4)
        };

        var subtitle = new Label
        {
            Text = "Defina onde salvar as gravações e como o aplicativo deve iniciar. Você poderá alterar essas opções depois.",
            AutoSize = true,
            MaximumSize = new Size(540, 0),
            ForeColor = Color.FromArgb(75, 75, 75),
            Margin = new Padding(0, 0, 0, 18)
        };

        var noticePanel = new TableLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Top,
            ColumnCount = 1,
            Padding = new Padding(10),
            Margin = new Padding(0, 0, 0, 12),
            BackColor = Color.FromArgb(245, 247, 250)
        };
        noticePanel.Controls.Add(new Label
        {
            Text = "Gravação visível e transparente",
            Font = new Font("Segoe UI", 10F, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(0, 0, 0, 4)
        });
        noticePanel.Controls.Add(new Label
        {
            Text = "Durante a gravação, o LED físico da câmera permanece ativo e o ícone da bandeja informa o estado do CameraGuard.",
            AutoSize = true,
            MaximumSize = new Size(520, 0),
            ForeColor = Color.FromArgb(65, 65, 65)
        });

        var storageGroup = new GroupBox
        {
            Text = "1. Onde salvar as gravações",
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(14),
            Margin = new Padding(0, 0, 0, 16)
        };

        var storageLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 3,
            Padding = new Padding(0, 4, 0, 4)
        };
        storageLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        storageLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var storageHint = new Label
        {
            Text = "Escolha uma pasta base local. O CameraGuard cria automaticamente a subpasta Gravacoes e organiza por ano/mês/dia.",
            AutoSize = true,
            MaximumSize = new Size(520, 0),
            ForeColor = Color.FromArgb(80, 80, 80),
            Margin = new Padding(0, 0, 0, 8)
        };
        storageLayout.Controls.Add(storageHint, 0, 0);
        storageLayout.SetColumnSpan(storageHint, 2);

        var browse = new Button
        {
            Text = "Escolher pasta...",
            AutoSize = true,
            Height = 30,
            Margin = new Padding(8, 0, 0, 0)
        };
        UiStyle.StyleButton(browse);
        browse.Click += (_, _) => BrowseRoot();
        storageLayout.Controls.Add(_root, 0, 1);
        storageLayout.Controls.Add(browse, 1, 1);
        storageLayout.Controls.Add(_rootStatus, 0, 2);
        storageLayout.SetColumnSpan(_rootStatus, 2);
        storageGroup.Controls.Add(storageLayout);

        var startupGroup = new GroupBox
        {
            Text = "2. Como o CameraGuard deve iniciar",
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(14),
            Margin = new Padding(0, 0, 0, 16)
        };

        var startupLayout = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(0, 4, 0, 4)
        };
        startupLayout.Controls.Add(_startWithWindows);
        startupLayout.Controls.Add(_startMinimized);
        startupLayout.Controls.Add(_autoStartRecording);

        var batteryRow = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(0, 10, 0, 0)
        };
        batteryRow.Controls.Add(_batterySafety);
        batteryRow.Controls.Add(_batteryPercent);
        batteryRow.Controls.Add(new Label
        {
            Text = "%",
            AutoSize = true,
            Padding = new Padding(0, 5, 0, 0)
        });
        startupLayout.Controls.Add(batteryRow);
        startupGroup.Controls.Add(startupLayout);

        var bottom = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            Margin = new Padding(0, 2, 0, 0)
        };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(_acknowledge, 0, 0);
        bottom.Controls.Add(_finish, 1, 0);

        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 7,
            AutoScroll = true,
            Padding = new Padding(22, 18, 22, 18)
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (var row = 0; row < 6; row++)
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        content.Controls.Add(title);
        content.Controls.Add(subtitle);
        content.Controls.Add(noticePanel);
        content.Controls.Add(storageGroup);
        content.Controls.Add(startupGroup);
        content.Controls.Add(bottom);
        Controls.Add(content);
        UiStyle.ApplyWorkspaceTheme(this);

        _startWithWindows.Checked = _settings.Application.StartWithWindows;
        _startMinimized.Checked = _settings.Application.StartMinimized;
        _autoStartRecording.Checked = _settings.Application.AutoStartRecording;
        _batterySafety.Checked = _settings.Application.BatterySafetyEnabled;
        _batteryPercent.Value = Math.Clamp(_settings.Application.BatteryStopPercent, 3, 30);

        var initialRoot = ResolveAndPrepareInitialRoot(
            _settings.Storage.RootDirectory,
            out var initialMessage,
            out var initialRootReady);

        SetRootText(initialRoot);
        SetRootStatus(initialMessage, success: initialRootReady);

        _root.KeyPress += (_, _) =>
        {
            if (!_changingRootInternally)
                _rootIsAutomatic = false;
        };

        _finish.Click += async (_, _) => await FinishAsync();
        AcceptButton = _finish;
    }

    private static IEnumerable<string> GetRecordingRootCandidates(string? configuredRoot)
    {
        if (!string.IsNullOrWhiteSpace(configuredRoot))
            yield return configuredRoot.Trim();

        var videos = Environment.GetFolderPath(
            Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolderOption.Create);

        if (!string.IsNullOrWhiteSpace(videos))
            yield return Path.Combine(videos, "CameraGuard");

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            yield return Path.Combine(profile, "Videos", "CameraGuard");
            yield return Path.Combine(profile, "CameraGuard");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            yield return Path.Combine(localAppData, "CameraGuard", "Media");
    }

    private static string ResolveAndPrepareInitialRoot(string? configuredRoot, out string message, out bool ready)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidate in GetRecordingRootCandidates(configuredRoot))
        {
            if (!TryPrepareRoot(candidate, out var prepared, out _))
                continue;

            if (!seen.Add(prepared))
                continue;

            ready = true;
            message = $"Pasta base pronta: {prepared} — as gravações serão organizadas dentro de \\Gravacoes.";
            return prepared;
        }

        // Segurança: mídia de gravação não deve cair silenciosamente em %TEMP%, pois o
        // Windows ou ferramentas de limpeza podem remover arquivos temporários.
        ready = false;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var suggestion = !string.IsNullOrWhiteSpace(profile)
            ? Path.Combine(profile, "CameraGuard")
            : string.Empty;
        message = "Não foi possível preparar automaticamente uma pasta local permanente. Escolha uma pasta gravável antes de continuar.";
        return suggestion;
    }

    private static bool TryPrepareRoot(string candidate, out string prepared, out string error)
    {
        prepared = string.Empty;
        error = string.Empty;

        try
        {
            if (string.IsNullOrWhiteSpace(candidate))
                throw new IOException("O caminho está vazio.");

            prepared = Path.GetFullPath(
                Environment.ExpandEnvironmentVariables(candidate.Trim()));

            if (File.Exists(prepared))
                throw new IOException("O caminho aponta para um arquivo, não para uma pasta.");

            Directory.CreateDirectory(prepared);

            var probe = Path.Combine(
                prepared,
                $".cameraguard-write-test-{Guid.NewGuid():N}.tmp");

            using (var stream = new FileStream(
                probe,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write("CameraGuard write test");
            }

            File.Delete(probe);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private void BrowseRoot()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Escolha onde o CameraGuard deve salvar as gravações.",
            UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(_root.Text) ? _root.Text : string.Empty,
            ShowNewFolderButton = true
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        _rootIsAutomatic = false;
        SetRootText(dialog.SelectedPath);

        if (TryPrepareRoot(dialog.SelectedPath, out var prepared, out var error))
        {
            SetRootText(prepared);
            SetRootStatus("Pasta verificada e pronta para gravação.", success: true);
        }
        else
        {
            SetRootStatus($"Não foi possível usar esta pasta: {error}", success: false);
        }
    }

    private void SetRootText(string value)
    {
        _changingRootInternally = true;
        try
        {
            _root.Text = value;
            _root.SelectionStart = _root.TextLength;
        }
        finally
        {
            _changingRootInternally = false;
        }
    }

    private void SetRootStatus(string text, bool success)
    {
        _rootStatus.Text = text;
        _rootStatus.ForeColor = success
            ? Color.FromArgb(115, 222, 156)
            : Color.FromArgb(255, 146, 139);
    }

    private async Task FinishAsync()
    {
        if (!_acknowledge.Checked)
        {
            MessageBox.Show(
                "Confirme o aviso de uso transparente antes de continuar.",
                "CameraGuard",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        var requestedRoot = _root.Text.Trim();
        if (string.IsNullOrWhiteSpace(requestedRoot))
        {
            MessageBox.Show(
                "Escolha uma pasta para as gravações.",
                "CameraGuard",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        string root;
        if (!TryPrepareRoot(requestedRoot, out root, out var error))
        {
            if (_rootIsAutomatic)
            {
                root = ResolveAndPrepareInitialRoot(null, out var fallbackMessage, out var fallbackReady);
                SetRootText(root);
                SetRootStatus(fallbackMessage, success: fallbackReady);

                if (!fallbackReady)
                {
                    MessageBox.Show(
                        "O CameraGuard não encontrou uma pasta local permanente com permissão de escrita.\n\n" +
                        "Use “Escolher pasta...” e selecione uma pasta local antes de continuar.",
                        "CameraGuard",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    return;
                }

                MessageBox.Show(
                    $"A pasta inicialmente sugerida não pôde ser usada.\n\n" +
                    $"O CameraGuard preparou automaticamente esta pasta base:\n{root}\n\n" +
                    "As gravações ficarão na subpasta Gravacoes.",
                    "CameraGuard",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            else
            {
                SetRootStatus($"Não foi possível usar esta pasta: {error}", success: false);
                MessageBox.Show(
                    $"Não foi possível preparar a pasta escolhida:\n{requestedRoot}\n\n{error}",
                    "CameraGuard",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
            }
        }
        else
        {
            SetRootText(root);
            SetRootStatus("Pasta criada/verificada e pronta para gravação.", success: true);
        }

        _finish.Enabled = false;
        try
        {
            _settings.Storage.RootDirectory = root;
            _settings.Application.StartWithWindows = _startWithWindows.Checked;
            _settings.Application.StartMinimized = _startMinimized.Checked;
            _settings.Application.AutoStartRecording = _autoStartRecording.Checked;
            _settings.Application.BatterySafetyEnabled = _batterySafety.Checked;
            _settings.Application.BatteryStopPercent = (int)_batteryPercent.Value;
            _settings.Application.FirstRunCompleted = true;

            await _store.SaveAsync(_settings);
            _startup.Apply(_settings.Application.StartWithWindows, _executablePath);

            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Falha ao concluir a configuração inicial:\n{ex.Message}",
                "CameraGuard",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        finally
        {
            _finish.Enabled = true;
        }
    }
}
