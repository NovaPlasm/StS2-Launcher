using System;
using Godot;

namespace STS2Mobile.Launcher.Components;

// Sizes full-screen launcher controls, which are built for one viewport size but must
// survive fold, unfold and split-screen resizes.
public static class ViewportFit
{
    // The tallest launcher page needs about this many unscaled units.
    private const float MinHeightUnits = 480f;
    private const float WidthUnits = 960f;

    public static float ScaleFor(Vector2 viewport) =>
        Math.Min(Math.Max(viewport.X, viewport.Y) / WidthUnits, viewport.Y / MinHeightUnits);

    // Font and margin sizes are baked in at builtScale, so a resize is applied as a
    // transform on the root, with its size adjusted to still cover the viewport.
    public static void Apply(Control root, float builtScale, Vector2 viewport)
    {
        var ratio = ScaleFor(viewport) / builtScale;
        root.Scale = new Vector2(ratio, ratio);
        root.Position = Vector2.Zero;
        root.Size = viewport / ratio;
    }
}
