using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TBDMovies.Application.Subtitles;
using TBDMovies.Domain.Core.Safety;
using TBDMovies.FileSystem.Subtitles;
using TBDMovies.UI.Services;
using XamlApplication = Microsoft.UI.Xaml.Application;

namespace TBDMovies.UI.Views;

/// <summary>
/// Dialog for searching and downloading online subtitles (SubDL) for movies or TV episodes.
/// </summary>
public sealed class SubtitleDialog : ContentDialog
{
    private readonly string _targetMediaFilePath;
    private readonly string _mediaType;
    private readonly string? _externalId;
    private readonly int? _season;
    private readonly int? _episode;
    private readonly string _displayTitle;

    private readonly SelectorBar _filterSelector;
    private readonly Button _browseLocalBtn;
    private readonly Button _emptyBrowseLocalBtn;
    private readonly StackPanel _loadingPanel;
    private readonly StackPanel _emptyPanel;
    private readonly InfoBar _infoBar;
    private readonly ListView _candidateList;

    private string _currentFilter = "all";
    private IReadOnlyList<RemoteSubtitleCandidate> _allCandidates = Array.Empty<RemoteSubtitleCandidate>();
    private CancellationTokenSource? _searchCts;
    private CancellationTokenSource? _downloadCts;
    private bool _isDownloading;
    private bool _isClosing;

    public bool DownloadedSuccess { get; private set; }

    public SubtitleDialog(
        string title,
        string targetMediaFilePath,
        string? externalId,
        string mediaType,
        int? season = null,
        int? episode = null)
    {
        _displayTitle = title ?? string.Empty;
        _targetMediaFilePath = targetMediaFilePath ?? string.Empty;
        _externalId = externalId;
        // B4-H1: normalize the contract here so no caller can silently degrade an
        // episode search to a movie search ("episode" was treated as movie by
        // TMDB/SubDL). A season/episode target is TV by definition.
        _mediaType = NormalizeMediaType(mediaType, season, episode);
        _season = season;
        _episode = episode;

        Title = LocalizationService.Text("DownloadSubtitles");
        CloseButtonText = LocalizationService.Text("Close");
        DefaultButton = ContentDialogButton.Close;
        RequestedTheme = ThemeService.ElementTheme;
        FlowDirection = LocalizationService.FlowDirection;
        Resources["ContentDialogMaxWidth"] = 640d;

        var rootGrid = new Grid
        {
            RowSpacing = 12,
            MinWidth = 480,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 380,
            MaxHeight = 540
        };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header info: media title and file name
        var headerPanel = new StackPanel { Spacing = 2 };
        var titleBlock = new TextBlock
        {
            Text = _displayTitle,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var fileBlock = new TextBlock
        {
            Text = Path.GetFileName(_targetMediaFilePath),
            FontSize = 12,
            Style = (Style)XamlApplication.Current.Resources["SecondaryCaptionTextStyle"],
            FlowDirection = FlowDirection.LeftToRight,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        headerPanel.Children.Add(titleBlock);
        headerPanel.Children.Add(fileBlock);
        Grid.SetRow(headerPanel, 0);
        rootGrid.Children.Add(headerPanel);

        // Filter tabs row: SelectorBar (All · Arabic · English)  ...  [ Browse local subtitle... ]
        var topBarGrid = new Grid
        {
            ColumnSpacing = 8
        };
        topBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var initialPreference = AppServices.IsAvailable
            ? AppServices.Settings.CurrentPreferredSubtitleLanguage()
            : "ar,en";
        _currentFilter = initialPreference is "ar" or "en" ? initialPreference : "all";

        var allItem = new SelectorBarItem { Text = LocalizationService.Text("FilterAll"), Tag = "all" };
        var arItem = new SelectorBarItem { Text = LocalizationService.Text("FilterArabic"), Tag = "ar" };
        var enItem = new SelectorBarItem { Text = LocalizationService.Text("FilterEnglish"), Tag = "en" };

        _filterSelector = new SelectorBar
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        _filterSelector.Items.Add(allItem);
        _filterSelector.Items.Add(arItem);
        _filterSelector.Items.Add(enItem);
        _filterSelector.SelectedItem = _currentFilter switch
        {
            "ar" => arItem,
            "en" => enItem,
            _ => allItem
        };
        _filterSelector.SelectionChanged += (sender, args) =>
        {
            if (sender.SelectedItem is SelectorBarItem { Tag: string tag } &&
                !string.Equals(_currentFilter, tag, StringComparison.Ordinal))
            {
                _currentFilter = tag;
                ApplyFilter();
            }
        };
        Grid.SetColumn(_filterSelector, 0);
        topBarGrid.Children.Add(_filterSelector);

        _browseLocalBtn = CreateBrowseLocalButton();
        _browseLocalBtn.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_browseLocalBtn, 1);
        topBarGrid.Children.Add(_browseLocalBtn);

        Grid.SetRow(topBarGrid, 1);
        rootGrid.Children.Add(topBarGrid);

        // Feedback / InfoBar
        _infoBar = new InfoBar
        {
            IsOpen = false,
            IsClosable = true,
            Severity = InfoBarSeverity.Informational
        };
        Grid.SetRow(_infoBar, 2);
        rootGrid.Children.Add(_infoBar);

        // Loading panel
        _loadingPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 12,
            Margin = new Thickness(0, 40, 0, 40),
            Visibility = Visibility.Visible
        };
        var ring = new ProgressRing
        {
            Width = 36,
            Height = 36,
            IsActive = true
        };
        var loadingText = new TextBlock
        {
            Text = LocalizationService.Text("SearchingSubtitles"),
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            Style = (Style)XamlApplication.Current.Resources["SecondaryBodyTextStyle"]
        };
        _loadingPanel.Children.Add(ring);
        _loadingPanel.Children.Add(loadingText);
        Grid.SetRow(_loadingPanel, 3);
        rootGrid.Children.Add(_loadingPanel);

        // Empty state panel
        _emptyPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 8,
            Margin = new Thickness(0, 40, 0, 40),
            Visibility = Visibility.Collapsed
        };
        var emptyIcon = new FontIcon
        {
            Glyph = "\uE190",
            FontSize = 32,
            Opacity = 0.5,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var emptyText = new TextBlock
        {
            Text = LocalizationService.Text("NoSubtitlesFound"),
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            Style = (Style)XamlApplication.Current.Resources["SecondaryBodyTextStyle"]
        };
        _emptyBrowseLocalBtn = CreateBrowseLocalButton();
        _emptyBrowseLocalBtn.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyBrowseLocalBtn.Margin = new Thickness(0, 8, 0, 0);

        _emptyPanel.Children.Add(emptyIcon);
        _emptyPanel.Children.Add(emptyText);
        _emptyPanel.Children.Add(_emptyBrowseLocalBtn);
        Grid.SetRow(_emptyPanel, 3);
        rootGrid.Children.Add(_emptyPanel);

        // Candidates ListView
        _candidateList = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            Visibility = Visibility.Collapsed,
            Padding = new Thickness(0, 4, 0, 4)
        };
        Grid.SetRow(_candidateList, 3);
        rootGrid.Children.Add(_candidateList);

        Content = rootGrid;

        // B4-L1: guard the async-void entry point; a throw in the search prologue
        // must show in the dialog, not crash the app.
        Loaded += async (_, _) =>
        {
            try
            {
                await StartSearchAsync();
            }
            catch (Exception)
            {
                if (!_isClosing)
                {
                    _loadingPanel.Visibility = Visibility.Collapsed;
                    _infoBar.Severity = InfoBarSeverity.Error;
                    _infoBar.Message = LocalizationService.Text("SubtitlesDownloadFailed");
                    _infoBar.ActionButton = null;
                    _infoBar.IsOpen = true;
                }
            }
        };
        Closing += (_, _) =>
        {
            _isClosing = true;
            CancelAndDispose(ref _searchCts);
            CancelAndDispose(ref _downloadCts);
        };
    }

    private Button CreateBrowseLocalButton()
    {
        var button = new Button
        {
            Height = 30,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 0, 10, 0),
            Style = (Style)XamlApplication.Current.Resources["SubtleControlButtonStyle"]
        };
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };
        content.Children.Add(new FontIcon { Glyph = "\uE8E5", FontSize = 12 });
        content.Children.Add(new TextBlock
        {
            Text = LocalizationService.Text("BrowseLocalSubtitle"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        });
        button.Content = content;
        button.Click += BrowseLocalButton_Click;
        return button;
    }

    private async Task StartSearchAsync()
    {
        if (!AppSettingsStore.IsSubDlConfigured())
        {
            _filterSelector.Visibility = Visibility.Collapsed;
            _loadingPanel.Visibility = Visibility.Collapsed;
            _emptyPanel.Visibility = Visibility.Collapsed;
            _candidateList.Visibility = Visibility.Collapsed;

            var openSettingsBtn = new Button
            {
                Content = LocalizationService.Text("OpenSettingsAction"),
                Style = (Style)XamlApplication.Current.Resources["SubtleControlButtonStyle"]
            };
            openSettingsBtn.Click += (sender, args) =>
            {
                Hide();
                AppToastService.Navigate("settings:subdl");
            };

            _infoBar.Severity = InfoBarSeverity.Warning;
            _infoBar.Message = LocalizationService.Text("SubDlKeyRequired");
            _infoBar.ActionButton = openSettingsBtn;
            _infoBar.IsOpen = true;
            return;
        }

        _filterSelector.Visibility = Visibility.Visible;
        _loadingPanel.Visibility = Visibility.Visible;
        _emptyPanel.Visibility = Visibility.Collapsed;
        _candidateList.Visibility = Visibility.Collapsed;
        _infoBar.ActionButton = null;
        _infoBar.IsOpen = false;

        CancelAndDispose(ref _searchCts);
        var searchCts = new CancellationTokenSource();
        _searchCts = searchCts;
        var ct = searchCts.Token;

        try
        {
            string? imdbId = null;
            var rawExternalId = _externalId?.Trim();
            var isLocalPlaceholder = string.IsNullOrWhiteSpace(rawExternalId) ||
                                     rawExternalId.StartsWith("local:", StringComparison.OrdinalIgnoreCase);

            if (!isLocalPlaceholder && rawExternalId is not null)
            {
                if (rawExternalId.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
                {
                    imdbId = rawExternalId;
                }
                else if (AppServices.TmdbClient.IsConfigured)
                {
                    try
                    {
                        // SubDL expects the series-level IMDb ID (with season_number & episode_number parameters),
                        // not an episode-level IMDb ID. If TMDB fails transiently, fall back to TMDB numeric ID.
                        imdbId = await AppServices.TmdbClient.GetImdbIdAsync(
                            _mediaType,
                            rawExternalId,
                            season: null,
                            episode: null,
                            ct).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        imdbId = null;
                    }
                }
            }

            var queryId = imdbId
                ?? (!isLocalPlaceholder ? rawExternalId : null)
                ?? NormalizeSearchTitle(_displayTitle, _mediaType);

            var candidates = await AppServices.SubtitleClient.SearchAsync(
                queryId,
                _mediaType,
                _season,
                _episode,
                "ar,en",
                ct).ConfigureAwait(true);

            if (_isClosing || ct.IsCancellationRequested)
            {
                return;
            }

            _allCandidates = candidates ?? Array.Empty<RemoteSubtitleCandidate>();
            _loadingPanel.Visibility = Visibility.Collapsed;

            ApplyFilter();
        }
        catch (OperationCanceledException) when (_isClosing || ct.IsCancellationRequested)
        {
            // Dialog was closed or search superseded
        }
        catch (Exception ex)
        {
            if (_isClosing)
            {
                return;
            }

            _loadingPanel.Visibility = Visibility.Collapsed;
            _emptyPanel.Visibility = Visibility.Collapsed;
            _candidateList.Visibility = Visibility.Collapsed;

            var retryBtn = new Button
            {
                Content = LocalizationService.Text("Retry"),
                Style = (Style)XamlApplication.Current.Resources["SubtleControlButtonStyle"]
            };
            retryBtn.Click += async (sender, args) =>
            {
                try
                {
                    await StartSearchAsync();
                }
                catch (Exception)
                {
                    // StartSearchAsync surfaces its own failures in the InfoBar.
                }
            };

            _infoBar.Severity = InfoBarSeverity.Error;
            _infoBar.Message = MetadataErrorText.For(ex);
            _infoBar.ActionButton = retryBtn;
            _infoBar.IsOpen = true;
        }
    }

    private void ApplyFilter()
    {
        IEnumerable<RemoteSubtitleCandidate> filtered = _allCandidates;
        if (_currentFilter == "ar")
        {
            filtered = _allCandidates.Where(c => string.Equals(c.LanguageCode, "ar", StringComparison.OrdinalIgnoreCase));
        }
        else if (_currentFilter == "en")
        {
            filtered = _allCandidates.Where(c => string.Equals(c.LanguageCode, "en", StringComparison.OrdinalIgnoreCase));
        }

        var list = filtered.ToList();
        RenderCandidates(list);
    }

    private void RenderCandidates(IReadOnlyList<RemoteSubtitleCandidate> candidates)
    {
        _candidateList.Items.Clear();

        if (candidates.Count == 0)
        {
            _emptyPanel.Visibility = Visibility.Visible;
            _candidateList.Visibility = Visibility.Collapsed;
            return;
        }

        _emptyPanel.Visibility = Visibility.Collapsed;
        _candidateList.Visibility = Visibility.Visible;

        foreach (var c in candidates)
        {
            _candidateList.Items.Add(CreateCandidateRow(c));
        }
    }

    private FrameworkElement CreateCandidateRow(RemoteSubtitleCandidate candidate)
    {
        var border = new Border
        {
            Background = ThemeService.ResolveThemeBrush("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ThemeService.ResolveThemeBrush("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 8)
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Left column: badges + release name
        var leftStack = new StackPanel
        {
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };

        var badgesRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };

        // Language pill
        bool isArabic = string.Equals(candidate.LanguageCode, "ar", StringComparison.OrdinalIgnoreCase);
        var badgeCode = string.IsNullOrWhiteSpace(candidate.LanguageCode)
            ? "SUB"
            : candidate.LanguageCode.Trim().ToUpperInvariant();
        var langBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 2, 8, 2),
            Background = isArabic
                ? ThemeService.ResolveThemeBrush("BadgeSuccessBackgroundBrush")
                : ThemeService.ResolveThemeBrush("ControlFillColorSecondaryBrush"),
            BorderBrush = isArabic
                ? ThemeService.ResolveThemeBrush("BadgeSuccessBorderBrush")
                : ThemeService.ResolveThemeBrush("ControlStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1)
        };
        var langText = new TextBlock
        {
            Text = badgeCode,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = isArabic
                ? ThemeService.ResolveThemeBrush("BadgeSuccessForegroundBrush")
                : ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush")
        };
        langBorder.Child = langText;
        badgesRow.Children.Add(langBorder);

        // SDH / HI pill
        if (candidate.IsHearingImpaired)
        {
            var sdhBorder = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Background = ThemeService.ResolveThemeBrush("ControlFillColorSecondaryBrush"),
                BorderBrush = ThemeService.ResolveThemeBrush("ControlStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1)
            };
            var sdhText = new TextBlock
            {
                Text = "SDH",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush")
            };
            sdhBorder.Child = sdhText;
            badgesRow.Children.Add(sdhBorder);
        }

        // Author / Uploader pill
        if (!string.IsNullOrWhiteSpace(candidate.Author))
        {
            var authorBorder = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Background = ThemeService.ResolveThemeBrush("SubtleFillColorSecondaryBrush")
            };
            var authorStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center
            };
            authorStack.Children.Add(new FontIcon
            {
                Glyph = "\uE77B",
                FontSize = 11,
                Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            authorStack.Children.Add(new TextBlock
            {
                Text = candidate.Author.Trim(),
                FontSize = 11,
                Foreground = ThemeService.ResolveThemeBrush("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxLines = 1,
                VerticalAlignment = VerticalAlignment.Center
            });
            authorBorder.Child = authorStack;
            badgesRow.Children.Add(authorBorder);
        }

        leftStack.Children.Add(badgesRow);

        var releaseNameBlock = new TextBlock
        {
            Text = candidate.ReleaseName,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FlowDirection = FlowDirection.LeftToRight
        };
        leftStack.Children.Add(releaseNameBlock);

        Grid.SetColumn(leftStack, 0);
        grid.Children.Add(leftStack);

        // Right column: Download button with ProgressRing
        var actionPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 8,
            Margin = new Thickness(12, 0, 0, 0)
        };

        var downloadBtn = new Button
        {
            Height = 30,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 0, 8, 0),
            Style = (Style)XamlApplication.Current.Resources["SubtleControlButtonStyle"]
        };
        var btnContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };
        btnContent.Children.Add(new FontIcon { Glyph = "\uE896", FontSize = 13 });
        btnContent.Children.Add(new TextBlock
        {
            Text = LocalizationService.Text("DownloadSubtitle"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        downloadBtn.Content = btnContent;

        var downloadRing = new ProgressRing
        {
            Width = 20,
            Height = 20,
            IsActive = false,
            Visibility = Visibility.Collapsed
        };

        downloadBtn.Click += async (_, _) =>
        {
            if (_isDownloading || _isClosing)
            {
                return;
            }

            _isDownloading = true;
            _candidateList.IsEnabled = false;
            _infoBar.ActionButton = null;
            _infoBar.IsOpen = false;
            downloadBtn.IsEnabled = false;
            downloadBtn.Visibility = Visibility.Collapsed;
            downloadRing.Visibility = Visibility.Visible;
            downloadRing.IsActive = true;

            CancelAndDispose(ref _downloadCts);
            var downloadCts = new CancellationTokenSource();
            _downloadCts = downloadCts;
            var ct = downloadCts.Token;

            try
            {
                var bytes = await AppServices.SubtitleClient.DownloadArchiveAsync(candidate.DownloadUrl, ct).ConfigureAwait(true);
                // B4-H2: pass the target season/episode (candidate's only as a
                // fallback) so a season-pack/multi-language archive extracts the
                // matching entry instead of the first .srt in zip order.
                await AppServices.SubtitleDownloader.SaveSubtitleAsync(
                    bytes, _targetMediaFilePath, candidate.LanguageCode, ct,
                    season: _season ?? candidate.Season,
                    episode: _episode ?? candidate.Episode).ConfigureAwait(true);

                DownloadedSuccess = true;
                Hide();
            }
            catch (OperationCanceledException) when (_isClosing || ct.IsCancellationRequested)
            {
                // Dialog closed or download cancelled
            }
            catch (Exception ex)
            {
                if (!_isClosing)
                {
                    _infoBar.Severity = InfoBarSeverity.Error;
                    _infoBar.Message = ex is SubtitleServiceException or System.Net.Http.HttpRequestException or TimeoutException
                        ? MetadataErrorText.For(ex)
                        : LocalizationService.Text("SubtitlesDownloadFailed");
                    _infoBar.ActionButton = null;
                    _infoBar.IsOpen = true;
                }
            }
            finally
            {
                _isDownloading = false;
                if (ReferenceEquals(_downloadCts, downloadCts))
                {
                    CancelAndDispose(ref _downloadCts);
                }
                else
                {
                    downloadCts.Dispose();
                }

                if (!_isClosing && !DownloadedSuccess)
                {
                    _candidateList.IsEnabled = true;
                    downloadBtn.IsEnabled = true;
                    downloadBtn.Visibility = Visibility.Visible;
                    downloadRing.IsActive = false;
                    downloadRing.Visibility = Visibility.Collapsed;
                }
            }
        };

        actionPanel.Children.Add(downloadBtn);
        actionPanel.Children.Add(downloadRing);

        Grid.SetColumn(actionPanel, 1);
        grid.Children.Add(actionPanel);

        border.Child = grid;
        return border;
    }

    private async void BrowseLocalButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading || _isClosing || string.IsNullOrWhiteSpace(_targetMediaFilePath))
        {
            return;
        }

        // B4-M3: claim the busy flag before the picker opens, not after it returns,
        // so a second click during picking cannot start a parallel copy.
        _isDownloading = true;
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".srt");
            picker.FileTypeFilter.Add(".ass");
            picker.FileTypeFilter.Add(".vtt");
            picker.FileTypeFilter.Add(".sub");
            picker.FileTypeFilter.Add(".ssa");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.WindowHandle);

            var picked = await picker.PickSingleFileAsync();
            if (picked is null || _isClosing || string.IsNullOrWhiteSpace(picked.Path))
            {
                return;
            }

            _browseLocalBtn.IsEnabled = false;
            _emptyBrowseLocalBtn.IsEnabled = false;
            _candidateList.IsEnabled = false;
            _infoBar.ActionButton = null;
            _infoBar.IsOpen = false;

            var sourcePath = picked.Path;
            var langCode = InferLanguageCode(sourcePath, _currentFilter);
            var targetMediaPath = _targetMediaFilePath;

            await Task.Run(() =>
            {
                if (PathSafetyGuards.HasAlternateDataStream(sourcePath))
                {
                    throw new InvalidOperationException("Subtitle source path contains an unsupported alternate data stream.");
                }

                var canonicalSourcePath = Path.GetFullPath(sourcePath);
                if (PathSafetyGuards.IsReparsePoint(canonicalSourcePath))
                {
                    throw new InvalidOperationException("Subtitle source path cannot be a symbolic link or reparse point.");
                }

                var sourceInfo = new FileInfo(canonicalSourcePath);
                if (!sourceInfo.Exists)
                {
                    throw new LocalSubtitleValidationException("SubtitleLocalFileMissing");
                }

                const long maxSubtitleFileBytes = 25L * 1024 * 1024;
                if (sourceInfo.Length > maxSubtitleFileBytes)
                {
                    throw new LocalSubtitleValidationException("SubtitleLocalFileTooLarge");
                }

                var canonicalMediaPath = Path.GetFullPath(targetMediaPath);
                var targetDir = Path.GetDirectoryName(canonicalMediaPath);
                if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
                {
                    throw new LocalSubtitleValidationException("SubtitleLocalTargetDirMissing");
                }

                if (PathSafetyGuards.IsReparsePoint(targetDir))
                {
                    throw new InvalidOperationException("Target media directory cannot be a symbolic link or reparse point.");
                }

                var ext = Path.GetExtension(canonicalSourcePath).ToLowerInvariant();
                if (ext is not (".srt" or ".ass" or ".vtt" or ".sub" or ".ssa"))
                {
                    throw new LocalSubtitleValidationException("SubtitleLocalUnsupportedFormat");
                }

                var destPath = SubtitleDownloadService.GenerateSubtitlePath(canonicalMediaPath, langCode, ext);
                var canonicalDestPath = Path.GetFullPath(destPath);

                var resolvedTargetDir = Path.GetDirectoryName(canonicalDestPath);
                var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (string.IsNullOrWhiteSpace(resolvedTargetDir) ||
                    !string.Equals(
                        Path.TrimEndingDirectorySeparator(resolvedTargetDir),
                        Path.TrimEndingDirectorySeparator(targetDir),
                        pathComparison))
                {
                    throw new InvalidOperationException("Subtitle destination escaped target media directory.");
                }

                // B4-M1/M2: local picks go through the same content validation and
                // encoding normalization as remote downloads (a Windows-1256 Arabic
                // .srt picked locally used to stay 1256; a 0-byte/renamed file used
                // to be copied as success). Files above the normalization cap keep
                // their bytes but are still validated.
                // D-M1 (2026-12-31): bounded streaming read — the stat cap
                // above does not stop a file that grows (or is swapped)
                // between stat and read from being buffered whole.
                var rawBytes = ReadLocalSubtitleBounded(canonicalSourcePath, maxSubtitleFileBytes);
                SubtitleDownloadService.ValidateSubtitleContent(rawBytes, ext);
                var contentBytes = rawBytes.Length <= SubtitleDownloadService.MaxSubtitleBytes
                    ? SubtitleDownloadService.NormalizeEncoding(rawBytes, langCode, ext)
                    : rawBytes;

                // B4-M3: stage to a temp file in the target directory, then move
                // no-overwrite — a disk-full/NAS-drop/exit mid-copy must not leave a
                // truncated file under the canonical subtitle name.
                // D-M1: same `.tbdmovies-{guid}.tmp` shape as
                // SubtitleDownloadService — embedding the media stem could
                // overflow the 255-char component limit on long filenames,
                // and the old name was invisible to CrashTempFileInspector's
                // `*.tbdmovies-*.tmp` sweep.
                var tempPath = Path.Combine(targetDir, $".tbdmovies-{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllBytes(tempPath, contentBytes);

                    var baseName = Path.GetFileNameWithoutExtension(canonicalDestPath);
                    for (var attempt = 1; attempt <= 100; attempt++)
                    {
                        var candidateDestPath = attempt == 1
                            ? canonicalDestPath
                            : Path.Combine(targetDir, $"{baseName}.{attempt}{ext}");
                        if (File.Exists(candidateDestPath))
                        {
                            continue;
                        }

                        if (PathSafetyGuards.HasAlternateDataStream(candidateDestPath) ||
                            PathSafetyGuards.IsReparsePoint(candidateDestPath))
                        {
                            throw new InvalidOperationException("Subtitle destination path is unsafe.");
                        }

                        try
                        {
                            File.Move(tempPath, candidateDestPath, overwrite: false);
                            return;
                        }
                        catch (IOException) when (File.Exists(candidateDestPath))
                        {
                            // Another save claimed this slot; try the next index.
                        }
                    }

                    throw new IOException("Unable to allocate a unique subtitle filename after 100 attempts.");
                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        try { File.Delete(tempPath); } catch { }
                    }
                }
            });

            if (_isClosing)
            {
                return;
            }

            DownloadedSuccess = true;
            Hide();
        }
        catch (LocalSubtitleValidationException validationEx)
        {
            if (!_isClosing)
            {
                _infoBar.Severity = InfoBarSeverity.Error;
                _infoBar.Message = LocalizationService.Text(validationEx.LocalizationKey);
                _infoBar.ActionButton = null;
                _infoBar.IsOpen = true;
            }
        }
        catch (Exception)
        {
            if (!_isClosing)
            {
                _infoBar.Severity = InfoBarSeverity.Error;
                _infoBar.Message = LocalizationService.Text("SubtitlesDownloadFailed");
                _infoBar.ActionButton = null;
                _infoBar.IsOpen = true;
            }
        }
        finally
        {
            _isDownloading = false;
            if (!_isClosing && !DownloadedSuccess)
            {
                _browseLocalBtn.IsEnabled = true;
                _emptyBrowseLocalBtn.IsEnabled = true;
                _candidateList.IsEnabled = true;
            }
        }
    }

    private static string NormalizeMediaType(string? mediaType, int? season, int? episode)
    {
        if (season.HasValue || episode.HasValue)
        {
            return "tv";
        }

        return mediaType?.Trim().ToLowerInvariant() switch
        {
            "tv" or "episode" or "show" or "series" => "tv",
            _ => "movie"
        };
    }

    // B4-M4: only known language tokens count, and qualifier tokens are skipped so
    // Movie.ar.forced.srt keeps its Arabic identity. The old inference accepted any
    // trailing token (Movie.2024.srt -> language "2024", Movie.WEBDL.srt -> "webdl").
    private static readonly Dictionary<string, string> KnownLanguageTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ar"] = "ar", ["ara"] = "ar", ["arabic"] = "ar",
        ["en"] = "en", ["eng"] = "en", ["english"] = "en",
        ["fr"] = "fr", ["fra"] = "fr", ["fre"] = "fr", ["french"] = "fr",
        ["de"] = "de", ["deu"] = "de", ["ger"] = "de", ["german"] = "de",
        ["es"] = "es", ["spa"] = "es", ["spanish"] = "es",
        ["it"] = "it", ["ita"] = "it", ["italian"] = "it",
        ["pt"] = "pt", ["por"] = "pt", ["portuguese"] = "pt",
        ["ru"] = "ru", ["rus"] = "ru", ["russian"] = "ru",
        ["ja"] = "ja", ["jpn"] = "ja", ["japanese"] = "ja",
        ["ko"] = "ko", ["kor"] = "ko", ["korean"] = "ko",
        ["zh"] = "zh", ["chi"] = "zh", ["zho"] = "zh", ["chinese"] = "zh",
        ["hi"] = "hi", ["hin"] = "hi", ["hindi"] = "hi",
        ["tr"] = "tr", ["tur"] = "tr", ["turkish"] = "tr",
        ["nl"] = "nl", ["nld"] = "nl", ["dut"] = "nl", ["dutch"] = "nl",
        ["pl"] = "pl", ["pol"] = "pl", ["polish"] = "pl",
        ["sv"] = "sv", ["swe"] = "sv", ["swedish"] = "sv",
        ["da"] = "da", ["dan"] = "da", ["danish"] = "da",
        ["no"] = "no", ["nor"] = "no", ["norwegian"] = "no",
        ["fi"] = "fi", ["fin"] = "fi", ["finnish"] = "fi",
        ["cs"] = "cs", ["ces"] = "cs", ["cze"] = "cs", ["czech"] = "cs",
        ["el"] = "el", ["ell"] = "el", ["gre"] = "el", ["greek"] = "el",
        ["he"] = "he", ["heb"] = "he", ["hebrew"] = "he",
        ["id"] = "id", ["ind"] = "id", ["indonesian"] = "id",
        ["ms"] = "ms", ["msa"] = "ms", ["may"] = "ms", ["malay"] = "ms",
        ["th"] = "th", ["tha"] = "th", ["thai"] = "th",
        ["vi"] = "vi", ["vie"] = "vi", ["vietnamese"] = "vi",
        ["uk"] = "uk", ["ukr"] = "uk", ["ukrainian"] = "uk",
        ["fa"] = "fa", ["fas"] = "fa", ["per"] = "fa", ["persian"] = "fa",
        ["ur"] = "ur", ["urd"] = "ur", ["urdu"] = "ur",
    };

    private static readonly HashSet<string> SubtitleQualifierTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "forced", "sdh", "cc", "full", "default", "foreign", "signs", "songs"
    };

    private static string InferLanguageCode(string sourcePath, string currentFilter)
    {
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        if (!string.IsNullOrWhiteSpace(stem))
        {
            var parts = stem.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
            // Scan from the end, skipping qualifiers only: the first non-qualifier
            // token decides, so a year/quality token stops the scan instead of
            // letting a title word masquerade as a language.
            for (var i = parts.Length - 1; i >= 1; i--)
            {
                if (SubtitleQualifierTokens.Contains(parts[i]))
                {
                    continue;
                }

                if (KnownLanguageTokens.TryGetValue(parts[i], out var language))
                {
                    return language;
                }

                break;
            }
        }

        return currentFilter is "ar" or "en" ? currentFilter : "sub";
    }

    private static string NormalizeSearchTitle(string displayTitle, string mediaType)
    {
        if (string.IsNullOrWhiteSpace(displayTitle))
        {
            return string.Empty;
        }

        var trimmed = displayTitle.Trim();
        if (string.Equals(mediaType, "tv", StringComparison.OrdinalIgnoreCase))
        {
            var dashIdx = trimmed.LastIndexOf(" - S", StringComparison.OrdinalIgnoreCase);
            if (dashIdx > 0)
            {
                return trimmed[..dashIdx].Trim();
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Reads a locally picked subtitle with a hard byte cap enforced while
    /// streaming (D-M1): rejects cleanly with the existing too-large
    /// message instead of buffering an unbounded file into RAM.
    /// </summary>
    private static byte[] ReadLocalSubtitleBounded(string path, long maxBytes)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        long totalRead = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new LocalSubtitleValidationException("SubtitleLocalFileTooLarge");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        var current = Interlocked.Exchange(ref cts, null);
        if (current is null)
        {
            return;
        }

        try { current.Cancel(); } catch { }
        current.Dispose();
    }

    /// <summary>
    /// Shows the subtitle dialog coordinated with other ContentDialogs in the application.
    /// Returns true if a subtitle was successfully downloaded and saved.
    /// </summary>
    public static async Task<bool> ShowAsync(
        FrameworkElement parent,
        string title,
        string targetMediaFilePath,
        string? externalId,
        string mediaType,
        int? season = null,
        int? episode = null)
    {
        var dialog = new SubtitleDialog(title, targetMediaFilePath, externalId, mediaType, season, episode)
        {
            XamlRoot = parent.XamlRoot
        };

        await ContentDialogCoordinator.ShowAsync(dialog).ConfigureAwait(true);
        return dialog.DownloadedSuccess;
    }

    private sealed class LocalSubtitleValidationException(string localizationKey) : Exception
    {
        public string LocalizationKey { get; } = localizationKey;
    }
}
