using SkiaSharp;
using ScottPlot;
using ScottPlot.Plottables.Interactive;

namespace SysPwrMon.Pages;

/// <summary>
/// Selection band with visible resize grips.
///
/// ScottPlot 5.1.59's InteractiveHorizontalSpan is already edge-resizable:
/// the plot's handle hit test uses a 10-pixel radius around the pointer
/// (Plot.GetInteractiveHandle default), and the base's Handles (Edge1/
/// Body/Edge2) drive MoveHandle. But the edges render as 2px lines with no
/// other affordance, so the band was movable in practice, never resized.
///
/// Architectural choice: keep the vendor's hit test and gesture pipeline
/// entirely (a pressed handle takes exclusive interaction control, which
/// already suppresses click-drag pan — no gesture conflict) and add only
/// the missing visual affordance: grip bars at each edge's midpoint. No
/// mouse handling here — nothing to desync from ScottPlot's state.
///
/// Structural constraint: the grip pixels must stay under the native 10px
/// hit radius so a click on the grip lands inside the vendor's edge zone;
/// do not draw grips wider than ~12px without moving to custom hit tests.
/// </summary>
public sealed class ResizableHorizontalSpan : InteractiveHorizontalSpan
{
    /// <summary>
    /// Grip fill color; set by the owner (page) to match the band.
    /// A default keeps the class rendering sensibly standalone.
    /// </summary>
    public Color GripColor { get; set; } = Color.FromHex("#FFB74D");

    public ResizableHorizontalSpan(double x1, double x2)
    {
        // The base class has no constructor; X1/X2 are public and settable.
        X1 = x1;
        X2 = x2;
    }

    /// <summary>
    /// Draw visible grip bars at each edge's vertical midpoint — the
    /// affordance that says "drag me" without a tooltip. Base render
    /// (fill + edge lines) runs first so the grips overlay it.
    /// </summary>
    public override void Render(RenderPack rp)
    {
        base.Render(rp);

        float midY = (rp.DataRect.Top + rp.DataRect.Bottom) / 2;
        foreach (float x in new[] { Axes.GetPixelX(X1), Axes.GetPixelX(X2) })
        {
            SKRect grip = new(x - 3, midY - 14, x + 3, midY + 14);
            using (SKPaint fill = new() { Color = GripColor.ToSKColor(), Style = SKPaintStyle.Fill })
                rp.Canvas.DrawRoundRect(grip, 2, 2, fill);
            using (SKPaint border = new() { Color = Color.FromHex("#F57F17").ToSKColor(), Style = SKPaintStyle.Stroke, StrokeWidth = 1 })
                rp.Canvas.DrawRoundRect(grip, 2, 2, border);
        }
    }
}
