using Majorsilence.Forms;

namespace P2PShare.Desktop.Dialogs;

/// <summary>
/// Changes a browser user's password (File > Change password). Asks for the current password and the new
/// one twice; the service checks both, so a refusal (wrong current password, a new one too short, locked
/// out for a while) is shown here and the dialog stays open to try again.
/// </summary>
public sealed class PasswordDialog : Form
{
    private const int Margin = 12;
    private const int FieldHeight = 24;
    private const int LabelHeight = 18;

    private readonly TextBox _current;
    private readonly TextBox _new;
    private readonly TextBox _again;
    private readonly Label _problem;
    private readonly Button _ok;
    private readonly Button _cancel;
    private readonly Func<string, string, Task> _change;

    /// <param name="change">Sends the current and the new password; throws with a message for the user when refused.</param>
    /// <param name="size">The dialog's client size; narrower on a small screen (see <see cref="Ask.Fitting"/>).</param>
    public PasswordDialog(Func<string, string, Task> change, System.Drawing.Size size)
    {
        _change = change;
        Text = "Change password";
        ClientSize = size;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;

        _current = Field();
        _new = Field();
        _again = Field();
        _problem = new Label { Text = "" };
        _cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
        _ok = new Button { Text = "Change" };
        _ok.StyleClasses.Add("primary");
        _ok.Click += async (_, _) => await SubmitAsync();

        var y = Margin;
        foreach (var (caption, box) in new[] { ("Current password", _current), ("New password (at least 10 characters)", _new), ("New password again", _again) })
        {
            var width = size.Width - 2 * Margin;
            Controls.Add(new Label { Text = caption, Left = Margin, Top = y, Width = width, Height = LabelHeight });
            box.SetBounds(Margin, y + LabelHeight + 2, width, FieldHeight);
            Controls.Add(box);
            y += LabelHeight + FieldHeight + 12;
        }

        // Two lines, so a refusal can wrap on a phone.
        _problem.SetBounds(Margin, y, size.Width - 2 * Margin, 36);
        Controls.Add(_problem);

        var buttonTop = Math.Max(y + 40, size.Height - 32 - Margin);
        _cancel.SetBounds(size.Width - Margin - 85, buttonTop, 85, 32);
        _ok.SetBounds(_cancel.Left - 91, buttonTop, 85, 32);
        Controls.Add(_ok);
        Controls.Add(_cancel);

        AcceptButton = _ok;
        CancelButton = _cancel;
        Shown += (_, _) => _current.Focus();
    }

    /// <summary>The height the dialog needs for its fields, message and buttons.</summary>
    public const int PreferredHeight = Margin + 3 * (LabelHeight + FieldHeight + 12) + 40 + 32 + Margin;

    /// <summary>What the dialog says is wrong, for tests.</summary>
    internal string Problem => _problem.Text;

    private static TextBox Field() => new() { UseSystemPasswordChar = true };

    internal async Task SubmitAsync()
    {
        if (_current.Text.Length == 0 || _new.Text.Length == 0)
        {
            SetProblem("Fill in the current password and the new one.");
            return;
        }
        if (_new.Text != _again.Text)
        {
            SetProblem("The two new passwords are not the same.");
            _again.Focus();
            return;
        }

        _ok.Enabled = false;
        _cancel.Enabled = false;
        SetProblem("Changing the password...");
        try
        {
            await _change(_current.Text, _new.Text);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex)
        {
            SetProblem(ex.Message);
            _current.Focus();
        }
        finally
        {
            _ok.Enabled = true;
            _cancel.Enabled = true;
        }
    }

    private void SetProblem(string text)
    {
        if (_problem.Text != text) _problem.Text = text;
    }
}
