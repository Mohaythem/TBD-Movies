using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace TBDMovies.UI.Controls;

/// <summary>
/// Lightweight poster-card loading placeholder matching the 180x270 media card geometry with a
/// subtle opacity pulse that stops cleanly when hidden or unloaded.
/// </summary>
public sealed partial class SkeletonCard : UserControl
{
    private static readonly UISettings SharedUiSettings = new();
    private readonly Storyboard _pulseStoryboard;

    public static readonly DependencyProperty IsAnimatingProperty = DependencyProperty.Register(
        nameof(IsAnimating),
        typeof(bool),
        typeof(SkeletonCard),
        new PropertyMetadata(true, OnIsAnimatingChanged));

    public SkeletonCard()
    {
        this.InitializeComponent();
        _pulseStoryboard = CreatePulseStoryboard(PulseRoot);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public bool IsAnimating
    {
        get => (bool)GetValue(IsAnimatingProperty);
        set => SetValue(IsAnimatingProperty, value);
    }

    private static Storyboard CreatePulseStoryboard(DependencyObject target)
    {
        var animation = new DoubleAnimation
        {
            From = 0.45,
            To = 0.85,
            Duration = new Duration(TimeSpan.FromSeconds(0.9)),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, "Opacity");

        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        return storyboard;
    }

    private static void OnIsAnimatingChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        ((SkeletonCard)sender).SyncAnimationState();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SyncAnimationState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _pulseStoryboard.Stop();
    }

    private void SyncAnimationState()
    {
        if (!IsLoaded)
        {
            return;
        }

        if (IsAnimating && SharedUiSettings.AnimationsEnabled)
        {
            _pulseStoryboard.Begin();
        }
        else
        {
            _pulseStoryboard.Stop();
            PulseRoot.Opacity = 0.65;
        }
    }
}
