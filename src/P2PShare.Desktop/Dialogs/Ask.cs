using Majorsilence.Forms;

namespace P2PShare.Desktop.Dialogs;

/// <summary>
/// Every dialog the window shows, as a task. A browser has one thread, so a dialog that blocks until
/// it is closed would also block the clicks that close it; awaiting works the same everywhere.
/// </summary>
internal static class Ask
{
    public static Task<DialogResult> MessageAsync(
        Control from, string text, string caption,
        MessageBoxButtons buttons = MessageBoxButtons.OK, MessageBoxIcon icon = MessageBoxIcon.None) =>
        from.FindForm() is Form owner
            ? MessageBox.ShowAsync(owner, text, caption, buttons, icon)
            : MessageBox.ShowAsync(text, caption, buttons, icon);

    public static Task<DialogResult> DialogAsync(Control from, Form dialog) => dialog.ShowDialogAsync(from.FindForm());

    /// <summary>A dialog's size that fits the window it opens over: on a phone, nearly the whole screen.</summary>
    public static System.Drawing.Size Fitting(Control from, int width, int height)
    {
        var room = from.FindForm()?.ClientSize ?? new System.Drawing.Size(width + 16, height + 48);
        return new System.Drawing.Size(Math.Min(width, Math.Max(280, room.Width - 16)), Math.Min(height, Math.Max(160, room.Height - 48)));
    }
}
