using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PerformanceMonitorTray;

/// <summary>A pill toggle switch drawn by hand, so it matches the palette.</summary>
internal sealed class ToggleSwitch : Control
{
    private bool _checked;
    private bool _hover;

    public event EventHandler CheckedChanged;

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value)
            {
                return;
            }

            _checked = value;
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public ToggleSwitch()
    {
        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.SupportsTransparentBackColor,
            true);

        Size = new Size(42, 22);
        Cursor = Cursors.Hand;
        BackColor = Color.Transparent;
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        Checked = !Checked;
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hover = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = false;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;

        Rectangle track = new(0, 0, Width - 1, Height - 1);
        Color trackColor = Checked
            ? (_hover ? Theme.AccentHover : Theme.Accent)
            : (_hover ? Theme.SurfaceHover : Theme.Border);

        Theme.Fill(graphics, track, Height / 2, trackColor);

        int knobSize = Height - 6;
        int knobX = Checked ? Width - knobSize - 3 : 3;

        using SolidBrush knob = new(Checked ? Theme.Background : Theme.Text);
        graphics.FillEllipse(knob, knobX, 3, knobSize, knobSize);
    }
}

/// <summary>A flat button with an optional accent fill.</summary>
internal sealed class FlatButton : Control
{
    private bool _hover;
    private bool _pressed;

    public bool Accent { get; set; }

    public FlatButton()
    {
        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.SupportsTransparentBackColor,
            true);

        Size = new Size(88, 34);
        Cursor = Cursors.Hand;
        Font = Theme.Body;
        BackColor = Color.Transparent;
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hover = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = false;
        _pressed = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        _pressed = true;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _pressed = false;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;

        Rectangle bounds = new(0, 0, Width - 1, Height - 1);

        Color fill;
        Color textColor;

        if (Accent)
        {
            fill = _pressed ? Theme.Accent : (_hover ? Theme.AccentHover : Theme.Accent);
            textColor = Theme.AccentText;
        }
        else
        {
            fill = _pressed ? Theme.SurfacePressed : (_hover ? Theme.SurfaceHover : Theme.Surface);
            textColor = Theme.Text;
        }

        Theme.Fill(graphics, bounds, 7, fill);

        if (!Accent)
        {
            Theme.Stroke(graphics, bounds, 7, Theme.Border);
        }

        TextRenderer.DrawText(
            graphics,
            Text,
            Font,
            bounds,
            textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }
}

/// <summary>A dark port field with a focus ring.</summary>
internal sealed class PortBox : Control
{
    private readonly TextBox _box;

    public PortBox()
    {
        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer,
            true);

        Size = new Size(100, 34);
        BackColor = Theme.Background;

        _box = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            Font = Theme.Body,
            MaxLength = 5,
            TextAlign = HorizontalAlignment.Left,
        };

        _box.KeyPress += OnBoxKeyPress;
        _box.Enter += (_, _) => Invalidate();
        _box.Leave += (_, _) => Invalidate();

        Controls.Add(_box);
    }

    public int Value
    {
        get => int.TryParse(_box.Text, out int value) ? value : 0;
        set => _box.Text = value.ToString();
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        _box.Focus();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Reposition();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        Reposition();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;

        Rectangle bounds = new(0, 0, Width - 1, Height - 1);
        Theme.Fill(graphics, bounds, 7, Theme.Surface);
        Theme.Stroke(graphics, bounds, 7, _box.Focused ? Theme.Accent : Theme.Border);

        base.OnPaint(e);
    }

    private void Reposition()
    {
        // The base Control constructor can raise resize before the text box
        // field is assigned.
        if (_box == null)
        {
            return;
        }

        int height = _box.PreferredHeight;
        _box.SetBounds(11, (Height - height) / 2, Width - 22, height);
    }

    private static void OnBoxKeyPress(object sender, KeyPressEventArgs e)
    {
        if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar))
        {
            e.Handled = true;
        }
    }
}

/// <summary>A panel that paints a rounded surface and border.</summary>
internal sealed class RoundedPanel : Panel
{
    public int Radius { get; set; } = 8;

    public RoundedPanel()
    {
        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer,
            true);

        BackColor = Theme.Background;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics graphics = e.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;

        Rectangle bounds = new(0, 0, Width - 1, Height - 1);
        Theme.Fill(graphics, bounds, Radius, Theme.Surface);
        Theme.Stroke(graphics, bounds, Radius, Theme.Border);

        base.OnPaint(e);
    }
}

/// <summary>Small factories that keep forms free of repeated setup.</summary>
internal static class Ui
{
    public static Label Label(string text, Font font, Color color, int x, int y)
        => new()
        {
            Text = text,
            Font = font,
            ForeColor = color,
            AutoSize = true,
            BackColor = Color.Transparent,
            Location = new Point(x, y),
        };

    public static Label Heading(string text, int x, int y)
        => Label(text.ToUpperInvariant(), Theme.Section, Theme.Muted, x, y);

    public static Panel Divider(int x, int y, int width)
        => new()
        {
            BackColor = Theme.Border,
            Location = new Point(x, y),
            Size = new Size(width, 1),
        };
}
