using Majorsilence.Forms;

namespace P2PShare.Desktop.Dialogs;

/// <summary>Shown instead of the main window when the app can't start (a wrong address or token, a folder in use).</summary>
public sealed class StartupProblemForm : Form
{
    public StartupProblemForm(string message)
    {
        Text = "P2PShare";
        AppTheme.Apply(null); // before the first control; this window has no saved appearance to follow
        AppIdentity.Apply(this);
        ClientSize = new System.Drawing.Size(560, 240);
        StartPosition = FormStartPosition.CenterScreen;

        var text = new Label { Left = 16, Top = 16, Width = 528, Height = 170, Text = message };
        var ok = new Button { Left = 16, Top = 196, Width = 100, Height = 28, Text = "OK" };
        ok.StyleClasses.Add("primary");
        ok.Click += (_, _) => Close();

        Controls.Add(text);
        Controls.Add(ok);
        AcceptButton = ok;
    }
}
