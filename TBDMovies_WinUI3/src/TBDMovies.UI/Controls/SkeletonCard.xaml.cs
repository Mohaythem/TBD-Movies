using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.ViewManagement;

namespace TBDMovies.UI.Controls;

/// <summary>
/// Lightweight poster-card loading placeholder matching the 180x270 media card geometry with a
/// subtle opacity pulse that stops cleanly when hidden or unloaded.
/// </summary>
public sealed partial class SkeletonCard : UserControl
{
    private static readonly UISettings SharedUiSettings = new();

    public static readonly DependencyProperty IsAnimatingProperty = DependencyProperty.Register(
        nameof(IsAnimating),
        typeof(bool),
        typeof(SkeletonCard),
        new PropertyMetadata(true, OnIsAnimatingChanged));

    public SkeletonCard()
    {
        this.InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public bool IsAnimating
    {
        get => (bool)GetValue(IsAnimatingProperty);
        set => SetValue(IsAnimatingProperty, value);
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
        PulseStoryboard.Stop();
    }

    private void SyncAnimationState()
    {
        if (!IsLoaded)
        {
            return;
        }

        if (IsAnimating && SharedUiSettings.AnimationsEnabled)
        {
            PulseStoryboard.Begin();
        }
        else
        {
            PulseStoryboard.Stop();
            PulseRoot.Opacity = 0.65;
        }
    }
}
