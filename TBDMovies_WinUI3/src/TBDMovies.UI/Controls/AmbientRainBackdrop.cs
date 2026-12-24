using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using TBDMovies.UI.Helpers;
using Windows.UI;

namespace TBDMovies.UI.Controls;

/// <summary>
/// Pure GPU-composited "Kyoto Rain" ambient atmosphere control (rain streaks, warm corner
/// lantern glows, subtle puddle ripples, and slow sakura petals concentrated along outer
/// margins so central posters and text remain crisp and readable).
/// Runs exclusively on the Windows Composition thread with zero UI-thread timer overhead,
/// and automatically disables itself when reduced-motion is enabled or IsActive is false.
/// </summary>
public sealed class AmbientRainBackdrop : Grid
{
    private ContainerVisual? _rootVisual;
    private bool _isActive;
    private Vector2 _lastBuiltSize;

    public AmbientRainBackdrop()
    {
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        Loaded += (_, _) => RebuildIfNeeded();
        Unloaded += (_, _) => TearDownVisuals();
        SizeChanged += (_, _) => RebuildIfNeeded();
    }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (value)
            {
                RebuildIfNeeded(force: true);
            }
            else
            {
                TearDownVisuals();
            }
        }
    }

    private void RebuildIfNeeded(bool force = false)
    {
        if (!_isActive || !IsLoaded || !MotionHelper.IsMotionEnabled)
        {
            TearDownVisuals();
            return;
        }

        var width = (float)ActualWidth;
        var height = (float)ActualHeight;
        if (width < 200f || height < 200f)
        {
            return;
        }

        if (!force
            && _rootVisual is not null
            && MathF.Abs(width - _lastBuiltSize.X) < 40f
            && MathF.Abs(height - _lastBuiltSize.Y) < 40f)
        {
            return;
        }

        TearDownVisuals();
        BuildCompositionScene(width, height);
        _lastBuiltSize = new Vector2(width, height);
    }

    private void TearDownVisuals()
    {
        if (_rootVisual is null) return;
        try
        {
            ElementCompositionPreview.SetElementChildVisual(this, null);
            _rootVisual.Dispose();
        }
        catch
        {
            // Best-effort cleanup during window shutdown.
        }
        finally
        {
            _rootVisual = null;
            _lastBuiltSize = Vector2.Zero;
        }
    }

    private void BuildCompositionScene(float width, float height)
    {
        try
        {
            var hostVisual = ElementCompositionPreview.GetElementVisual(this);
            var compositor = hostVisual.Compositor;

            var root = compositor.CreateContainerVisual();
            root.Size = new Vector2(width, height);
            root.Clip = compositor.CreateInsetClip(0f, 0f, 0f, 0f);

            AddCornerLanternGlows(compositor, root, width, height);
            AddCornerPuddleRipples(compositor, root, width, height);
            AddRainLayers(compositor, root, width, height);
            AddSakuraPetals(compositor, root, width, height);

            ElementCompositionPreview.SetElementChildVisual(this, root);
            _rootVisual = root;
        }
        catch
        {
            // Composition atmosphere is strictly progressive enhancement.
        }
    }

    private static void AddCornerLanternGlows(Compositor compositor, ContainerVisual root, float width, float height)
    {
        var glows = new (float X, float Y, float Radius, float PeriodSec, float DelaySec, byte PeakAlpha)[]
        {
            (width * 0.08f, height * 0.14f, MathF.Min(width, height) * 0.34f, 4.9f, 0f, 36),
            (width * 0.92f, height * 0.14f, MathF.Min(width, height) * 0.34f, 5.8f, 1.9f, 34),
            (width * 0.10f, height * 0.88f, MathF.Min(width, height) * 0.24f, 6.4f, 0.8f, 22),
            (width * 0.90f, height * 0.88f, MathF.Min(width, height) * 0.24f, 5.3f, 2.7f, 22),
        };

        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0f), new Vector2(0.55f, 1f));

        foreach (var g in glows)
        {
            var brush = compositor.CreateRadialGradientBrush();
            brush.EllipseCenter = new Vector2(0.5f, 0.5f);
            brush.EllipseRadius = new Vector2(0.5f, 0.5f);
            brush.ColorStops.Add(compositor.CreateColorGradientStop(0.0f, Color.FromArgb(g.PeakAlpha, 255, 217, 150)));
            brush.ColorStops.Add(compositor.CreateColorGradientStop(0.38f, Color.FromArgb((byte)(g.PeakAlpha / 2), 240, 156, 62)));
            brush.ColorStops.Add(compositor.CreateColorGradientStop(1.0f, Color.FromArgb(0, 13, 16, 24)));

            var sprite = compositor.CreateSpriteVisual();
            var diameter = g.Radius * 2f;
            sprite.Size = new Vector2(diameter, diameter);
            sprite.Offset = new Vector3(g.X - g.Radius, g.Y - g.Radius, 0f);
            sprite.Brush = brush;

            var flicker = compositor.CreateScalarKeyFrameAnimation();
            flicker.InsertKeyFrame(0.0f, 0.86f);
            flicker.InsertKeyFrame(0.32f, 1.0f, ease);
            flicker.InsertKeyFrame(0.65f, 0.78f, ease);
            flicker.InsertKeyFrame(1.0f, 0.86f, ease);
            flicker.Duration = TimeSpan.FromSeconds(g.PeriodSec);
            flicker.DelayTime = TimeSpan.FromSeconds(g.DelaySec);
            flicker.IterationBehavior = AnimationIterationBehavior.Forever;

            sprite.StartAnimation("Opacity", flicker);
            root.Children.InsertAtTop(sprite);
        }
    }

    private static void AddCornerPuddleRipples(Compositor compositor, ContainerVisual root, float width, float height)
    {
        var ripples = new (float X, float Y, float Rx, float Ry, Color Stroke, float PeriodSec, float DelaySec)[]
        {
            (width * 0.09f, height * 0.89f, 40f, 10f, Color.FromArgb(110, 245, 184, 105), 4.1f, 0.0f),
            (width * 0.14f, height * 0.93f, 48f, 12f, Color.FromArgb(95, 148, 180, 224), 4.6f, 1.5f),
            (width * 0.91f, height * 0.89f, 40f, 10f, Color.FromArgb(110, 245, 184, 105), 4.3f, 0.9f),
            (width * 0.86f, height * 0.93f, 46f, 12f, Color.FromArgb(95, 243, 180, 196), 4.8f, 2.4f),
        };

        var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.15f, 0.85f), new Vector2(0.35f, 1f));

        foreach (var r in ripples)
        {
            var ellipse = compositor.CreateEllipseGeometry();
            ellipse.Center = new Vector2(r.Rx, r.Ry);
            ellipse.Radius = new Vector2(r.Rx, r.Ry);

            var shape = compositor.CreateSpriteShape(ellipse);
            shape.StrokeBrush = compositor.CreateColorBrush(r.Stroke);
            shape.StrokeThickness = 1.3f;

            var shapeVisual = compositor.CreateShapeVisual();
            shapeVisual.Size = new Vector2(r.Rx * 2f, r.Ry * 2f);
            shapeVisual.CenterPoint = new Vector3(r.Rx, r.Ry, 0f);
            shapeVisual.Offset = new Vector3(r.X - r.Rx, r.Y - r.Ry, 0f);
            shapeVisual.Shapes.Add(shape);

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(0.0f, new Vector3(0.22f, 0.22f, 1f));
            scaleAnim.InsertKeyFrame(1.0f, new Vector3(1.48f, 1.48f, 1f), easeOut);
            scaleAnim.Duration = TimeSpan.FromSeconds(r.PeriodSec);
            scaleAnim.DelayTime = TimeSpan.FromSeconds(r.DelaySec);
            scaleAnim.IterationBehavior = AnimationIterationBehavior.Forever;

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0.0f, 0.0f);
            opacityAnim.InsertKeyFrame(0.16f, 0.50f);
            opacityAnim.InsertKeyFrame(1.0f, 0.0f, easeOut);
            opacityAnim.Duration = TimeSpan.FromSeconds(r.PeriodSec);
            opacityAnim.DelayTime = TimeSpan.FromSeconds(r.DelaySec);
            opacityAnim.IterationBehavior = AnimationIterationBehavior.Forever;

            shapeVisual.StartAnimation("Scale", scaleAnim);
            shapeVisual.StartAnimation("Opacity", opacityAnim);
            root.Children.InsertAtTop(shapeVisual);
        }
    }

    private static void AddRainLayers(Compositor compositor, ContainerVisual root, float width, float height)
    {
        var coolBrush = CreateRainBrush(compositor, Color.FromArgb(0, 185, 208, 239), Color.FromArgb(88, 185, 208, 239), Color.FromArgb(16, 227, 238, 255));
        var warmBrush = CreateRainBrush(compositor, Color.FromArgb(0, 245, 184, 105), Color.FromArgb(96, 245, 184, 105), Color.FromArgb(20, 255, 225, 176));
        var softBrush = CreateRainBrush(compositor, Color.FromArgb(0, 185, 208, 239), Color.FromArgb(52, 185, 208, 239), Color.FromArgb(10, 227, 238, 255));

        var linear = compositor.CreateLinearEasingFunction();

        // Concentrated along outer margins (0.03..0.22 and 0.78..0.97) plus 2 whisper-soft inner streaks
        var drops = new (float XRatio, float Length, float Thickness, float DurationSec, float DelaySec, CompositionLinearGradientBrush Brush)[]
        {
            (0.04f, 92f, 1.3f, 1.55f, 0.10f, coolBrush),
            (0.08f, 84f, 1.3f, 2.05f, 0.75f, warmBrush),
            (0.13f, 96f, 1.2f, 1.70f, 1.35f, coolBrush),
            (0.18f, 76f, 1.0f, 2.45f, 0.40f, softBrush),
            (0.23f, 70f, 0.9f, 2.75f, 1.90f, softBrush),
            (0.77f, 70f, 0.9f, 2.80f, 0.55f, softBrush),
            (0.82f, 78f, 1.0f, 2.35f, 1.60f, softBrush),
            (0.87f, 96f, 1.2f, 1.65f, 0.25f, coolBrush),
            (0.92f, 86f, 1.3f, 2.10f, 1.05f, warmBrush),
            (0.96f, 92f, 1.3f, 1.50f, 1.45f, coolBrush),
            (0.06f, 82f, 1.1f, 2.25f, 1.85f, coolBrush),
            (0.15f, 80f, 1.2f, 1.95f, 0.95f, warmBrush),
            (0.85f, 80f, 1.2f, 1.90f, 0.60f, warmBrush),
            (0.94f, 84f, 1.1f, 2.20f, 1.70f, coolBrush),
        };

        var travelY = height + 220f;
        var driftX = -76f;

        foreach (var d in drops)
        {
            var sprite = compositor.CreateSpriteVisual();
            sprite.Size = new Vector2(d.Thickness, d.Length);
            sprite.Brush = d.Brush;
            sprite.RotationAngleInDegrees = 6.5f;

            var startX = width * d.XRatio + 28f;
            var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
            offsetAnim.InsertKeyFrame(0.0f, new Vector3(startX, -140f, 0f));
            offsetAnim.InsertKeyFrame(1.0f, new Vector3(startX + driftX, travelY - 140f, 0f), linear);
            offsetAnim.Duration = TimeSpan.FromSeconds(d.DurationSec);
            offsetAnim.DelayTime = TimeSpan.FromSeconds(d.DelaySec);
            offsetAnim.IterationBehavior = AnimationIterationBehavior.Forever;

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0.0f, 0.0f);
            opacityAnim.InsertKeyFrame(0.12f, 0.72f);
            opacityAnim.InsertKeyFrame(0.88f, 0.72f);
            opacityAnim.InsertKeyFrame(1.0f, 0.0f);
            opacityAnim.Duration = TimeSpan.FromSeconds(d.DurationSec);
            opacityAnim.DelayTime = TimeSpan.FromSeconds(d.DelaySec);
            opacityAnim.IterationBehavior = AnimationIterationBehavior.Forever;

            sprite.StartAnimation("Offset", offsetAnim);
            sprite.StartAnimation("Opacity", opacityAnim);
            root.Children.InsertAtTop(sprite);
        }
    }

    private static void AddSakuraPetals(Compositor compositor, ContainerVisual root, float width, float height)
    {
        var petalColors = new[]
        {
            Color.FromArgb(165, 243, 180, 196),
            Color.FromArgb(145, 248, 207, 217),
            Color.FromArgb(150, 233, 156, 179),
        };

        var linear = compositor.CreateLinearEasingFunction();
        var petals = new (float XRatio, float DurationSec, float DelaySec, float SpinDeg, int ColorIdx)[]
        {
            (0.16f, 13.0f, 0.5f, 320f, 0),
            (0.24f, 15.0f, 5.2f, -290f, 1),
            (0.84f, 13.8f, 2.1f, 340f, 2),
            (0.92f, 14.6f, 7.4f, -310f, 0),
            (0.76f, 16.0f, 10.5f, 280f, 1),
            (0.11f, 14.2f, 9.1f, -330f, 2),
        };

        foreach (var p in petals)
        {
            var ellipse = compositor.CreateEllipseGeometry();
            ellipse.Center = new Vector2(4.5f, 3.0f);
            ellipse.Radius = new Vector2(4.5f, 2.6f);

            var shape = compositor.CreateSpriteShape(ellipse);
            shape.FillBrush = compositor.CreateColorBrush(petalColors[p.ColorIdx]);

            var petalVisual = compositor.CreateShapeVisual();
            petalVisual.Size = new Vector2(9f, 6f);
            petalVisual.CenterPoint = new Vector3(4.5f, 3f, 0f);
            petalVisual.Shapes.Add(shape);

            var startX = width * p.XRatio;
            var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
            offsetAnim.InsertKeyFrame(0.0f, new Vector3(startX, -30f, 0f));
            offsetAnim.InsertKeyFrame(0.5f, new Vector3(startX - 70f, height * 0.48f, 0f), linear);
            offsetAnim.InsertKeyFrame(1.0f, new Vector3(startX - 165f, height + 30f, 0f), linear);
            offsetAnim.Duration = TimeSpan.FromSeconds(p.DurationSec);
            offsetAnim.DelayTime = TimeSpan.FromSeconds(p.DelaySec);
            offsetAnim.IterationBehavior = AnimationIterationBehavior.Forever;

            var rotAnim = compositor.CreateScalarKeyFrameAnimation();
            rotAnim.InsertKeyFrame(0.0f, 0f);
            rotAnim.InsertKeyFrame(1.0f, p.SpinDeg, linear);
            rotAnim.Duration = TimeSpan.FromSeconds(p.DurationSec);
            rotAnim.DelayTime = TimeSpan.FromSeconds(p.DelaySec);
            rotAnim.IterationBehavior = AnimationIterationBehavior.Forever;

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0.0f, 0.0f);
            opacityAnim.InsertKeyFrame(0.12f, 0.68f);
            opacityAnim.InsertKeyFrame(0.84f, 0.56f);
            opacityAnim.InsertKeyFrame(1.0f, 0.0f);
            opacityAnim.Duration = TimeSpan.FromSeconds(p.DurationSec);
            opacityAnim.DelayTime = TimeSpan.FromSeconds(p.DelaySec);
            opacityAnim.IterationBehavior = AnimationIterationBehavior.Forever;

            petalVisual.StartAnimation("Offset", offsetAnim);
            petalVisual.StartAnimation("RotationAngleInDegrees", rotAnim);
            petalVisual.StartAnimation("Opacity", opacityAnim);
            root.Children.InsertAtTop(petalVisual);
        }
    }

    private static CompositionLinearGradientBrush CreateRainBrush(
        Compositor compositor,
        Color top,
        Color mid,
        Color bottom)
    {
        var brush = compositor.CreateLinearGradientBrush();
        brush.StartPoint = new Vector2(0f, 0f);
        brush.EndPoint = new Vector2(0f, 1f);
        brush.ColorStops.Add(compositor.CreateColorGradientStop(0.0f, top));
        brush.ColorStops.Add(compositor.CreateColorGradientStop(0.65f, mid));
        brush.ColorStops.Add(compositor.CreateColorGradientStop(1.0f, bottom));
        return brush;
    }
}
