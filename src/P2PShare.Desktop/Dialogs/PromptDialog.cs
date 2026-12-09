using Majorsilence.Forms;

namespace P2PShare.Desktop.Dialogs;

/// <summary>A minimal modal text-entry dialog (classic WinForms has no built-in InputBox).</summary>
public sealed class PromptDialog : Form
{
    private readonly TextBox _input;

    public string Value => _input.Text;

    /// <param name="size">The dialog's client size; narrower than 460 on a small screen.</param>
    public PromptDialog(string title, string prompt, string initialValue = "", System.Drawing.Size? size = null)
    {
        Text = title;
        var client = size ?? new System.Drawing.Size(460, 160);
        ClientSize = client;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;

        // Two lines of room, so the question can wrap on a narrow screen.
        var inner = client.Width - 24;
        var label = new Label { Left = 12, Top = 8, Width = inner, Height = 40, Text = prompt };
        _input = new TextBox { Left = 12, Top = 52, Width = inner, Text = initialValue };

        var cancel = new Button { Text = "Cancel", Left = client.Width - 97, Top = 92, Width = 85, Height = 32, DialogResult = DialogResult.Cancel };
        var ok = new Button { Text = "OK", Left = cancel.Left - 91, Top = 92, Width = 85, Height = 32, DialogResult = DialogResult.OK };
        ok.StyleClasses.Add("primary");

        Controls.Add(label);
        Controls.Add(_input);
        Controls.Add(ok);
        Controls.Add(cancel);

        // Enter and Esc do what the two buttons do.
        AcceptButton = ok;
        CancelButton = cancel;
        Shown += (_, _) => _input.Focus();
    }
}
