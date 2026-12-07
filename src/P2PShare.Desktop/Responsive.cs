using Majorsilence.Forms;

namespace P2PShare.Desktop;

/// <summary>
/// One set of breakpoints for the desktop window and the browser (the framework's own): below 600
/// pixels wide is a phone (compact), from 840 a laptop or more (expanded), in between a tablet or a
/// narrowed window. Each tab lays itself out from its own width, so a window dragged narrow behaves
/// exactly like a phone's browser.
/// </summary>
internal enum LayoutSize { Compact, Medium, Expanded }

internal static class Responsive
{
    /// <summary>What a page that scrolls down loses to its scroll bar; without the room it scrolls sideways too.</summary>
    public const int ScrollBarWidth = 18;

    public static LayoutSize SizeFor(int width) =>
        width < Form.MediumWidthBreakpoint ? LayoutSize.Compact
        : width < Form.ExpandedWidthBreakpoint ? LayoutSize.Medium
        : LayoutSize.Expanded;

    /// <summary>Runs <paramref name="arrange"/> now and again whenever the control's width changes.</summary>
    public static void OnWidthChange(this Control control, Action arrange)
    {
        var last = -1;
        control.Resize += (_, _) =>
        {
            if (control.Width == last || control.Width <= 0) return;
            last = control.Width;
            arrange();
        };
        arrange();
    }
}

/// <summary>A control in a toolbar and how it is placed on a wide and on a narrow screen.</summary>
internal sealed class ToolItem
{
    public ToolItem(Control control, int width)
    {
        Control = control;
        Width = width;
    }

    public Control Control { get; }

    /// <summary>Its width when there is room for fixed widths.</summary>
    public int Width { get; }

    /// <summary>On a narrow screen, how many of six equal columns it takes.</summary>
    public int Span { get; init; } = 2;

    /// <summary>Starts a new row when widths are fixed.</summary>
    public bool NewRow { get; init; }

    public bool HideWhenCompact { get; init; }
}

internal static class Toolbar
{
    private const int Margin = 10;
    private const int Gap = 8;
    private const int Columns = 6;

    /// <summary>
    /// Wide: the items at their own widths, left to right, wrapping when out of room. Narrow: a grid of
    /// six columns that fills the width, with taller rows a finger can hit.
    /// </summary>
    /// <returns>The height the toolbar needs.</returns>
    public static int Arrange(IReadOnlyList<ToolItem> items, int width, bool compact, int top = 8)
    {
        var rowHeight = compact ? 36 : 28;
        var pitch = rowHeight + 6;
        var unit = (width - 2 * Margin - (Columns - 1) * Gap) / (double)Columns;
        int x = Margin, y = top, column = 0;

        foreach (var item in items)
        {
            var hidden = compact && item.HideWhenCompact;
            item.Control.Visible = !hidden;
            if (hidden) continue;

            if (compact)
            {
                if (column + item.Span > Columns)
                {
                    column = 0;
                    y += pitch;
                }
                Place(item.Control, Margin + (int)Math.Round(column * (unit + Gap)), y,
                    (int)Math.Round(item.Span * unit + (item.Span - 1) * Gap), rowHeight);
                column += item.Span;
            }
            else
            {
                if (x > Margin && (item.NewRow || x + item.Width > width - Margin))
                {
                    x = Margin;
                    y += pitch;
                }
                Place(item.Control, x, y, item.Width, rowHeight);
                x += item.Width + Gap;
            }
        }

        return y + rowHeight + top;
    }

    // Buttons fill the row; a text box, list or check box keeps its own height and sits in the middle of it.
    private static void Place(Control control, int left, int top, int width, int rowHeight)
    {
        control.Left = left;
        control.Width = width;
        if (control is Button) control.Height = rowHeight;
        control.Top = top + Math.Max(0, (rowHeight - control.Height) / 2);
    }
}

internal static class ListColumns
{
    private const int ScrollBarAllowance = 22;

    /// <summary>
    /// Gives each column its width for this screen size (0 hides it); the first column takes whatever is
    /// left, so the list is exactly as wide as the screen on a phone and uses all of a wide one.
    /// </summary>
    public static void Fit(ListView list, int width, params int[] widths)
    {
        var others = 0;
        for (var i = 1; i < widths.Length; i++) others += widths[i];

        list.Columns[0].Width = Math.Max(140, width - others - ScrollBarAllowance);
        for (var i = 1; i < widths.Length && i < list.Columns.Count; i++) list.Columns[i].Width = widths[i];
    }
}
