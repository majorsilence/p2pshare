using Majorsilence.Forms;
using Majorsilence.Forms.Headless;
using P2PShare.Core;
using P2PShare.Core.Engine;
using P2PShare.Core.Search;
using P2PShare.Core.Settings;
using P2PShare.Desktop;
using P2PShare.Desktop.Dialogs;

namespace P2PShare.Desktop.Tests;

/// <summary>
/// The embedded theme sheet (<c>p2pshare.css</c>) and how it is loaded. These don't judge how the window
/// looks (the headless renderer can't be trusted for that, see CLAUDE.md); they catch a sheet the
/// framework would refuse or warn about, a control the sheet forgot, and a load that could stop startup.
/// </summary>
public class ThemeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "p2pshare-ui-tests", Guid.NewGuid().ToString("N"));

    static ThemeTests() => HeadlessRenderer.Use();

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static string Sheet() =>
        AppTheme.ReadEmbeddedSheet() ?? throw new InvalidOperationException("p2pshare.css is not embedded in P2PShare.Desktop");

    [Fact]
    public void The_embedded_sheet_parses_with_no_errors_and_no_warnings()
    {
        var sheet = ThemeStyleSheet.Parse(Sheet());

        // Warnings are things like a variable nobody uses or a property a control ignores: the sheet
        // would still apply, but it is wrong in a way nobody would see until much later.
        var problems = sheet.Diagnostics.Where(d => d.Severity != ThemeCssSeverity.Info).Select(d => d.ToString()).ToList();
        Assert.True(problems.Count == 0, "p2pshare.css has problems:" + Environment.NewLine + string.Join(Environment.NewLine, problems));

        Assert.False(sheet.HasErrors);
        Assert.Equal("P2PShare", sheet.Name);
        Assert.Equal("Light", sheet.BaseName);
        Assert.True(sheet.TokenCount > 0, "the sheet sets no theme tokens");
        Assert.True(sheet.RuleCount > 0, "the sheet has no rules");
    }

    [Fact]
    public void The_sheet_has_a_dark_variant_that_follows_the_system()
    {
        var sheet = ThemeStyleSheet.Parse(Sheet());
        Assert.True(sheet.UsesMediaQueries, "the sheet should switch with @media (prefers-color-scheme: dark)");
        Assert.Contains("prefers-color-scheme: dark", Sheet());
    }

    [Fact]
    public void Every_style_class_the_window_uses_has_a_rule_and_every_rule_class_is_used()
    {
        var sheet = ThemeStyleSheet.Parse(Sheet());
        var ruled = sheet.Rules.SelectMany(r => r.Classes).ToHashSet(StringComparer.Ordinal);

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var form in BuildEveryWindow(out _))
        {
            foreach (var control in Descendants(form))
                foreach (var c in control.StyleClasses) used.Add(c);
        }

        Assert.True(used.Count > 0, "no control carries a style class; the primary buttons should");
        Assert.Empty(used.Where(c => !ruled.Contains(c)).Select(c => "class used but not in p2pshare.css: " + c));
        Assert.Empty(ruled.Where(c => !used.Contains(c)).Select(c => "rule in p2pshare.css for a class nothing uses: " + c));
    }

    [Fact]
    public void The_window_font_family_and_the_size_tokens_are_left_to_the_framework()
    {
        // A family named here is looked up by name, and a browser answers a name it doesn't have with its default
        // face (monospace), so a family list on the window turned the whole browser build into typewriter text.
        // The size tokens are left alone because Responsive's widths are measured for the Form's 12 px.
        var css = System.Text.RegularExpressions.Regex.Replace(Sheet(), @"/\*.*?\*/", "", System.Text.RegularExpressions.RegexOptions.Singleline);

        Assert.DoesNotContain("--ui-font", css);
        Assert.DoesNotContain("--font-size", css);
        Assert.DoesNotContain("--item-font-size", css);
        // The same lookup fails for a bold face: a bold primary button came out monospace in the browser.
        Assert.DoesNotContain("font-weight", css);

        var form = System.Text.RegularExpressions.Regex.Match(css, @"(?m)^Form\s*\{(?<body>[^}]*)\}").Groups["body"].Value;
        Assert.False(string.IsNullOrWhiteSpace(form), "the sheet has no Form rule");
        Assert.DoesNotContain("font-family", form);
        Assert.Contains("font-size: 12px", form);
    }

    // Control types the sheet has no rule for on purpose. Each is drawn from the theme's tokens (accent,
    // control colours, borders), which the sheet sets, so it takes the window's look without a rule.
    private static readonly Dictionary<string, string> KnownDefault = new(StringComparer.Ordinal)
    {
        ["Control"] = "MeshView, which paints itself from the theme tokens",
        ["CheckBox"] = "drawn from the accent and border tokens; a rule would add nothing",
        ["TabPage"] = "a plain surface: takes the Form's background",
        ["ToolStripMenuItem"] = "styled through Menu::item and MenuDropDown::item",
        ["ContextMenuStrip"] = "styled through MenuDropDown",
        ["MenuStrip"] = "styled through Menu",
        ["Label"] = "text on the page: takes the Form's colours; Label.status is the one variant",
        ["Panel"] = "a transparent container: shows the page colour; Panel.statusbar is the one variant",
        ["UserControl"] = "what each tab is: a container that shows the page colour",
        ["UpDownButtons"] = "the arrows inside a NumericUpDown, which the NumericUpDown rule styles",
    };

    [Fact]
    public void Every_control_type_the_window_uses_is_themed_or_knowingly_left_default()
    {
        var sheet = ThemeStyleSheet.Parse(Sheet());
        var themed = sheet.Rules.Where(r => !r.HasClassOrId).Select(r => r.Selector.Name).ToHashSet(StringComparer.Ordinal);

        var types = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var form in BuildEveryWindow(out _))
        {
            types.Add("Form"); // every window here is a Form subclass; the sheet's Form rule is the page
            foreach (var control in Descendants(form)) types.Add(FrameworkTypeName(control.GetType()));
        }

        var forgotten = types.Where(t => !themed.Contains(t) && !KnownDefault.ContainsKey(t)).ToList();
        Assert.True(forgotten.Count == 0,
            "These control types are in the window but p2pshare.css has no rule for them and they aren't in KnownDefault: "
            + string.Join(", ", forgotten));

        // And the allowlist can't rot: a type that got a rule should leave it.
        var stale = KnownDefault.Keys.Where(t => themed.Contains(t)).ToList();
        Assert.True(stale.Count == 0, "KnownDefault lists types the sheet now themes: " + string.Join(", ", stale));
    }

    [Fact]
    public void Colour_scheme_names_are_understood_whatever_the_settings_file_says()
    {
        Assert.Equal("System", AppTheme.Normalize(null));
        Assert.Equal("System", AppTheme.Normalize(""));
        Assert.Equal("System", AppTheme.Normalize("system"));
        Assert.Equal("Light", AppTheme.Normalize("light"));
        Assert.Equal("Dark", AppTheme.Normalize("DARK"));
        Assert.Equal("System", AppTheme.Normalize("solarized")); // a hand-edited setting can say anything

        var state = new UiState();
        Assert.Equal("System", state.ColorScheme);
    }

    [Fact]
    public void Applying_the_theme_never_throws_whatever_the_saved_appearance_is()
    {
        var before = Theme.ColorScheme;
        try
        {
            foreach (var name in new[] { null, "", "Light", "Dark", "System", "nonsense" })
                AppTheme.Apply(name);
            AppTheme.SetColorScheme("Dark");
            Assert.Equal(ThemeColorScheme.Dark, Theme.ColorScheme);
            AppTheme.SetColorScheme("Light");
            Assert.Equal(ThemeColorScheme.Light, Theme.ColorScheme);
            AppTheme.SetColorScheme("System");
            Assert.Equal(ThemeColorScheme.System, Theme.ColorScheme);
        }
        finally
        {
            Theme.ColorScheme = before;
        }
    }

    [Fact]
    public void A_missing_or_broken_sheet_is_refused_without_throwing_so_startup_goes_on()
    {
        // Apply logs and keeps the built-in theme when TryLoad says no; it must never throw.
        Assert.False(AppTheme.TryLoad(null, out var missing));
        Assert.Contains("missing", missing);

        Assert.False(AppTheme.TryLoad("Button { background-color: notacolour(; }", out var broken));
        Assert.False(string.IsNullOrEmpty(broken));

        Assert.False(AppTheme.TryLoad("Nonsense { color: red; }", out var unknownType));
        Assert.False(string.IsNullOrEmpty(unknownType));

        // And the real sheet is accepted (the same text every window loads).
        Assert.True(AppTheme.TryLoad(Sheet(), out var problem), problem);
        Assert.Null(problem);
    }

    [Fact]
    public async Task A_window_is_built_and_drawn_in_each_appearance()
    {
        await using var service = NewService();
        await service.StartAsync();

        foreach (var scheme in AppTheme.ColorSchemes)
        {
            lock (service.Settings.SyncRoot) service.Settings.Ui.ColorScheme = scheme;
            var form = new MainForm(service);
            var png = HeadlessRenderer.CapturePng(form, 1000, 700);
            Assert.True(png.Length > 1000, $"nothing was drawn for the {scheme} appearance");
        }

        AppTheme.SetColorScheme("System");
    }

    // ----- helpers -----

    private P2PShareService NewService()
    {
        var settings = AppSettings.Load(_dir);
        settings.DownloadsDirectory = Path.Combine(_dir, "downloads");
        settings.CrawlerPort = 0;
        settings.ListenPort = 0;
        settings.DhtPort = 0;
        settings.Trackers = new List<string>();
        var service = new P2PShareService(settings, enableNetwork: false);
        service.Index.UpsertResolved(new FetchedMetadata(
            new string('b', 40), "Example Torrent", 123_456_789, new[] { ("a.bin", 1L) }));
        return service;
    }

    /// <summary>The main window and every dialog the app opens, so the walk sees all the control types it uses.</summary>
    private List<Form> BuildEveryWindow(out P2PShareService service)
    {
        service = NewService();
        var result = new SearchResult(new string('b', 40), "Example Torrent", 123_456_789, 1,
            DateTime.UtcNow, DateTime.UtcNow, 1, "magnet:?xt=urn:btih:" + new string('b', 40));
        return new List<Form>
        {
            new MainForm(service),
            new FilesDialog(result, new[] { new IndexedFile("a.bin", 1L) }),
            new PromptDialog("Title", "Prompt", "value"),
            new PasswordDialog((_, _) => Task.CompletedTask, new System.Drawing.Size(420, PasswordDialog.PreferredHeight)),
            new StartupProblemForm("Something went wrong."),
        };
    }

    /// <summary>The control's own name if the framework made it, else its nearest framework base (SearchTab is a Panel to the sheet).</summary>
    private static string FrameworkTypeName(Type type)
    {
        for (var t = type; t is not null; t = t.BaseType)
            if (t.Namespace?.StartsWith("Majorsilence.Forms", StringComparison.Ordinal) == true) return t.Name;
        return type.Name;
    }

    private static IEnumerable<Control> Descendants(Form form) =>
        form.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));

    private static IEnumerable<Control> Descendants(Control root)
    {
        foreach (Control child in root.Controls)
        {
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }
}
