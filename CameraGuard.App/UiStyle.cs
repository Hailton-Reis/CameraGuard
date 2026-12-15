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

    public static void ApplyGrid(DataGridView grid)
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
    }
}
