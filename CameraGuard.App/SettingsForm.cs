using System.Drawing;
using System.Windows.Forms;
using CameraGuard.Core.Configuration;
using CameraGuard.Infrastructure.Application;
using CameraGuard.Infrastructure.Configuration;
using CameraGuard.Recording.Devices;

namespace CameraGuard.App;

// Wrapper mantido para compatibilidade com builds/atalhos antigos.
// A interface principal usa SettingsView diretamente como aba interna.
public sealed class SettingsForm : Form
{
    public SettingsForm(
        AppSettings settings,
        SettingsStore store,
        FfmpegDeviceDiscovery discovery,
        StartupRegistrationService startup,
        string executablePath,
        Func<bool> isRecording)
    {
        Text = "CameraGuard — Configurações";
        StartPosition = FormStartPosition.CenterParent;
        UiStyle.ApplyForm(this, new Size(620, 440), new Size(580, 400));

        var view = new SettingsView(settings, store, discovery, startup, executablePath, isRecording)
        {
            Dock = DockStyle.Fill
        };
        BackColor = UiStyle.WorkspaceSurface;
        Controls.Add(view);
    }
}
