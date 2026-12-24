using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace TBDMovies.UI.Helpers;

/// <summary>
/// GPU-accelerated Windows Composition motion primitives for TBD Movies.
/// Animates only compositor-cheap properties (Opacity, Scale, Translation) and
/// automatically respects Windows reduced-motion settings (UISettings.AnimationsEnabled).
/// </summary>
public static class MotionHelper
{
    private static readonly UISettings UiSettings = new();

    private static readonly DependencyProperty IsHoverLiftAttachedProperty =
        DependencyProperty.RegisterAttached(
            "IsHoverLiftAttached",
            typeof(bool),
            typeof(MotionHelper),
            new PropertyMetadata(false));

    /// <summary>
    /// Idempotently attaches GPU hover lift and scale handlers to a container or card element.
    /// Safe to call from GridView/ListView ContainerContentChanging during item recycling.
    /// </summary>
    public static void AttachHoverLift(UIElement? element)
    {
        if (element is null) return;
        if (element.GetValue(IsHoverLiftAttachedProperty) is true) return;
        element.SetValue(IsHoverLiftAttachedProperty, true);
        element.PointerEntered += (s, _) => AnimateHoverEnter(s as UIElement);
        element.PointerExited += (s, _) => AnimateHoverExit(s as UIElement);
        element.PointerCaptureLost += (s, _) => AnimateHoverExit(s as UIElement);
    }

    public static bool IsMotionEnabled
    {
        get
        {
            try
            {
                return UiSettings.AnimationsEnabled;
            }
            catch
            {
                return true;
            }
        }
    }

    private static CubicBezierEasingFunction CreateFluentEaseOut(Compositor compositor) =>
        compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1.0f));

    private static void UpdateCenterPoint(UIElement element, Visual visual)
    {
        var size = element.ActualSize;
        if (size.X > 0 && size.Y > 0)
        {
            visual.CenterPoint = new Vector3(size.X * 0.5f, size.Y * 0.5f, 0f);
        }
    }

    /// <summary>
    /// Subtle GPU hover lift and scale for poster cards.
    /// </summary>
    public static void AnimateHoverEnter(UIElement? element, float scale = 1.03f, float liftY = -3f)
    {
        if (element is null || !IsMotionEnabled) return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            UpdateCenterPoint(element, visual);

            var ease = CreateFluentEaseOut(compositor);
            var duration = TimeSpan.FromMilliseconds(160);

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(1f, new Vector3(scale, scale, 1f), ease);
            scaleAnim.Duration = duration;

            var translateAnim = compositor.CreateVector3KeyFrameAnimation();
            translateAnim.InsertKeyFrame(1f, new Vector3(0f, liftY, 0f), ease);
            translateAnim.Duration = duration;

            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Translation", translateAnim);
        }
        catch
        {
            // Composition animations are strictly progressive enhancement.
        }
    }

    /// <summary>
    /// Smoothly settles a poster card back to resting scale and position.
    /// </summary>
    public static void AnimateHoverExit(UIElement? element)
    {
        if (element is null || !IsMotionEnabled) return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            UpdateCenterPoint(element, visual);

            var ease = CreateFluentEaseOut(compositor);
            var duration = TimeSpan.FromMilliseconds(180);

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(1f, Vector3.One, ease);
            scaleAnim.Duration = duration;

            var translateAnim = compositor.CreateVector3KeyFrameAnimation();
            translateAnim.InsertKeyFrame(1f, Vector3.Zero, ease);
            translateAnim.Duration = duration;

            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Translation", translateAnim);
        }
        catch
        {
            // Best-effort only.
        }
    }

    /// <summary>
    /// Subtle fade and upward slide when switching top-level pages.
    /// </summary>
    public static void AnimatePageEntrance(UIElement? element)
    {
        if (element is null || !IsMotionEnabled) return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            var ease = CreateFluentEaseOut(compositor);

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0f, 0f);
            opacityAnim.InsertKeyFrame(1f, 1f, ease);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(180);

            var slideAnim = compositor.CreateVector3KeyFrameAnimation();
            slideAnim.InsertKeyFrame(0f, new Vector3(0f, 14f, 0f));
            slideAnim.InsertKeyFrame(1f, Vector3.Zero, ease);
            slideAnim.Duration = TimeSpan.FromMilliseconds(210);

            visual.StartAnimation("Opacity", opacityAnim);
            visual.StartAnimation("Translation", slideAnim);
        }
        catch
        {
            // Best-effort only.
        }
    }

    /// <summary>
    /// Directional horizontal slide-in for season switches and similar tabbed lists.
    /// </summary>
    public static void AnimateDirectionalSlideIn(UIElement? element, int direction)
    {
        if (element is null || !IsMotionEnabled) return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            var ease = CreateFluentEaseOut(compositor);

            var startX = direction >= 0 ? 28f : -28f;

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0f, 0f);
            opacityAnim.InsertKeyFrame(1f, 1f, ease);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(170);

            var slideAnim = compositor.CreateVector3KeyFrameAnimation();
            slideAnim.InsertKeyFrame(0f, new Vector3(startX, 0f, 0f));
            slideAnim.InsertKeyFrame(1f, Vector3.Zero, ease);
            slideAnim.Duration = TimeSpan.FromMilliseconds(210);

            visual.StartAnimation("Opacity", opacityAnim);
            visual.StartAnimation("Translation", slideAnim);
        }
        catch
        {
            // Best-effort only.
        }
    }

    /// <summary>
    /// Smooth scale-up and fade-in for Quick Search overlay and modal cards.
    /// </summary>
    public static void AnimateModalEntrance(UIElement? card, UIElement? backdrop = null)
    {
        if (!IsMotionEnabled) return;
        try
        {
            if (backdrop is not null)
            {
                var bgVisual = ElementCompositionPreview.GetElementVisual(backdrop);
                var bgAnim = bgVisual.Compositor.CreateScalarKeyFrameAnimation();
                bgAnim.InsertKeyFrame(0f, 0f);
                bgAnim.InsertKeyFrame(1f, 1f, CreateFluentEaseOut(bgVisual.Compositor));
                bgAnim.Duration = TimeSpan.FromMilliseconds(150);
                bgVisual.StartAnimation("Opacity", bgAnim);
            }

            if (card is not null)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(card, true);
                var visual = ElementCompositionPreview.GetElementVisual(card);
                var compositor = visual.Compositor;
                UpdateCenterPoint(card, visual);
                var ease = CreateFluentEaseOut(compositor);

                var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                scaleAnim.InsertKeyFrame(0f, new Vector3(0.96f, 0.96f, 1f));
                scaleAnim.InsertKeyFrame(1f, Vector3.One, ease);
                scaleAnim.Duration = TimeSpan.FromMilliseconds(180);

                var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
                opacityAnim.InsertKeyFrame(0f, 0f);
                opacityAnim.InsertKeyFrame(1f, 1f, ease);
                opacityAnim.Duration = TimeSpan.FromMilliseconds(150);

                var slideAnim = compositor.CreateVector3KeyFrameAnimation();
                slideAnim.InsertKeyFrame(0f, new Vector3(0f, -8f, 0f));
                slideAnim.InsertKeyFrame(1f, Vector3.Zero, ease);
                slideAnim.Duration = TimeSpan.FromMilliseconds(180);

                visual.StartAnimation("Scale", scaleAnim);
                visual.StartAnimation("Opacity", opacityAnim);
                visual.StartAnimation("Translation", slideAnim);
            }
        }
        catch
        {
            // Best-effort only.
        }
    }

    /// <summary>
    /// Subtle downward slide and fade for global toast notifications.
    /// </summary>
    public static void AnimateToastEntrance(UIElement? toast)
    {
        if (toast is null || !IsMotionEnabled) return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(toast, true);
            var visual = ElementCompositionPreview.GetElementVisual(toast);
            var compositor = visual.Compositor;
            var ease = CreateFluentEaseOut(compositor);

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0f, 0f);
            opacityAnim.InsertKeyFrame(1f, 1f, ease);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(160);

            var slideAnim = compositor.CreateVector3KeyFrameAnimation();
            slideAnim.InsertKeyFrame(0f, new Vector3(0f, -16f, 0f));
            slideAnim.InsertKeyFrame(1f, Vector3.Zero, ease);
            slideAnim.Duration = TimeSpan.FromMilliseconds(200);

            visual.StartAnimation("Opacity", opacityAnim);
            visual.StartAnimation("Translation", slideAnim);
        }
        catch
        {
            // Best-effort only.
        }
    }

    /// <summary>
    /// Crisp micro-pulse feedback when toggling Favorite, Watchlist, or Watched.
    /// </summary>
    public static void AnimatePulse(UIElement? element)
    {
        if (element is null || !IsMotionEnabled) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            UpdateCenterPoint(element, visual);
            var ease = CreateFluentEaseOut(compositor);

            var pulseAnim = compositor.CreateVector3KeyFrameAnimation();
            pulseAnim.InsertKeyFrame(0f, Vector3.One);
            pulseAnim.InsertKeyFrame(0.45f, new Vector3(1.16f, 1.16f, 1f), ease);
            pulseAnim.InsertKeyFrame(1f, Vector3.One, ease);
            pulseAnim.Duration = TimeSpan.FromMilliseconds(220);

            visual.StartAnimation("Scale", pulseAnim);
        }
        catch
        {
            // Best-effort only.
        }
    }

    /// <summary>
    /// GPU-only horizontal reveal for stat bar lists (respects RTL anchor, never mutates layout).
    /// </summary>
    public static void AnimateBarFill(FrameworkElement? container)
    {
        if (container is null || !IsMotionEnabled) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(container);
            var compositor = visual.Compositor;
            var ease = CreateFluentEaseOut(compositor);
            var size = container.ActualSize;
            var anchorX = container.FlowDirection == FlowDirection.RightToLeft && size.X > 0 ? size.X : 0f;
            visual.CenterPoint = new Vector3(anchorX, size.Y * 0.5f, 0f);

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(0f, new Vector3(0.08f, 1f, 1f));
            scaleAnim.InsertKeyFrame(1f, Vector3.One, ease);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(260);

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0f, 0.35f);
            opacityAnim.InsertKeyFrame(1f, 1f, ease);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(220);

            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Opacity", opacityAnim);
        }
        catch
        {
            // Best-effort only.
        }
    }
}
