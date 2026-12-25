using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using TBDMovies.UI.Helpers;
using Windows.UI;

namespace TBDMovies.UI.Controls;

/// <summary>
/// Pure GPU-composited "Kyoto Rain" ambient atmosphere control inspired by the
/// Kyoto Rain margin scene: dark upper corner eaves, swaying flickering paper lanterns
/// with warm amber halos, corner sakura branches with blossoms, angled falling rain,
/// lower corner puddle glows + expanding ripples, and slow drifting sakura petals.
/// All elements stay framed along the outer margins so central posters and text remain crisp.
/// </summary>
public sealed class AmbientRainBackdrop : Grid
{
    private ContainerVisual? _rootVisual;
    private bool _isActive;
    private bool _isRightToLeft;
    private Vector2 _lastBuiltSize;

    public AmbientRainBackdrop()
    {
        IsHitTestVisible = false;
        FlowDirection = FlowDirection.LeftToRight;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        Loaded += (_, _) => RebuildIfNeeded();
        Unloaded += (_, _) => TearDownVisuals();
        SizeChanged += (_, _) => RebuildIfNeeded();
    }

    public bool IsRightToLeft
    {
        get => _isRightToLeft;
        set
        {
            if (_isRightToLeft == value) return;
            _isRightToLeft = value;
            RebuildIfNeeded(force: true);
        }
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
        var rootVisual = _rootVisual;
        _rootVisual = null;
        _lastBuiltSize = Vector2.Zero;
        try
        {
            ElementCompositionPreview.SetElementChildVisual(this, null);
            rootVisual.Children.RemoveAll();
        }
        catch
        {
            // Best-effort cleanup during window shutdown.
        }
        try
        {
            // Separate try: a RemoveAll failure must not skip Dispose.
            rootVisual.Dispose();
        }
        catch
        {
            // Best-effort cleanup during window shutdown.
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

            // Keep lanterns, eaves, and sakura branch strictly on the non-title side:
            // English (LTR) -> right margin only; Arabic (RTL) -> left margin only.
            var lanternOnRight = !_isRightToLeft;

            AddCornerEaves(compositor, root, width, lanternOnRight);
            AddCornerSakuraBranches(compositor, root, width, lanternOnRight);
            AddHangingLanterns(compositor, root, width, lanternOnRight);
            AddCornerPuddleGlowsAndRipples(compositor, root, width, height, lanternOnRight);
            AddRainLayers(compositor, root, width, height, lanternOnRight);
            AddSakuraPetals(compositor, root, width, height, lanternOnRight);

            ElementCompositionPreview.SetElementChildVisual(this, root);
            _rootVisual = root;
        }
        catch
        {
            // Composition atmosphere is strictly progressive enhancement.
        }
    }

    private static void AddCornerEaves(Compositor compositor, ContainerVisual root, float width, bool isRight)
    {
        var eaveWidth = MathF.Min(260f, width * 0.20f);
        var eaveHeight = 88f;

        // Subtle dark corner eave framing the hanging lanterns on the non-title side only
        AddCornerEaveShape(compositor, root, isRight: isRight, eaveWidth, eaveHeight, width);
    }

    private static void AddCornerEaveShape(
        Compositor compositor,
        ContainerVisual root,
        bool isRight,
        float eaveWidth,
        float eaveHeight,
        float totalWidth)
    {
        var visual = compositor.CreateShapeVisual();
        visual.Size = new Vector2(eaveWidth, eaveHeight);
        visual.Offset = new Vector3(isRight ? totalWidth - eaveWidth : 0f, 0f, 0f);

        // Build a subtle stepped/curved silhouette with layered ellipses/rectangles (pure Composition, no Win2D dependency)
        var mainEllipse = compositor.CreateEllipseGeometry();
        mainEllipse.Center = new Vector2(isRight ? eaveWidth : 0f, -12f);
        mainEllipse.Radius = new Vector2(eaveWidth * 0.96f, eaveHeight * 0.92f);

        var eaveShape = compositor.CreateSpriteShape(mainEllipse);
        eaveShape.FillBrush = compositor.CreateColorBrush(Color.FromArgb(165, 7, 9, 16));

        var rimEllipse = compositor.CreateEllipseGeometry();
        rimEllipse.Center = new Vector2(isRight ? eaveWidth : 0f, -8f);
        rimEllipse.Radius = new Vector2(eaveWidth * 0.96f, eaveHeight * 0.92f);

        var rimShape = compositor.CreateSpriteShape(rimEllipse);
        rimShape.StrokeBrush = compositor.CreateColorBrush(Color.FromArgb(75, 42, 48, 72));
        rimShape.StrokeThickness = 1.5f;

        visual.Shapes.Add(eaveShape);
        visual.Shapes.Add(rimShape);
        root.Children.InsertAtTop(visual);
    }

    private static void AddCornerSakuraBranches(Compositor compositor, ContainerVisual root, float width, bool isRight)
    {
        // Delicate curved sakura branch with soft pink blossom clusters on the lantern side only
        AddSakuraBranch(compositor, root, isRight: isRight, totalWidth: width);
    }

    private static void AddSakuraBranch(Compositor compositor, ContainerVisual root, bool isRight, float totalWidth)
    {
        var branchW = 240f;
        var branchH = 110f;
        var visual = compositor.CreateShapeVisual();
        visual.Size = new Vector2(branchW, branchH);
        visual.Offset = new Vector3(isRight ? totalWidth - branchW : 0f, 128f, 0f);

        float X(float lx) => isRight ? branchW - lx : lx;

        // Subtle branch segments
        var branchBrush = compositor.CreateColorBrush(Color.FromArgb(175, 28, 23, 36));
        var segs = new (float X1, float Y1, float X2, float Y2, float Thick)[]
        {
            (0f, 22f, 88f, 38f, 4.2f),
            (86f, 38f, 162f, 58f, 3.2f),
            (160f, 58f, 220f, 66f, 2.2f),
        };
        foreach (var s in segs)
        {
            var line = compositor.CreateLineGeometry();
            line.Start = new Vector2(X(s.X1), s.Y1);
            line.End = new Vector2(X(s.X2), s.Y2);
            var shape = compositor.CreateSpriteShape(line);
            shape.StrokeBrush = branchBrush;
            shape.StrokeThickness = s.Thick;
            shape.StrokeStartCap = CompositionStrokeCap.Round;
            shape.StrokeEndCap = CompositionStrokeCap.Round;
            visual.Shapes.Add(shape);
        }

        // Blossom clusters matching Kyoto Rain pink palette (#F3B4C4 & #FFDBE6)
        var pinkBrush = compositor.CreateColorBrush(Color.FromArgb(148, 243, 180, 196));
        var lightPinkBrush = compositor.CreateColorBrush(Color.FromArgb(120, 255, 219, 230));
        var blossoms = new (float Bx, float By, float R, bool Light)[]
        {
            (72f, 34f, 6.5f, false),
            (84f, 42f, 4.8f, true),
            (132f, 52f, 6.0f, false),
            (144f, 58f, 4.5f, true),
            (196f, 63f, 5.8f, false),
            (207f, 68f, 4.2f, true),
        };
        foreach (var b in blossoms)
        {
            var circle = compositor.CreateEllipseGeometry();
            circle.Center = new Vector2(X(b.Bx), b.By);
            circle.Radius = new Vector2(b.R, b.R);
            var shape = compositor.CreateSpriteShape(circle);
            shape.FillBrush = b.Light ? lightPinkBrush : pinkBrush;
            visual.Shapes.Add(shape);
        }

        root.Children.InsertAtTop(visual);
    }

    private static void AddHangingLanterns(Compositor compositor, ContainerVisual root, float width, bool isRight)
    {
        // 2 swaying lanterns tucked cleanly along the non-title outer margin so headings and
        // primary header buttons remain effortless to read in both English (LTR) and Arabic (RTL).
        var outerOffset = MathF.Max(54f, width * 0.045f);
        var innerOffset = MathF.Max(124f, width * 0.102f);

        float XFromEdge(float offset) => isRight ? width - offset : offset;

        var lanterns = new (float X, float Y, float Scale, float SwayPeriod, float FlickerPeriod, float Delay)[]
        {
            (XFromEdge(outerOffset), 76f, 0.94f, 8.3f, 5.4f, 0.6f),
            (XFromEdge(innerOffset), 64f, 0.70f, 9.2f, 4.7f, 2.3f),
        };

        foreach (var l in lanterns)
        {
            AddSingleLantern(compositor, root, l.X, l.Y, l.Scale, l.SwayPeriod, l.FlickerPeriod, l.Delay);
        }
    }

    private static void AddSingleLantern(
        Compositor compositor,
        ContainerVisual root,
        float anchorX,
        float anchorY,
        float scale,
        float swayPeriodSec,
        float flickerPeriodSec,
        float delaySec)
    {
        var easeInOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.45f, 0f), new Vector2(0.55f, 1f));

        // Outer container for flicker opacity + pendulum pivot at top wire (0, 0)
        var lanternRoot = compositor.CreateContainerVisual();
        lanternRoot.Offset = new Vector3(anchorX, anchorY, 0f);
        lanternRoot.Scale = new Vector3(scale, scale, 1f);
        lanternRoot.CenterPoint = Vector3.Zero;

        // 1. Soft atmospheric amber radial halo behind lantern (kept gentle for UI contrast)
        var haloRadius = 78f;
        var haloBrush = compositor.CreateRadialGradientBrush();
        haloBrush.EllipseCenter = new Vector2(0.5f, 0.5f);
        haloBrush.EllipseRadius = new Vector2(0.5f, 0.5f);
        haloBrush.ColorStops.Add(compositor.CreateColorGradientStop(0.0f, Color.FromArgb(84, 255, 217, 150)));
        haloBrush.ColorStops.Add(compositor.CreateColorGradientStop(0.35f, Color.FromArgb(36, 240, 156, 62)));
        haloBrush.ColorStops.Add(compositor.CreateColorGradientStop(0.70f, Color.FromArgb(10, 217, 114, 40)));
        haloBrush.ColorStops.Add(compositor.CreateColorGradientStop(1.0f, Color.FromArgb(0, 13, 16, 24)));

        var haloSprite = compositor.CreateSpriteVisual();
        haloSprite.Size = new Vector2(haloRadius * 2f, haloRadius * 2f);
        haloSprite.Offset = new Vector3(-haloRadius, 28f - haloRadius, 0f);
        haloSprite.Brush = haloBrush;
        lanternRoot.Children.InsertAtBottom(haloSprite);

        // 2. Vector paper lantern body (string + caps + glowing amber oval + ribs + core + tassel)
        var shapeVisual = compositor.CreateShapeVisual();
        shapeVisual.Size = new Vector2(44f, 96f);
        shapeVisual.Offset = new Vector3(-22f, -24f, 0f);
        const float cx = 22f;

        // Hanging string
        var stringGeom = compositor.CreateLineGeometry();
        stringGeom.Start = new Vector2(cx, 0f);
        stringGeom.End = new Vector2(cx, 24f);
        var stringShape = compositor.CreateSpriteShape(stringGeom);
        stringShape.StrokeBrush = compositor.CreateColorBrush(Color.FromArgb(215, 27, 21, 26));
        stringShape.StrokeThickness = 2.0f;
        shapeVisual.Shapes.Add(stringShape);

        // Paper body oval with warm vertical gradient (#FFDFA3 -> #F5A542 -> #C96520)
        var bodyBrush = compositor.CreateLinearGradientBrush();
        bodyBrush.StartPoint = new Vector2(0.5f, 0f);
        bodyBrush.EndPoint = new Vector2(0.5f, 1f);
        bodyBrush.ColorStops.Add(compositor.CreateColorGradientStop(0.0f, Color.FromArgb(238, 255, 223, 163)));
        bodyBrush.ColorStops.Add(compositor.CreateColorGradientStop(0.5f, Color.FromArgb(235, 245, 165, 66)));
        bodyBrush.ColorStops.Add(compositor.CreateColorGradientStop(1.0f, Color.FromArgb(230, 201, 101, 32)));

        var bodyEllipse = compositor.CreateEllipseGeometry();
        bodyEllipse.Center = new Vector2(cx, 50f);
        bodyEllipse.Radius = new Vector2(17f, 23f);
        var bodyShape = compositor.CreateSpriteShape(bodyEllipse);
        bodyShape.FillBrush = bodyBrush;
        shapeVisual.Shapes.Add(bodyShape);

        // Warm glowing inner core
        var coreEllipse = compositor.CreateEllipseGeometry();
        coreEllipse.Center = new Vector2(cx, 50f);
        coreEllipse.Radius = new Vector2(7f, 12f);
        var coreShape = compositor.CreateSpriteShape(coreEllipse);
        coreShape.FillBrush = compositor.CreateColorBrush(Color.FromArgb(108, 255, 241, 204));
        shapeVisual.Shapes.Add(coreShape);

        // Subtle horizontal lantern ribs
        var ribBrush = compositor.CreateColorBrush(Color.FromArgb(85, 138, 60, 20));
        foreach (var (ry, rw) in new[] { (38f, 14f), (46f, 16.5f), (54f, 16.5f), (62f, 14f) })
        {
            var rib = compositor.CreateLineGeometry();
            rib.Start = new Vector2(cx - rw, ry);
            rib.End = new Vector2(cx + rw, ry);
            var ribShape = compositor.CreateSpriteShape(rib);
            ribShape.StrokeBrush = ribBrush;
            ribShape.StrokeThickness = 1.0f;
            shapeVisual.Shapes.Add(ribShape);
        }

        // Top & bottom dark wooden caps
        var capBrush = compositor.CreateColorBrush(Color.FromArgb(240, 24, 18, 23));
        var topCap = compositor.CreateRoundedRectangleGeometry();
        topCap.Offset = new Vector2(cx - 10f, 24f);
        topCap.Size = new Vector2(20f, 5f);
        topCap.CornerRadius = new Vector2(2f, 2f);
        var topCapShape = compositor.CreateSpriteShape(topCap);
        topCapShape.FillBrush = capBrush;
        shapeVisual.Shapes.Add(topCapShape);

        var botCap = compositor.CreateRoundedRectangleGeometry();
        botCap.Offset = new Vector2(cx - 9f, 71f);
        botCap.Size = new Vector2(18f, 5f);
        botCap.CornerRadius = new Vector2(2f, 2f);
        var botCapShape = compositor.CreateSpriteShape(botCap);
        botCapShape.FillBrush = capBrush;
        shapeVisual.Shapes.Add(botCapShape);

        // Bottom tassel
        var tassel = compositor.CreateLineGeometry();
        tassel.Start = new Vector2(cx, 76f);
        tassel.End = new Vector2(cx, 88f);
        var tasselShape = compositor.CreateSpriteShape(tassel);
        tasselShape.StrokeBrush = compositor.CreateColorBrush(Color.FromArgb(185, 184, 99, 39));
        tasselShape.StrokeThickness = 1.5f;
        shapeVisual.Shapes.Add(tasselShape);

        lanternRoot.Children.InsertAtTop(shapeVisual);

        // Gentle pendulum sway (-1.6 deg <-> +1.8 deg)
        var swayAnim = compositor.CreateScalarKeyFrameAnimation();
        swayAnim.InsertKeyFrame(0.0f, -1.6f);
        swayAnim.InsertKeyFrame(0.5f, 1.8f, easeInOut);
        swayAnim.InsertKeyFrame(1.0f, -1.6f, easeInOut);
        swayAnim.Duration = TimeSpan.FromSeconds(swayPeriodSec);
        swayAnim.DelayTime = TimeSpan.FromSeconds(delaySec);
        swayAnim.IterationBehavior = AnimationIterationBehavior.Forever;

        // Warm atmospheric lantern flicker (kept below foreground UI brightness)
        var flickerAnim = compositor.CreateScalarKeyFrameAnimation();
        flickerAnim.InsertKeyFrame(0.0f, 0.68f);
        flickerAnim.InsertKeyFrame(0.24f, 0.58f, easeInOut);
        flickerAnim.InsertKeyFrame(0.46f, 0.74f, easeInOut);
        flickerAnim.InsertKeyFrame(0.72f, 0.62f, easeInOut);
        flickerAnim.InsertKeyFrame(1.0f, 0.68f, easeInOut);
        flickerAnim.Duration = TimeSpan.FromSeconds(flickerPeriodSec);
        flickerAnim.DelayTime = TimeSpan.FromSeconds(delaySec);
        flickerAnim.IterationBehavior = AnimationIterationBehavior.Forever;

        lanternRoot.StartAnimation("RotationAngleInDegrees", swayAnim);
        lanternRoot.StartAnimation("Opacity", flickerAnim);
        root.Children.InsertAtTop(lanternRoot);
    }

    private static void AddCornerPuddleGlowsAndRipples(Compositor compositor, ContainerVisual root, float width, float height, bool isRight)
    {
        float XRatio(float ratioFromEdge) => isRight ? width * (1f - ratioFromEdge) : width * ratioFromEdge;

        // Soft lower-corner amber/blue puddle glow on the lantern side
        var brush = compositor.CreateRadialGradientBrush();
        brush.EllipseCenter = new Vector2(0.5f, 0.5f);
        brush.EllipseRadius = new Vector2(0.5f, 0.5f);
        brush.ColorStops.Add(compositor.CreateColorGradientStop(0.0f, Color.FromArgb(36, 240, 156, 62)));
        brush.ColorStops.Add(compositor.CreateColorGradientStop(0.55f, Color.FromArgb(14, 107, 131, 176)));
        brush.ColorStops.Add(compositor.CreateColorGradientStop(1.0f, Color.FromArgb(0, 13, 16, 24)));

        var sprite = compositor.CreateSpriteVisual();
        sprite.Size = new Vector2(320f, 120f);
        sprite.Offset = new Vector3(XRatio(0.10f) - 160f, height * 0.91f - 60f, 0f);
        sprite.Brush = brush;
        root.Children.InsertAtTop(sprite);

        // Expanding elliptical ripples in the lantern-side lower corner
        var ripples = new (float X, float Y, float Rx, float Ry, Color Stroke, float PeriodSec, float DelaySec)[]
        {
            (XRatio(0.08f), height * 0.90f, 38f, 9f, Color.FromArgb(100, 245, 184, 105), 4.2f, 0.4f),
            (XRatio(0.14f), height * 0.94f, 46f, 11f, Color.FromArgb(85, 148, 180, 224), 4.7f, 1.9f),
            (XRatio(0.05f), height * 0.95f, 32f, 8f, Color.FromArgb(80, 243, 180, 196), 4.4f, 3.1f),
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
            scaleAnim.InsertKeyFrame(1.0f, new Vector3(1.50f, 1.50f, 1f), easeOut);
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

    private static void AddRainLayers(Compositor compositor, ContainerVisual root, float width, float height, bool lanternOnRight)
    {
        var coolBrush = CreateRainBrush(compositor, Color.FromArgb(0, 185, 208, 239), Color.FromArgb(76, 185, 208, 239), Color.FromArgb(14, 227, 238, 255));
        var warmBrush = CreateRainBrush(compositor, Color.FromArgb(0, 245, 184, 105), Color.FromArgb(84, 245, 184, 105), Color.FromArgb(18, 255, 225, 176));
        var softBrush = CreateRainBrush(compositor, Color.FromArgb(0, 185, 208, 239), Color.FromArgb(44, 185, 208, 239), Color.FromArgb(10, 227, 238, 255));

        var linear = compositor.CreateLinearEasingFunction();

        float MapX(float edgeRatio) => lanternOnRight ? 1f - edgeRatio : edgeRatio;

        var drops = new (float XRatio, float Length, float Thickness, float DurationSec, float DelaySec, CompositionLinearGradientBrush Brush)[]
        {
            // Lantern-side outer margin rain
            (MapX(0.04f), 92f, 1.3f, 1.55f, 0.15f, coolBrush),
            (MapX(0.08f), 86f, 1.3f, 2.05f, 0.95f, warmBrush),
            (MapX(0.13f), 96f, 1.2f, 1.70f, 0.35f, coolBrush),
            (MapX(0.17f), 80f, 1.1f, 2.20f, 1.55f, warmBrush),
            (MapX(0.22f), 74f, 1.0f, 2.60f, 0.65f, softBrush),
            (MapX(0.06f), 84f, 1.1f, 2.15f, 1.75f, coolBrush),
            // Very faint outer-edge rain on opposite margin
            (MapX(0.95f), 76f, 1.0f, 2.50f, 0.80f, softBrush),
            (MapX(0.91f), 70f, 0.9f, 2.85f, 1.90f, softBrush),
        };

        var travelY = height + 220f;
        var driftDir = lanternOnRight ? -1f : 1f;
        var driftX = driftDir * 76f;

        foreach (var d in drops)
        {
            var sprite = compositor.CreateSpriteVisual();
            sprite.Size = new Vector2(d.Thickness, d.Length);
            sprite.Brush = d.Brush;
            sprite.RotationAngleInDegrees = lanternOnRight ? 6.5f : -6.5f;

            var startX = width * d.XRatio - (driftDir * 28f);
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

    private static void AddSakuraPetals(Compositor compositor, ContainerVisual root, float width, float height, bool lanternOnRight)
    {
        var petalColors = new[]
        {
            Color.FromArgb(145, 243, 180, 196),
            Color.FromArgb(128, 248, 207, 217),
            Color.FromArgb(132, 233, 156, 179),
        };

        var linear = compositor.CreateLinearEasingFunction();
        float MapX(float edgeRatio) => lanternOnRight ? 1f - edgeRatio : edgeRatio;
        var driftDir = lanternOnRight ? -1f : 1f;

        var petals = new (float XRatio, float DurationSec, float DelaySec, float SpinDeg, int ColorIdx)[]
        {
            (MapX(0.08f), 13.8f, 1.2f, 340f, 0),
            (MapX(0.16f), 14.8f, 5.4f, -310f, 1),
            (MapX(0.22f), 16.0f, 9.5f, 280f, 2),
            (MapX(0.11f), 14.2f, 3.1f, -330f, 0),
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
            offsetAnim.InsertKeyFrame(0.5f, new Vector3(startX + (driftDir * 65f), height * 0.48f, 0f), linear);
            offsetAnim.InsertKeyFrame(1.0f, new Vector3(startX + (driftDir * 150f), height + 30f, 0f), linear);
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
