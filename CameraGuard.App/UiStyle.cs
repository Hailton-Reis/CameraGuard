using System.Drawing;
using System.Windows.Forms;

namespace CameraGuard.App;

internal static class UiStyle
{
    public static readonly Color Background = Color.FromArgb(246, 247, 249);
    public static readonly Color Surface = Color.White;
    public static readonly Color Border = Color.FromArgb(218, 222, 228);
    public static readonly Color Text = Color.FromArgb(35, 38, 43);
    public static readonly Color Muted = Color.FromArgb(98, 104, 113);
    public static readonly Color Accent = Color.FromArgb(33, 99, 196);
    public static readonly Color AccentSoft = Color.FromArgb(235, 242, 253);
    public static readonly Color Recording = Color.FromArgb(190, 46, 46);
    public static readonly Color Warning = Color.FromArgb(176, 112, 18);

    public static readonly Color WorkspaceBackground = Color.FromArgb(9, 24, 35);
    public static readonly Color WorkspaceSurface = Color.FromArgb(15, 42, 57);
    public static readonly Color WorkspaceText = Color.FromArgb(235, 248, 252);
    public static readonly Color WorkspaceMuted = Color.FromArgb(167, 199, 212);
    public static readonly Color WorkspaceAccent = Color.FromArgb(57, 220, 212);
    public static readonly Color WorkspaceBorder = Color.FromArgb(44, 83, 98);
    public static readonly Color WorkspaceSelection = Color.FromArgb(23, 94, 101);

    public static void StyleWorkspaceButton(Button button, bool primary = false)
    {
        StyleButton(button, primary);
        button.BackColor = primary ? WorkspaceAccent : WorkspaceSurface;
        button.ForeColor = primary ? WorkspaceBackground : WorkspaceText;
        button.FlatAppearance.BorderColor = WorkspaceBorder;
        button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(116, 244, 234) : WorkspaceSelection;
        button.FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(37, 187, 183) : WorkspaceSurface;
    }

    public static void ApplyWorkspaceTheme(Control control)
    {
        if (control is Button button)
        {
            StyleWorkspaceButton(button, button.BackColor == Accent);
            if (button.AutoSize) button.MinimumSize = new Size(0, 34);
        }
        else if (control is TextBoxBase or ComboBox or ListBox or NumericUpDown)
        {
            control.BackColor = WorkspaceBackground;
            control.ForeColor = WorkspaceText;
            return;
        }
        else
        {
            if (control is TabPage page) page.UseVisualStyleBackColor = false;
            if (control.BackColor != Color.Black)
                control.BackColor = control.BackColor == Background ? WorkspaceBackground : WorkspaceSurface;
            control.ForeColor = control.ForeColor == Warning ? Color.FromArgb(255, 204, 122) :
                control.ForeColor == Accent ? WorkspaceAccent :
                control is Label && control.ForeColor != Text ? WorkspaceMuted : WorkspaceText;
        }

        foreach (Control child in control.Controls) ApplyWorkspaceTheme(child);
    }

    public static void StyleWorkspaceTabs(TabControl tabs)
    {
        tabs.DrawMode = TabDrawMode.OwnerDrawFixed;
        tabs.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= tabs.TabCount) return;
            bool selected = e.Index == tabs.SelectedIndex;
            using var background = new SolidBrush(selected ? WorkspaceSelection : WorkspaceBackground);
            e.Graphics.FillRectangle(background, e.Bounds);
            TextRenderer.DrawText(e.Graphics, tabs.TabPages[e.Index].Text, e.Font, e.Bounds,
                WorkspaceText, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            if ((e.State & DrawItemState.Focus) != 0) e.DrawFocusRectangle();
        };
    }

    public static void ApplyForm(Form form, Size clientSize, Size minimumSize)
    {
        form.Font = new Font("Segoe UI", 9F);
        form.BackColor = Background;
        form.ForeColor = Text;
        form.ClientSize = clientSize;
        form.MinimumSize = minimumSize;
    }

    public static void StyleButton(Button button, bool primary = false, bool quiet = false)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Border;
        button.BackColor = primary ? Accent : quiet ? Background : Surface;
        button.ForeColor = primary ? Color.White : Text;
        button.Cursor = Cursors.Hand;
        button.UseVisualStyleBackColor = false;
        button.Padding = new Padding(4, 0, 4, 0);
    }

    public static Label MutedLabel(string text, int maxWidth = 0)
    {
        var label = new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = Muted
        };
        if (maxWidth > 0) label.MaximumSize = new Size(maxWidth, 0);
        return label;
    }

    public static void ApplyGrid(DataGridView grid, bool workspace = false)
    {
        grid.BackgroundColor = Surface;
        grid.BorderStyle = BorderStyle.None;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.GridColor = Color.FromArgb(232, 235, 239);
        grid.RowHeadersVisible = false;
        grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(241, 243, 246);
        grid.ColumnHeadersDefaultCellStyle.ForeColor = Text;
        grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI Semibold", 9F);
        grid.ColumnHeadersHeight = 30;
        grid.RowTemplate.Height = 28;
        grid.DefaultCellStyle.BackColor = Surface;
        grid.DefaultCellStyle.ForeColor = Text;
        grid.DefaultCellStyle.SelectionBackColor = AccentSoft;
        grid.DefaultCellStyle.SelectionForeColor = Text;
        grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(249, 250, 251);
        if (!workspace) return;

        grid.BackgroundColor = WorkspaceBackground;
        grid.GridColor = WorkspaceBorder;
        grid.ColumnHeadersDefaultCellStyle.BackColor = WorkspaceSurface;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = WorkspaceText;
        grid.DefaultCellStyle.BackColor = WorkspaceBackground;
        grid.DefaultCellStyle.ForeColor = WorkspaceText;
        grid.DefaultCellStyle.SelectionBackColor = WorkspaceSelection;
        grid.DefaultCellStyle.SelectionForeColor = WorkspaceText;
        grid.AlternatingRowsDefaultCellStyle.BackColor = WorkspaceSurface;
    }
}
