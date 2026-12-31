using System.Drawing;
using Majorsilence.Forms;
using Majorsilence.Forms.Drawing;
using P2PShare.Core.Api;

namespace P2PShare.Desktop;

/// <summary>
/// The DHT around the crawler, drawn live: this app in the middle, the nodes that write to it on the
/// inner ring, the nodes those told it about on the outer one. A node's place round the ring is its
/// node id, so it stays put between updates. Every line is something that happened: a message to or
/// from us, or one node naming another. Colours are read from the theme's tokens on each paint.
/// </summary>
public sealed class MeshView : Control
{
    private const int TextHeight = 20;
    private const float HitDistance = 14;
    private const double FreshSeconds = 4; // about one round of the crawler's own questions
    private const double FadeSeconds = 90;

    private MeshSnapshot _mesh = MeshSnapshot.Empty;
    private string? _problem;
    private Point? _pointer;

    public MeshView()
    {
        AccessibleName = "Live DHT mesh";
    }

    internal string Caption { get; private set; } = "Live DHT mesh: no nodes yet";

    public void Show(MeshSnapshot mesh)
    {
        _mesh = mesh;
        _problem = null;
        var contacts = mesh.Nodes.Count(n => n.Contacted);
        Caption = mesh.Nodes.Count == 0
            ? "Live DHT mesh: no nodes yet"
            : $"Live DHT mesh: {contacts} in contact, {mesh.Nodes.Count - contacts} heard of";
        AccessibleDescription = Caption;
        Invalidate();
    }

    public void ShowProblem(string problem)
    {
        _problem = problem;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        PointAt(e.Location);
    }

    // A finger has no hover; a tap picks the node.
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        PointAt(e.Location);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _pointer = null;
        Invalidate();
    }

    private void PointAt(Point location)
    {
        var before = NodeAt(_pointer);
        _pointer = location;
        if (NodeAt(_pointer) != before) Invalidate();
    }

    private PointF Center => new(Width / 2f, TextHeight + (Height - 2 * TextHeight) / 2f);

    /// <summary>Where a node is drawn: the angle is its id's place in the DHT's key space.</summary>
    internal PointF PositionOf(MeshNode node)
    {
        var place = uint.TryParse(node.Id, System.Globalization.NumberStyles.HexNumber, null, out var id) ? id / 4294967296.0 : 0;
        var angle = place * 2 * Math.PI - Math.PI / 2;
        // Neighbouring ids would overlap on a perfect circle, so the id's last digits move a node a little in or out.
        var ring = (node.Contacted ? 0.50 : 0.88) + ((id & 0xFF) / 255.0 - 0.5) * 0.18;
        var center = Center;
        return new PointF(
            center.X + (float)(Math.Cos(angle) * ring * Math.Max(0, Width / 2f - 8)),
            center.Y + (float)(Math.Sin(angle) * ring * Math.Max(0, (Height - 2 * TextHeight) / 2f - 4)));
    }

    /// <summary>The index of the node nearest <paramref name="point"/>, or -1 when none is close.</summary>
    internal int NodeAt(Point? point)
    {
        if (point is not { } p) return -1;
        var best = -1;
        var bestDistance = HitDistance * HitDistance;
        for (var i = 0; i < _mesh.Nodes.Count; i++)
        {
            var at = PositionOf(_mesh.Nodes[i]);
            var distance = (at.X - p.X) * (at.X - p.X) + (at.Y - p.Y) * (at.Y - p.Y);
            if (distance >= bestDistance) continue;
            best = i;
            bestDistance = distance;
        }
        return best;
    }

    internal string Describe(int index)
    {
        var node = _mesh.Nodes[index];
        var ago = node.SecondsAgo < 1.5 ? "just now" : node.SecondsAgo < 90 ? $"{node.SecondsAgo:0} s ago" : $"{node.SecondsAgo / 60:0} min ago";
        var teller = node.ToldBy >= 0 && node.ToldBy < _mesh.Nodes.Count ? $", named by {_mesh.Nodes[node.ToldBy].Id}" : "";
        return $"Node {node.Id}: {(node.Contacted ? "wrote to us" : "heard of")} {ago}{teller}";
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = Majorsilence.Forms.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        using var ink = new SolidBrush(Token(Theme.ForegroundColor));
        using var muted = new SolidBrush(Token(Theme.ControlVeryHighColor));
        g.DrawString(Caption, Font, ink, 4, 2);
        var footer = Height - TextHeight + 2;
        if (_problem is not null)
        {
            g.DrawString(_problem, Font, muted, new RectangleF(4, TextHeight + 4, Width - 8, Height - TextHeight - 4));
            return;
        }

        var nodes = _mesh.Nodes;
        var center = Center;
        var places = new PointF[nodes.Count];
        for (var i = 0; i < places.Length; i++) places[i] = PositionOf(nodes[i]);
        var chosen = NodeAt(_pointer);

        // Lines first, so every node sits on top of them.
        for (var i = 0; i < places.Length; i++)
        {
            var node = nodes[i];
            if (node.ToldBy >= 0 && node.ToldBy < places.Length)
            {
                var picked = i == chosen || node.ToldBy == chosen;
                using var told = new Pen(picked ? Token(Theme.ForegroundColor) : Token(Theme.BorderMidColor), 1);
                g.DrawLine(told, places[node.ToldBy], places[i]);
            }
            if (!node.Contacted) continue;
            using var contact = new Pen(Color.FromArgb(Strength(node) / 2, Token(Theme.AccentColor)), node.SecondsAgo < FreshSeconds ? 2 : 1);
            g.DrawLine(contact, center, places[i]);
        }

        using var page = new SolidBrush(Token(Theme.BackgroundColor));
        for (var i = 0; i < places.Length; i++)
        {
            // The page-coloured disc keeps a node apart from the lines and nodes under it.
            var radius = nodes[i].Contacted ? 5f : 3f;
            Dot(g, page, places[i], radius + 2);
            if (nodes[i].Contacted)
            {
                using var fill = new SolidBrush(Color.FromArgb(Strength(nodes[i]), Token(Theme.AccentColor)));
                Dot(g, fill, places[i], radius);
            }
            else Ring(g, Token(Theme.ControlVeryHighColor), places[i], radius);
            if (i == chosen) Ring(g, Token(Theme.ForegroundColor), places[i], radius + 3);
        }

        Dot(g, page, center, 11);
        Dot(g, ink, center, 8);
        var you = g.MeasureString("You", Font);
        g.FillRectangle(page, center.X + 11, center.Y - you.Height / 2, you.Width + 2, you.Height);
        g.DrawString("You", Font, ink, center.X + 12, center.Y - you.Height / 2);

        if (chosen >= 0)
        {
            g.DrawString(Describe(chosen), Font, ink, 4, footer);
            return;
        }
        using var accent = new SolidBrush(Token(Theme.AccentColor));
        Dot(g, accent, new PointF(10, footer + 8), 5);
        g.DrawString("in contact", Font, muted, 20, footer);
        Ring(g, Token(Theme.ControlVeryHighColor), new PointF(100, footer + 8), 3);
        g.DrawString("heard of from another node", Font, muted, 108, footer);
    }

    /// <summary>How solid a node is drawn: full when it just wrote, fading while it stays quiet.</summary>
    private static int Strength(MeshNode node) =>
        (int)(255 - 150 * Math.Clamp((node.SecondsAgo - FreshSeconds) / (FadeSeconds - FreshSeconds), 0, 1));

    private static Color Token(SkiaSharp.SKColor color) => Color.FromArgb(color.Alpha, color.Red, color.Green, color.Blue);

    private static void Dot(Graphics g, Brush brush, PointF at, float radius) =>
        g.FillEllipse(brush, at.X - radius, at.Y - radius, radius * 2, radius * 2);

    private static void Ring(Graphics g, Color color, PointF at, float radius)
    {
        using var pen = new Pen(color, 1.5f);
        g.DrawEllipse(pen, at.X - radius, at.Y - radius, radius * 2, radius * 2);
    }
}
