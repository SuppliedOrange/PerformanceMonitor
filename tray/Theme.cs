using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace PerformanceMonitorTray;

/// <summary>
/// Colour and font tokens for the tray UI. One palette, one type scale, so the
/// settings and HWiNFO panels look like parts of the same application.
/// </summary>
internal static class Theme
{
    public static readonly Color Background = Color.FromArgb(14, 17, 22);
    public static readonly Color Surface = Color.FromArgb(21, 26, 33);
    public static readonly Color SurfaceHover = Color.FromArgb(29, 36, 45);
    public static readonly Color SurfacePressed = Color.FromArgb(36, 44, 55);
    public static readonly Color Border = Color.FromArgb(42, 52, 65);
    public static readonly Color Text = Color.FromArgb(230, 237, 243);
    public static readonly Color Muted = Color.FromArgb(139, 148, 158);
    public static readonly Color Accent = Color.FromArgb(69, 224, 200);
    public static readonly Color AccentHover = Color.FromArgb(94, 235, 214);
    public static readonly Color AccentText = Color.FromArgb(8, 18, 16);
    public static readonly Color Danger = Color.FromArgb(248, 81, 73);

    public static readonly Font Title = new("Segoe UI Semibold", 11.5f);
    public static readonly Font Heading = new("Segoe UI Semibold", 9.5f);
    public static readonly Font Body = new("Segoe UI", 9f);
    public static readonly Font BodyStrong = new("Segoe UI Semibold", 9f);
    public static readonly Font Small = new("Segoe UI", 8f);
    public static readonly Font Section = new("Segoe UI Semibold", 7.5f);

    /// <summary>Builds a rounded rectangle path.</summary>
    public static GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        int diameter = radius * 2;
        GraphicsPath path = new();

        if (radius <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }

        Rectangle arc = new(bounds.X, bounds.Y, diameter, diameter);
        path.AddArc(arc, 180, 90);
        arc.X = bounds.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = bounds.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = bounds.X;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();

        return path;
    }

    /// <summary>Fills a rounded rectangle.</summary>
    public static void Fill(Graphics graphics, Rectangle bounds, int radius, Color color)
    {
        using GraphicsPath path = Rounded(bounds, radius);
        using SolidBrush brush = new(color);
        graphics.FillPath(brush, path);
    }

    /// <summary>Strokes a rounded rectangle.</summary>
    public static void Stroke(Graphics graphics, Rectangle bounds, int radius, Color color)
    {
        using GraphicsPath path = Rounded(bounds, radius);
        using Pen pen = new(color);
        graphics.DrawPath(pen, path);
    }

    /// <summary>Draws a small uppercase section label.</summary>
    public static void DrawSection(Graphics graphics, string text, int x, int y)
    {
        using SolidBrush brush = new(Muted);
        graphics.DrawString(text.ToUpperInvariant(), Section, brush, x, y);
    }
}
