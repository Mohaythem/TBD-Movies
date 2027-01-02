using System;
using System.Globalization;
using System.Threading.Tasks;
using TBDMovies.Application.Metadata;
using TBDMovies.Domain.Metadata.Contracts;
using TBDMovies.UI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TBDMovies.UI.Views;

public sealed class MatchMediaDialog : ContentDialog
{
    private readonly TextBox _titleBox;
    private readonly TextBox _yearBox;
    private readonly Button _searchButton;
    private readonly ListView _candidateList;
    private readonly ProgressRing _progressRing;
    private readonly TextBlock _statusText;
    private readonly Button _openSettingsButton;
    private readonly Grid _statusPanel;
    private readonly TextBox _urlBox;
    private readonly TextBlock _urlStatus;

    private readonly bool _isMovie;
    private readonly string _initialTitle;
    private readonly int? _initialYear;
    private CancellationTokenSource? _searchCts;
    private bool _closed;
    private bool _isSearching;
    private bool _hasSearched;
    private bool _acceptedViaDoubleClick;

    /// <summary>The exact link text whose candidate is currently applied, if any (B4-M5).</summary>
    private string? _appliedLinkText;

    /// <summary>Query the displayed candidates belong to; edits away from it stale them (B4-M6).</summary>
    private string? _searchedTitle;
    private string? _searchedYearText;

    public MovieCandidate? SelectedMovieCandidate { get; private set; }
    public TvCandidate? SelectedTvCandidate { get; private set; }

    private MatchMediaDialog(bool isMovie, string initialTitle, int? initialYear)
    {
        _isMovie = isMovie;
        _initialTitle = initialTitle ?? string.Empty;
        _initialYear = initialYear.HasValue && initialYear.Value > 0 ? initialYear : null;

        Title = LocalizationService.Text("MatchWithTmdb");
        PrimaryButtonText = LocalizationService.Text("ApplyMatch");
        CloseButtonText = LocalizationService.Text("Cancel");
        IsPrimaryButtonEnabled = false;
        DefaultButton = ContentDialogButton.Primary;
        RequestedTheme = ThemeService.ElementTheme;
        FlowDirection = LocalizationService.FlowDirection;
        Resources["ContentDialogMaxWidth"] = 640d;

        var contentStack = new StackPanel
        {
            Spacing = 12,
            MinWidth = 540,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        // Manual search row. Candidates are generated automatically for the detected title/year on open,
        // but the user can edit Title + Year and search again — essential when the automatic lookup finds
        // nothing. The results (not this row) take focus after each search, so the caret never sits here.
        var searchGrid = new Grid { ColumnSpacing = 8 };
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _titleBox = new TextBox
        {
            PlaceholderText = LocalizationService.Text("Title"),
            Text = _initialTitle,
            TabIndex = 0,
            IsTabStop = true,
        };
        _titleBox.KeyDown += OnInputKeyDown;
        _titleBox.TextChanged += (_, _) => InvalidateStaleResults();
        Grid.SetColumn(_titleBox, 0);

        _yearBox = new TextBox
        {
            PlaceholderText = LocalizationService.Text("Year"),
            Text = _initialYear is int iy ? iy.ToString(CultureInfo.InvariantCulture) : string.Empty,
            FlowDirection = FlowDirection.LeftToRight,
            TabIndex = 1,
            IsTabStop = true,
        };
        _yearBox.KeyDown += OnInputKeyDown;
        _yearBox.TextChanged += (_, _) => InvalidateStaleResults();
        Grid.SetColumn(_yearBox, 1);

        _searchButton = new Button
        {
            Content = LocalizationService.Text("SearchTmdb"),
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentControlButtonStyle"],
            TabIndex = 2,
            IsTabStop = true,
        };
        _searchButton.Click += async (_, _) =>
        {
            try
            {
                await PerformSearchAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MatchMediaDialog] Search click failed: {ex.Message}");
            }
        };
        Grid.SetColumn(_searchButton, 2);

        searchGrid.Children.Add(_titleBox);
        searchGrid.Children.Add(_yearBox);
        searchGrid.Children.Add(_searchButton);
        contentStack.Children.Add(searchGrid);

        // Status / progress indicator
        _statusPanel = new Grid
        {
            ColumnSpacing = 8,
            Visibility = Visibility.Collapsed
        };
        _statusPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _statusPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _statusPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _progressRing = new ProgressRing
        {
            Width = 16,
            Height = 16,
            IsActive = false,
            Visibility = Visibility.Collapsed,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_progressRing, 0);
        _statusText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SecondaryBodyTextStyle"]
        };
        Grid.SetColumn(_statusText, 1);
        _openSettingsButton = new Button
        {
            Content = LocalizationService.Text("OpenSettingsAction"),
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SubtleControlButtonStyle"],
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _openSettingsButton.Click += (sender, args) =>
        {
            Hide();
            AppToastService.Navigate("settings:integrations");
        };
        Grid.SetColumn(_openSettingsButton, 2);
        _statusPanel.Children.Add(_progressRing);
        _statusPanel.Children.Add(_statusText);
        _statusPanel.Children.Add(_openSettingsButton);
        contentStack.Children.Add(_statusPanel);

        // Candidates list
        _candidateList = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 320,
            MinHeight = 120,
            TabIndex = 3,
            IsTabStop = true,
        };
        _candidateList.SelectionChanged += OnCandidateSelectionChanged;
        _candidateList.KeyDown += OnCandidateListKeyDown;
        _candidateList.DoubleTapped += OnCandidateListDoubleTapped;
        contentStack.Children.Add(_candidateList);

        // Manual "Paste TMDB URL" fallback. A themoviedb.org movie/show link is an explicit identity, so it
        // needs no scoring and no Review Match: it applies directly through the normal match path. The link
        // must match this dialog's media type; a wrong or malformed link is reported cleanly.
        var urlGrid = new Grid { ColumnSpacing = 8 };
        urlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        urlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _urlBox = new TextBox
        {
            PlaceholderText = LocalizationService.Text("PasteTmdbUrlPlaceholder"),
            FlowDirection = FlowDirection.LeftToRight,
            TabIndex = 4,
            IsTabStop = true,
        };
        _urlBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; OnUseLinkClick(); }
        };
        _urlBox.TextChanged += (_, _) =>
        {
            // Editing the link after Use-link invalidates the stored candidate (B4-M5):
            // Apply must never commit the old TMDB id while the box shows a corrected link.
            if (_appliedLinkText is not null
                && !string.Equals(_urlBox.Text, _appliedLinkText, StringComparison.Ordinal))
            {
                _appliedLinkText = null;
                SelectedMovieCandidate = null;
                SelectedTvCandidate = null;
                IsPrimaryButtonEnabled = _candidateList?.SelectedItem != null;
                if (_urlStatus is not null)
                {
                    _urlStatus.Text = string.Empty;
                    _urlStatus.Visibility = Visibility.Collapsed;
                }
            }
        };
        Grid.SetColumn(_urlBox, 0);
        var urlButton = new Button
        {
            Content = LocalizationService.Text("UseTmdbLink"),
            TabIndex = 5,
            IsTabStop = true,
        };
        urlButton.Click += (_, _) => OnUseLinkClick();
        Grid.SetColumn(urlButton, 1);
        urlGrid.Children.Add(_urlBox);
        urlGrid.Children.Add(urlButton);

        _urlStatus = new TextBlock
        {
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SecondaryBodyTextStyle"],
        };

        var manualLinkContent = new StackPanel { Spacing = 8 };
        manualLinkContent.Children.Add(urlGrid);
        manualLinkContent.Children.Add(_urlStatus);

        var manualLinkExpander = new Expander
        {
            Header = LocalizationService.Text("ManualTmdbLinkExpanderHeader"),
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = manualLinkContent
        };
        contentStack.Children.Add(manualLinkExpander);

        Content = contentStack;
        PrimaryButtonClick += OnPrimaryButtonClick;
        Closed += (_, _) =>
        {
            _closed = true;
            _searchCts?.Cancel();
            _searchCts?.Dispose();
            _searchCts = null;
        };
        Loaded += (_, _) =>
        {
            _titleBox.Focus(FocusState.Programmatic);
            _titleBox.SelectAll();
        };
        Opened += async (_, _) =>
        {
            try
            {
                _titleBox.Focus(FocusState.Programmatic);
                _titleBox.SelectAll();
                // Generate the automatic candidates for the detected title on open; the user can then refine.
                if (!_hasSearched && !string.IsNullOrWhiteSpace(_titleBox.Text))
                {
                    _hasSearched = true;
                    await PerformSearchAsync();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[MatchMediaDialog] Opened handler failed: {ex.Message}");
            }
        };
    }

    private void OnInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            _ = PerformSearchAsync();
        }
        else if (e.Key == Windows.System.VirtualKey.Down)
        {
            if (_candidateList.Items.Count > 0)
            {
                e.Handled = true;
                if (_candidateList.SelectedIndex < 0)
                {
                    _candidateList.SelectedIndex = 0;
                }
                _candidateList.Focus(FocusState.Keyboard);
            }
        }
    }

    private void OnCandidateListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Up && _candidateList.SelectedIndex <= 0)
        {
            e.Handled = true;
            _titleBox.Focus(FocusState.Keyboard);
            _titleBox.SelectAll();
        }
        else if (e.Key == Windows.System.VirtualKey.Enter && _candidateList.SelectedItem != null)
        {
            e.Handled = true;
            OnCandidateChosen();
        }
    }

    /// <summary>
    /// Title/year edits stale the displayed candidates (B4-M6): clear the selection and
    /// disable Apply until a fresh search matches the visible query.
    /// </summary>
    // D-A22: the visible query no longer matches the searched one (title OR
    // year). Results/selection from the old query must not be applicable.
    private bool IsQueryStale() =>
        _searchedTitle is not null
        && (!string.Equals(_titleBox.Text.Trim(), _searchedTitle, StringComparison.Ordinal)
            || !string.Equals(_yearBox.Text.Trim(), _searchedYearText, StringComparison.Ordinal));

    private void InvalidateStaleResults()
    {
        if (!IsQueryStale())
        {
            return;
        }

        _candidateList.SelectedItem = null;
        IsPrimaryButtonEnabled = _appliedLinkText is not null;
    }

    private void OnCandidateListDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        // Only a double-tap that actually hits the selected item applies it; double-tapping
        // the empty area below the candidates must not apply the auto-selected first
        // candidate (B4-M6).
        var element = e.OriginalSource as DependencyObject;
        while (element is not null && element is not ListViewItem)
        {
            element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
        }

        if (element is ListViewItem item && ReferenceEquals(item, _candidateList.SelectedItem)
            && !IsQueryStale())
        {
            OnCandidateChosen();
        }
    }

    private void OnCandidateChosen()
    {
        // Review 2026-12-28 must-fix: guard centrally so EVERY apply path
        // (Enter in the list, Down+Enter, double-tap) refuses a candidate
        // from a stale query, not only the paths that remembered to check.
        if (IsQueryStale())
        {
            return;
        }

        if (_candidateList.SelectedItem is ListViewItem item)
        {
            if (_isMovie)
            {
                SelectedMovieCandidate = item.Tag as MovieCandidate;
            }
            else
            {
                SelectedTvCandidate = item.Tag as TvCandidate;
            }
            _acceptedViaDoubleClick = true;
            Hide();
        }
    }

    private void OnCandidateSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_candidateList.SelectedItem != null)
        {
            // A list pick supersedes any link candidate.
            _appliedLinkText = null;
        }
        // D-A22: re-selecting a stale candidate must not re-enable Apply.
        IsPrimaryButtonEnabled = _candidateList.SelectedItem != null && !IsQueryStale();
        if (_candidateList.SelectedItem != null)
        {
            _urlStatus.Text = string.Empty;
            _urlStatus.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Turns a pasted themoviedb.org link into the chosen candidate. The link's media type must match this
    /// dialog (movie vs show); the candidate carries only Provider + ExternalId, which is all the apply path
    /// needs (it fetches full metadata from the id). Apply Match then commits it — no scoring, no Review Match.
    /// </summary>
    private void OnUseLinkClick()
    {
        if (!TmdbUrl.TryParse(_urlBox.Text, out var kind, out var externalId))
        {
            ShowUrlStatus(LocalizationService.Text("TmdbLinkInvalid"));
            return;
        }

        if ((kind == TmdbUrlKind.Movie) != _isMovie)
        {
            ShowUrlStatus(LocalizationService.Text("TmdbLinkWrongType"));
            return;
        }

        var displayTitle = _initialTitle.Length > 0 ? _initialTitle : $"TMDB #{externalId}";
        if (_isMovie)
        {
            SelectedTvCandidate = null;
            SelectedMovieCandidate = new MovieCandidate("TMDB", externalId, displayTitle, null, _initialYear, null, null, null);
        }
        else
        {
            SelectedMovieCandidate = null;
            SelectedTvCandidate = new TvCandidate("TMDB", externalId, displayTitle, null, _initialYear, null, null, null, null);
        }

        // A link identity overrides any list pick; clearing the selection also disables the primary button,
        // so re-enable it explicitly afterwards.
        _candidateList.SelectedItem = null;
        _appliedLinkText = _urlBox.Text;
        IsPrimaryButtonEnabled = true;
        ShowUrlStatus(LocalizationService.Text("TmdbLinkReady"));
    }

    private void ShowUrlStatus(string message)
    {
        _urlStatus.Text = message;
        _urlStatus.Visibility = Visibility.Visible;
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        // Same stale-query guard as OnCandidateChosen: Apply must never
        // commit a list candidate searched for different title/year text.
        // A link candidate (_appliedLinkText) is query-independent and
        // stays applicable; without one, keep the dialog open.
        if (IsQueryStale() && _appliedLinkText is null)
        {
            args.Cancel = true;
            return;
        }

        if (!IsQueryStale() && _candidateList.SelectedItem is ListViewItem item)
        {
            if (_isMovie)
            {
                SelectedMovieCandidate = item.Tag as MovieCandidate;
            }
            else
            {
                SelectedTvCandidate = item.Tag as TvCandidate;
            }
        }
    }

    private async Task PerformSearchAsync()
    {
        if (_closed || _isSearching) return;

        var title = _titleBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(title)) return;

        if (!AppServices.Metadata.IsConfigured)
        {
            _statusPanel.Visibility = Visibility.Visible;
            _progressRing.IsActive = false;
            _progressRing.Visibility = Visibility.Collapsed;
            _statusText.Text = LocalizationService.Text("TmdbNotConfiguredPrompt");
            _openSettingsButton.Visibility = Visibility.Visible;
            _titleBox.Focus(FocusState.Programmatic);
            return;
        }

        int? year = int.TryParse(_yearBox.Text.Trim(), out var parsedYear) && parsedYear > 0 ? parsedYear : null;

        _searchedTitle = title;
        _searchedYearText = _yearBox.Text.Trim();
        _isSearching = true;
        _searchButton.IsEnabled = false;
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var cancellationToken = _searchCts.Token;
        _candidateList.Items.Clear();
        IsPrimaryButtonEnabled = false;

        _openSettingsButton.Visibility = Visibility.Collapsed;
        _statusPanel.Visibility = Visibility.Visible;
        _progressRing.Visibility = Visibility.Visible;
        _progressRing.IsActive = true;
        _statusText.Text = LocalizationService.Text("SearchingTmdb");

        try
        {
            if (_isMovie)
            {
                var decision = await Task.Run(() => AppServices.Matching.SearchMovieCandidatesAsync(title, year, cancellationToken));
                if (_closed || cancellationToken.IsCancellationRequested) return;
                if (IsQueryStale())
                {
                    // Query was edited while searching: these results are for
                    // the old text. Hide the spinner (it spun forever) and say
                    // so instead of a false "no matches" (D-A22).
                    _progressRing.IsActive = false;
                    _progressRing.Visibility = Visibility.Collapsed;
                    _statusText.Text = LocalizationService.Text("MatchQueryChangedSearchAgain");
                    return;
                }
                _progressRing.IsActive = false;
                _progressRing.Visibility = Visibility.Collapsed;

                if (decision.RankedCandidates.Length == 0)
                {
                    _statusText.Text = LocalizationService.Text("NoMatchesFound");
                }
                else
                {
                    _statusPanel.Visibility = Visibility.Collapsed;
                    foreach (var scored in decision.RankedCandidates)
                    {
                        var candidate = scored.Candidate;
                        var item = new ListViewItem
                        {
                            Content = BuildCandidateView(
                                candidate.Title,
                                candidate.Year,
                                scored.Score,
                                candidate.Overview,
                                CachedPosterPath(candidate.Provider, candidate.PosterReference),
                                candidate.PosterReference),
                            Tag = candidate,
                            HorizontalContentAlignment = HorizontalAlignment.Stretch
                        };
                        _candidateList.Items.Add(item);
                    }
                }
            }
            else
            {
                var decision = await Task.Run(() => AppServices.Matching.SearchTvCandidatesAsync(title, year, cancellationToken));
                if (_closed || cancellationToken.IsCancellationRequested) return;
                if (IsQueryStale())
                {
                    // Query was edited while searching: these results are for
                    // the old text. Hide the spinner (it spun forever) and say
                    // so instead of a false "no matches" (D-A22).
                    _progressRing.IsActive = false;
                    _progressRing.Visibility = Visibility.Collapsed;
                    _statusText.Text = LocalizationService.Text("MatchQueryChangedSearchAgain");
                    return;
                }
                _progressRing.IsActive = false;
                _progressRing.Visibility = Visibility.Collapsed;

                if (decision.RankedCandidates.Length == 0)
                {
                    _statusText.Text = LocalizationService.Text("NoMatchesFound");
                }
                else
                {
                    _statusPanel.Visibility = Visibility.Collapsed;
                    foreach (var scored in decision.RankedCandidates)
                    {
                        var candidate = scored.Candidate;
                        var item = new ListViewItem
                        {
                            Content = BuildCandidateView(
                                candidate.Title,
                                candidate.FirstAirYear,
                                scored.Score,
                                candidate.Overview,
                                CachedPosterPath(candidate.Provider, candidate.PosterReference),
                                candidate.PosterReference),
                            Tag = candidate,
                            HorizontalContentAlignment = HorizontalAlignment.Stretch
                        };
                        _candidateList.Items.Add(item);
                    }
                }
            }
        }
        catch (OperationCanceledException error)
        {
            if (!_closed && !cancellationToken.IsCancellationRequested)
            {
                _progressRing.IsActive = false;
                _progressRing.Visibility = Visibility.Collapsed;
                _statusText.Text = MetadataErrorText.For(error);
            }
        }
        catch (Exception ex)
        {
            if (!_closed && !cancellationToken.IsCancellationRequested)
            {
                _progressRing.IsActive = false;
                _progressRing.Visibility = Visibility.Collapsed;
                _statusText.Text = MetadataErrorText.For(ex);
            }
        }
        finally
        {
            if (!_closed && !cancellationToken.IsCancellationRequested)
            {
                _isSearching = false;
                _searchButton.IsEnabled = true;

                var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
                bool userIsEditing = ReferenceEquals(focused, _titleBox) || ReferenceEquals(focused, _yearBox) || ReferenceEquals(focused, _urlBox);

                // Auto-select the first candidate for Apply, but never steal focus to the
                // list (B4-M6): after a mouse-initiated search, Enter must re-search, not
                // apply the auto-selected candidate. Keyboard users reach the list with Down.
                if (_candidateList.Items.Count > 0 && _candidateList.SelectedIndex < 0 && !IsQueryStale())
                {
                    _candidateList.SelectedIndex = 0;
                }
                else if (_candidateList.Items.Count == 0 && !userIsEditing)
                {
                    _titleBox.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
                }
            }
        }
    }

    private static string? CachedPosterPath(string provider, string? posterReference)
    {
        if (string.IsNullOrWhiteSpace(posterReference))
        {
            return null;
        }

        try
        {
            return AppServices.Poster.GetCachedPosterPath(provider, posterReference);
        }
        catch
        {
            // Search results remain usable when the optional local poster cache is unavailable.
            return null;
        }
    }

    private static UIElement BuildCandidateView(
        string title,
        int? year,
        double score,
        string? overview,
        string? posterPath,
        string? posterReference = null)
    {
        string? imageUriString = null;
        if (!string.IsNullOrWhiteSpace(posterPath))
        {
            imageUriString = posterPath;
        }
        else if (!string.IsNullOrWhiteSpace(posterReference))
        {
            var cleanRef = posterReference.Trim().TrimStart('/', '\\');
            imageUriString = $"https://image.tmdb.org/t/p/w92/{cleanRef}";
        }

        var rootGrid = new Grid
        {
            Margin = new Thickness(0, 4, 0, 4),
            ColumnSpacing = 12,
        };
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        rootGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Always reserve a rounded 48x72 poster slot with a centered subtle fallback glyph.
        var posterContainer = new Border
        {
            Width = 48,
            Height = 72,
            CornerRadius = new CornerRadius(6),
            Background = ThemeService.ResolveThemeBrush("LayerFillColorAltBrush"),
            BorderBrush = ThemeService.ResolveThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top
        };
        var posterHost = new Grid
        {
            CornerRadius = new CornerRadius(6)
        };
        posterHost.Children.Add(new FontIcon
        {
            Glyph = "\uE8B9",
            FontSize = 18,
            Opacity = 0.45,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush")
        });

        if (!string.IsNullOrWhiteSpace(imageUriString))
        {
            try
            {
                var poster = new Image
                {
                    Width = 48,
                    Height = 72,
                    Stretch = Stretch.UniformToFill,
                    Source = new BitmapImage
                    {
                        DecodePixelType = DecodePixelType.Logical,
                        DecodePixelWidth = 48,
                        UriSource = new Uri(imageUriString),
                    },
                };
                AutomationProperties.SetName(poster, title);
                posterHost.Children.Add(poster);
            }
            catch (UriFormatException)
            {
                // A malformed cached path should not make the matching dialog unusable.
            }
        }

        posterContainer.Child = posterHost;
        Grid.SetColumn(posterContainer, 0);
        rootGrid.Children.Add(posterContainer);

        var details = new StackPanel
        {
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(details, 1);

        var headerGrid = new Grid { ColumnSpacing = 8 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titlePanel = new Grid
        {
            ColumnSpacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        titlePanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titlePanel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleBlock = new TextBlock
        {
            Text = title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(titleBlock, 0);
        titlePanel.Children.Add(titleBlock);

        if (year.HasValue && year.Value > 0)
        {
            var yearBlock = new TextBlock
            {
                Text = $"({year.Value})",
                Opacity = 0.7,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(yearBlock, 1);
            titlePanel.Children.Add(yearBlock);
        }
        Grid.SetColumn(titlePanel, 0);
        headerGrid.Children.Add(titlePanel);

        var scorePct = Math.Clamp((int)Math.Round(score * 100), 0, 100);
        var scoreBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2, 8, 2),
            Background = ThemeService.ResolveThemeBrush("SubtleFillColorSecondaryBrush"),
            BorderBrush = ThemeService.ResolveThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(scoreBorder, 1);
        var scoreBlock = new TextBlock
        {
            Text = $"{scorePct}%",
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeService.ResolveThemeBrush("AccentTextFillColorPrimaryBrush")
        };
        scoreBorder.Child = scoreBlock;
        headerGrid.Children.Add(scoreBorder);

        details.Children.Add(headerGrid);

        if (!string.IsNullOrWhiteSpace(overview))
        {
            var overviewBlock = new TextBlock
            {
                Text = overview,
                FontSize = 12,
                Opacity = 0.75,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            details.Children.Add(overviewBlock);
        }

        rootGrid.Children.Add(details);

        return rootGrid;
    }

    public static async Task<MovieCandidate?> ShowForMovieAsync(FrameworkElement parent, string initialTitle, int? initialYear)
    {
        var dialog = new MatchMediaDialog(isMovie: true, initialTitle, initialYear)
        {
            XamlRoot = parent.XamlRoot
        };

        // A queued match dialog's captured title goes stale; drop it instead of
        // popping up later out of context (B4-M7).
        var result = await ContentDialogCoordinator.ShowAsync(dialog, TimeSpan.FromSeconds(5));
        return (result == ContentDialogResult.Primary || dialog._acceptedViaDoubleClick)
            ? dialog.SelectedMovieCandidate
            : null;
    }

    public static async Task<TvCandidate?> ShowForTvShowAsync(FrameworkElement parent, string initialTitle, int? initialYear)
    {
        var dialog = new MatchMediaDialog(isMovie: false, initialTitle, initialYear)
        {
            XamlRoot = parent.XamlRoot
        };

        // A queued match dialog's captured title goes stale; drop it instead of
        // popping up later out of context (B4-M7).
        var result = await ContentDialogCoordinator.ShowAsync(dialog, TimeSpan.FromSeconds(5));
        return (result == ContentDialogResult.Primary || dialog._acceptedViaDoubleClick)
            ? dialog.SelectedTvCandidate
            : null;
    }
}
