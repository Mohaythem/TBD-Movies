using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using TBDMovies.Application.Diagnostics;
using TBDMovies.UI.Models;
using TBDMovies.Application.External;
using TBDMovies.Application.Trakt;
using TBDMovies.Application.Configuration;
using TBDMovies.Application.Services;
using TBDMovies.Domain.Library.Personal;
using TBDMovies.UI.Services;
using UiLanguage = TBDMovies.Domain.Configuration.UiLanguage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace TBDMovies.UI.Views;

public sealed partial class SettingsPage : Page, ILocalizableView, IActivatableView, IDeactivatableView
{
    private bool _editingCredential;
    private bool _credentialBusy;
    private CancellationTokenSource? _credentialRequest;
    private CancellationTokenSource? _traktAuthCts;
    private CancellationTokenSource? _traktActionCts;
    private string? _validatedVerificationUrl;
    private int _traktGeneration;
    private bool _traktBusy;
    private bool _editingTraktConfig;
    private (string ClientId, string RedirectUri)? _lastLoadedTraktConfig;
    private string? _lastExportedFilePath;
    private string? _lastBackupFilePath;
    private CancellationTokenSource? _folderProbeCts;
    private CancellationTokenSource? _detectPlayersCts;
    private long _folderProbeGeneration;
    private long _backupsFlyoutGeneration;
    // One shared claim for every whole-database maintenance action (clear history, clear
    // library, create backup, restore). Separate clear/restore claims let a clear confirmed
    // during a restore run against whichever database file was live mid-swap.
    private int _dbMaintenanceBusy;
    // D-A24: claim for the clear-ignored confirm so a double-click cannot
    // queue a second confirm that clears newly-ignored files under a stale count.
    private int _clearIgnoredBusy;

    private bool TryClaimDbMaintenance()
    {
        if (Interlocked.Exchange(ref _dbMaintenanceBusy, 1) == 1)
        {
            return false;
        }

        ClearHistoryButton.IsEnabled = false;
        ClearLibraryButton.IsEnabled = false;
        CreateBackupButton.IsEnabled = false;
        RestoreBackupButton.IsEnabled = false;
        return true;
    }

    private void ReleaseDbMaintenance()
    {
        Interlocked.Exchange(ref _dbMaintenanceBusy, 0);
        ClearHistoryButton.IsEnabled = true;
        ClearLibraryButton.IsEnabled = true;
        CreateBackupButton.IsEnabled = true;
        RestoreBackupButton.IsEnabled = true;
    }

    public void Deactivate()
    {
        _credentialRequest?.Cancel();
        _editingCredential = false;
        TokenBox.Password = string.Empty;
        _editingTraktConfig = false;
        _lastLoadedTraktConfig = null;
        TraktClientIdBox.Password = string.Empty;
        TraktClientIdBox.PlaceholderText = string.Empty;
        TraktRedirectUriBox.Text = string.Empty;
        TmdbFeedback.IsOpen = false;
        Interlocked.Increment(ref _traktGeneration);
        _traktAuthCts?.Cancel();
        _traktActionCts?.Cancel();
        _traktAuthCts = null;
        _traktActionCts = null;
        _traktBusy = false;
        TraktDeviceAuthPanel.Visibility = Visibility.Collapsed;
        TraktFeedback.IsOpen = false;
        SubDlApiKeyBox.Password = string.Empty;
        SubDlFeedback.IsOpen = false;
        ExportFeedbackInfoBar.IsOpen = false;
        BackupFeedbackInfoBar.IsOpen = false;
        var refreshMetadataCts = _refreshMetadataCts;
        if (refreshMetadataCts is not null)
        {
            try { refreshMetadataCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _folderProbeGeneration++;
        _backupsFlyoutGeneration++;
        var folderProbeCts = _folderProbeCts;
        _folderProbeCts = null;
        if (folderProbeCts is not null)
        {
            try { folderProbeCts.Cancel(); }
            catch (ObjectDisposedException) { }
            folderProbeCts.Dispose();
        }
        var detectPlayersCts = _detectPlayersCts;
        _detectPlayersCts = null;
        if (detectPlayersCts is not null)
        {
            try { detectPlayersCts.Cancel(); }
            catch (ObjectDisposedException) { }
            detectPlayersCts.Dispose();
        }
        DetectPlayersInfoBar.IsOpen = false;
        DetectPlayersInfoBar.Visibility = Visibility.Collapsed;
        var updateCheckCts = _manualUpdateCheckCts;
        _manualUpdateCheckCts = null;
        if (updateCheckCts is not null)
        {
            try { updateCheckCts.Cancel(); }
            catch (ObjectDisposedException) { }
            updateCheckCts.Dispose();
        }
        UpdateStatusInfoBar.IsOpen = false;
        UpdateStatusInfoBar.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// True until the page has pushed the stored theme and language into the two selectors.
    /// <para>
    /// A ComboBox raises SelectionChanged for its initial selection while the XAML is still being
    /// parsed - before the constructor body runs - and the first item is Dark / English. Without this
    /// starting true, that initial event would look like a user choice and overwrite the preference
    /// the shell had just restored.
    /// </para>
    /// </summary>
    private bool _isSyncing = true;

    /// <summary>
    /// False until the user has actually opened this page. A ComboBox whose items have not been
    /// realized yet can raise SelectionChanged late - after the sync flag has been cleared - and report
    /// its first item rather than the index that was assigned. Treating that as a user choice is what
    /// silently reset the stored language to English on startup.
    /// </summary>
    private bool _hasBeenShown;

    public SettingsPage()
    {
        this.InitializeComponent();
        SettingsTabs.SelectedItem = TabGeneralItem;
        UpdateTabVisibility("general");
        ApplyLocalization();
    }

    public event EventHandler? OperationsLogRequested;
    public event EventHandler<TBDMovies.Application.Updates.AppUpdateReleaseInfo>? UpdateInstallRequested;

    /// <summary>Raised when the user turns auto-check-for-updates on, so the shell can schedule a check without waiting for the next app restart.</summary>
    public event EventHandler? AutoCheckUpdatesEnabled;

    private CancellationTokenSource? _manualUpdateCheckCts;
    private TBDMovies.Application.Updates.AppUpdateReleaseInfo? _settingsFoundUpdate;

    /// <summary>Raised when the user clicks "Scan now" on a configured media folder row.</summary>
    public event EventHandler<string>? ScanFolderRequested;

    /// <summary>Raised after the catalog is cleared so the cached pages can re-read it.</summary>
    public event EventHandler? LibraryDataChanged;

    public void Activate()
    {
        _hasBeenShown = true;
        SyncSelectors();
        RefreshFolders();
        RefreshTmdbStatus();
        RefreshTraktStatus();
        RefreshSubDlStatus();
    }

    public void ApplyLocalization()
    {
        FlowDirection = LocalizationService.FlowDirection;
        PageTitleText.Text = LocalizationService.Text("Settings");
        TabGeneralItem.Text = LocalizationService.Text("SettingsTabGeneral");
        TabLibraryItem.Text = LocalizationService.Text("SettingsTabLibrary");
        TabIntegrationsItem.Text = LocalizationService.Text("SettingsTabIntegrations");
        TabDataItem.Text = LocalizationService.Text("SettingsTabData");
        TabShortcutsItem.Text = LocalizationService.Text("SettingsTabShortcuts");

        ShortcutsSearchHeadingText.Text = LocalizationService.Text("ShortcutsSearchHeading");
        ShortcutQuickSearchDescText.Text = LocalizationService.Text("ShortcutQuickSearchDesc");
        ShortcutPageSearchDescText.Text = LocalizationService.Text("ShortcutPageSearchDesc");
        ShortcutsNavigationHeadingText.Text = LocalizationService.Text("ShortcutsNavigationHeading");
        ShortcutSwitchPagesDescText.Text = LocalizationService.Text("ShortcutSwitchPagesDesc");
        ShortcutOpenSettingsDescText.Text = LocalizationService.Text("ShortcutOpenSettingsDesc");
        ShortcutGoBackDescText.Text = LocalizationService.Text("ShortcutGoBackDesc");
        ShortcutSwitchSeasonsDescText.Text = LocalizationService.Text("ShortcutSwitchSeasonsDesc");
        ShortcutShowShortcutsDescText.Text = LocalizationService.Text("CommandShowShortcuts");
        ShortcutsActionsHeadingText.Text = LocalizationService.Text("ShortcutsActionsHeading");
        ShortcutPlayDescText.Text = LocalizationService.Text("ShortcutPlayDesc");
        ShortcutSelectAllDescText.Text = LocalizationService.Text("ShortcutSelectAllDesc");
        ShortcutRenameDescText.Text = LocalizationService.Text("ShortcutRenameDesc");
        LoadVersionInfo();

        AppearanceHeadingText.Text = LocalizationService.Text("LanguageAndTitles");
        LanguageLabelText.Text = LocalizationService.Text("Language");
        LanguageHelpText.Text = LocalizationService.Text("LanguageHelp");
        KeepForeignTitlesLabelText.Text = LocalizationService.Text("KeepForeignTitlesLabel");
        KeepForeignTitlesHelpText.Text = LocalizationService.Text("KeepForeignTitlesHelp");
        RefreshAllMetadataLabelText.Text = LocalizationService.Text("RefreshAllMetadataLabel");
        RefreshAllMetadataHelpText.Text = LocalizationService.Text("RefreshAllMetadataHelp");
        RefreshAllMetadataButton.Content = LocalizationService.Text(_isRefreshingAllMetadata ? "Cancel" : "RefreshAllMetadataAction");
        LanguageEnglishItem.Content = LocalizationService.Text("EnglishLanguage");
        LanguageArabicItem.Content = LocalizationService.Text("ArabicLanguage");

        MediaPlayerHeadingText.Text = LocalizationService.Text("MediaPlayer");
        MediaPlayerLabelText.Text = LocalizationService.Text("MediaPlayer");
        MediaPlayerHelpText.Text = LocalizationService.Text("MediaPlayerHelp");
        PlayerDefaultItem.Content = LocalizationService.Text("PlayerSystemDefault");
        PlayerVlcItem.Content = LocalizationService.Text("PlayerVlc");
        PlayerMpcItem.Content = LocalizationService.Text("PlayerMpc");
        PlayerMpvItem.Content = LocalizationService.Text("PlayerMpv");
        PlayerCustomItem.Content = LocalizationService.Text("PlayerCustom");
        CustomPlayerArgsHelpText.Text = LocalizationService.Text("PlayerCustomArgsHelp");
        BrowseCustomPlayerButton.Content = LocalizationService.Text("BrowseEllipsis");
        DetectInstalledPlayersLabelText.Text = LocalizationService.Text("DetectInstalledPlayersLabel");
        DetectInstalledPlayersHelpText.Text = LocalizationService.Text("DetectInstalledPlayersHelp");
        DetectPlayersButton.Content = LocalizationService.Text("DetectInstalledPlayersAction");
        AutoPlayNextEpisodeLabelText.Text = LocalizationService.Text("AutoPlayNextEpisodeLabel");
        AutoPlayNextEpisodeHelpText.Text = LocalizationService.Text("AutoPlayNextEpisodeHelp");
        AmbientRainBackdropLabelText.Text = LocalizationService.Text("AmbientRainBackdropLabel");
        AmbientRainBackdropHelpText.Text = LocalizationService.Text("AmbientRainBackdropHelp");
        UpdatesHeadingText.Text = LocalizationService.Text("UpdatesHeading");
        AutoCheckUpdatesLabelText.Text = LocalizationService.Text("AutoCheckUpdatesLabel");
        AutoCheckUpdatesHelpText.Text = LocalizationService.Text("AutoCheckUpdatesHelp");
        CheckForUpdatesLabelText.Text = LocalizationService.Text("CheckForUpdatesLabel");
        CheckForUpdatesHelpText.Text = LocalizationService.Text("CheckForUpdatesHelp");
        CheckForUpdatesButton.Content = LocalizationService.Text("CheckForUpdatesAction");
        UpdateStatusActionButton.Content = LocalizationService.Text("UpdateNowAction");

        LibraryHeadingText.Text = LocalizationService.Text("LibrarySection");
        MediaFoldersLabelText.Text = LocalizationService.Text("MediaFolders");
        MediaFoldersHelpText.Text = LocalizationService.Text("MediaFoldersHelp");
        AddMediaFolderButton.Content = LocalizationService.Text("AddFolder");
        InboundAutoScanLabelText.Text = LocalizationService.Text("InboundAutoScan");
        InboundAutoScanHelpText.Text = LocalizationService.Text("InboundAutoScanHelp");
        InboundFolderLabelText.Text = LocalizationService.Text("InboundFolderLabel");
        BrowseInboundFolderButton.Content = LocalizationService.Text("BrowseEllipsis");
        ClearInboundFolderButton.Content = LocalizationService.Text("ClearFolder");
        ClearInboundIgnoredButton.Content = LocalizationService.Text("ClearIgnoredList");
        ExportMoviesLabelText.Text = LocalizationService.Text("ExportMoviesList");
        ExportMoviesHelpText.Text = LocalizationService.Text("ExportMoviesListHelp");
        ExportMoviesButtonText.Text = LocalizationService.Text("ExportMovies");
        OpenExportedFolderButton.Content = LocalizationService.Text("OpenFolder");
        OpenBackupFolderButton.Content = LocalizationService.Text("OpenFolder");
        StorageAdvancedHeadingText.Text = LocalizationService.Text("StorageAndHistory");
        DataFolderLabelText.Text = LocalizationService.Text("LibraryDataFolder");
        DataFolderHelpText.Text = LocalizationService.Text("LibraryDataFolderHelp");
        DataFolderPathText.Text = AppServices.DataFolder;
        ToolTipService.SetToolTip(DataFolderPathText, AppServices.DataFolder);
        OpenDataFolderButton.Content = LocalizationService.Text("OpenFolder");

        TmdbHeadingText.Text = LocalizationService.Text("Tmdb");
        TokenLabelText.Text = LocalizationService.Text("ReadAccessToken");
        TokenHelpText.Text = LocalizationService.Text("ReadAccessTokenHelp");
        TokenBox.PlaceholderText = LocalizationService.Text("TmdbTokenPlaceholder");
        UseTokenButton.Content = LocalizationService.Text("TmdbSaveConnect");
        CancelTokenButton.Content = LocalizationService.Text("Cancel");
        ClearTokenButton.Content = LocalizationService.Text("Remove");
        TestConnectionButton.Content = LocalizationService.Text("TestConnection");
        SetupGuideButton.Content = LocalizationService.Text("SetupGuide");

        TraktHeadingText.Text = LocalizationService.Text("Trakt");
        TraktClientIdLabelText.Text = LocalizationService.Text("TraktClientIdLabel");
        TraktClientIdHelpText.Text = LocalizationService.Text("TraktClientIdHelp");
        TraktRedirectUriLabelText.Text = LocalizationService.Text("TraktRedirectUriLabel");
        TraktRedirectUriHelpText.Text = LocalizationService.Text("TraktRedirectUriHelp");
        TraktSaveConfigButton.Content = LocalizationService.Text("TraktSaveConfig");
        TraktCancelConfigButton.Content = LocalizationService.Text("Cancel");
        TraktEditConfigButton.Content = LocalizationService.Text("TraktEditConfig");
        TraktConnectButton.Content = LocalizationService.Text("TraktConnectDevice");
        TraktSyncNowButton.Content = LocalizationService.Text("TraktSyncNow");
        TraktDisconnectButton.Content = LocalizationService.Text("TraktDisconnect");
        TraktCancelAuthButton.Content = LocalizationService.Text("TraktCancelLogin");
        TraktDeviceAuthHeadingText.Text = LocalizationService.Text("TraktDeviceAuthHeading");
        TraktDeviceAuthInstructionsText.Text = LocalizationService.Text("TraktDeviceAuthInstructions");
        TraktOpenVerificationUrlButton.Content = LocalizationService.Text("TraktOpenVerificationUrl");

        ViewLogLabelText.Text = LocalizationService.Text("OperationsLog");
        HistoryHelpText.Text = LocalizationService.Text("OperationsLogHelp");
        ViewLogButton.Content = LocalizationService.Text("ViewOperationsLog");

        DatabaseBackupsHeadingText.Text = LocalizationService.Text("DatabaseBackups");
        CreateBackupLabelText.Text = LocalizationService.Text("CreateBackup");
        CreateBackupHelpText.Text = LocalizationService.Text("CreateBackupHelp");
        CreateBackupButtonText.Text = LocalizationService.Text("CreateBackupButton");
        RestoreBackupLabelText.Text = LocalizationService.Text("RestoreBackup");
        RestoreBackupHelpText.Text = LocalizationService.Text("RestoreBackupHelp");
        RestoreBackupButtonText.Text = LocalizationService.Text("RestoreBackupButton");

        DangerHeadingText.Text = LocalizationService.Text("DangerZone");
        ClearHistoryLabelText.Text = LocalizationService.Text("ClearHistory");
        ClearHistoryHelpText.Text = LocalizationService.Text("ClearHistoryHelp");
        ClearHistoryButton.Content = LocalizationService.Text("Clear");
        ClearLibraryLabelText.Text = LocalizationService.Text("ClearLibraryData");
        ClearLibraryHelpText.Text = LocalizationService.Text("ClearLibraryDataHelp");
        ClearLibraryButton.Content = LocalizationService.Text("Clear");

        SubtitlesHeadingText.Text = LocalizationService.Text("Subtitles");
        SubDlApiKeyLabelText.Text = LocalizationService.Text("SubDlApiKey");
        SubDlApiKeyHelpText.Text = LocalizationService.Text("SubDlApiKeyHelp");
        SaveSubDlApiKeyButtonText.Text = LocalizationService.Text("Save");
        RemoveSubDlApiKeyButtonText.Text = LocalizationService.Text("Remove");
        GetSubDlKeyButtonText.Text = LocalizationService.Text("GetSubDlApiKey");
        PreferredSubtitleLanguageLabelText.Text = LocalizationService.Text("PreferredSubtitleLanguage");
        PreferredSubtitleLanguageHelpText.Text = LocalizationService.Text("PreferredSubtitleLanguageHelp");
        SubtitleLangArabicEnglishItem.Content = LocalizationService.Text("SubtitleLangArabicEnglish");
        SubtitleLangArabicItem.Content = LocalizationService.Text("SubtitleLangArabicOnly");
        SubtitleLangEnglishItem.Content = LocalizationService.Text("SubtitleLangEnglishOnly");

        SyncSelectors();
        RefreshFolders();
        RefreshTmdbStatus();
        RefreshTraktStatus();
        RefreshSubDlStatus();
    }

    private void SettingsTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is SelectorBarItem { Tag: string tag })
        {
            UpdateTabVisibility(tag);
        }
    }

    private int _activeSettingsTabIndex;

    private void UpdateTabVisibility(string activeTag)
    {
        var newIndex = activeTag switch
        {
            "library" => 1,
            "integrations" => 2,
            "data" => 3,
            "shortcuts" => 4,
            _ => 0,
        };
        var direction = newIndex >= _activeSettingsTabIndex ? 1 : -1;
        if (LocalizationService.FlowDirection == FlowDirection.RightToLeft) direction = -direction;
        var tabChanged = newIndex != _activeSettingsTabIndex;
        _activeSettingsTabIndex = newIndex;

        GeneralSectionPanel.Visibility = activeTag == "general" ? Visibility.Visible : Visibility.Collapsed;
        LibrarySectionPanel.Visibility = activeTag == "library" ? Visibility.Visible : Visibility.Collapsed;
        IntegrationsSectionPanel.Visibility = activeTag == "integrations" ? Visibility.Visible : Visibility.Collapsed;
        DataSectionPanel.Visibility = activeTag == "data" ? Visibility.Visible : Visibility.Collapsed;
        ShortcutsSectionPanel.Visibility = activeTag == "shortcuts" ? Visibility.Visible : Visibility.Collapsed;
        Root.ChangeView(null, 0, null, disableAnimation: true);

        if (tabChanged)
        {
            UIElement activePanel = activeTag switch
            {
                "library" => LibrarySectionPanel,
                "integrations" => IntegrationsSectionPanel,
                "data" => DataSectionPanel,
                "shortcuts" => ShortcutsSectionPanel,
                _ => GeneralSectionPanel,
            };
            TBDMovies.UI.Helpers.MotionHelper.AnimateTabSlide(activePanel, direction);
        }
    }

    public void OpenSectionTab(string tabTag)
    {
        var (tag, item) = tabTag switch
        {
            "library" => ("library", TabLibraryItem),
            "data" => ("data", TabDataItem),
            "shortcuts" => ("shortcuts", TabShortcutsItem),
            "integrations" => ("integrations", TabIntegrationsItem),
            _ => ("general", TabGeneralItem),
        };
        SettingsTabs.SelectedItem = item;
        UpdateTabVisibility(tag);
    }

    public void OpenIntegrationSection(string integrationKey)
    {
        SettingsTabs.SelectedItem = TabIntegrationsItem;
        UpdateTabVisibility("integrations");
    }

    private void LoadVersionInfo()
    {
        AppVersionText.Text = "TBD Movies " + AppServices.Version;
    }

    private void SyncSelectors()
    {
        _isSyncing = true;
        LanguageSelector.SelectedIndex = LocalizationService.CurrentLanguage == UiLanguage.Arabic ? 1 : 0;
        if (KeepForeignTitlesToggle is not null && AppServices.IsAvailable)
        {
            KeepForeignTitlesToggle.IsOn = AppSettingsStore.KeepForeignTitlesInEnglish;
        }
        if (AppServices.IsAvailable)
        {
            var playerType = AppServices.PlaybackTracking.ResolvePlayerType();
            PlayerSelector.SelectedIndex = playerType switch
            {
                TBDMovies.Domain.Playback.MediaPlayerType.Vlc => 1,
                TBDMovies.Domain.Playback.MediaPlayerType.Mpc => 2,
                TBDMovies.Domain.Playback.MediaPlayerType.Mpv => 3,
                TBDMovies.Domain.Playback.MediaPlayerType.Custom => 4,
                _ => 0
            };
            CustomPlayerPanel.Visibility = playerType == TBDMovies.Domain.Playback.MediaPlayerType.Custom ? Visibility.Visible : Visibility.Collapsed;
            RefreshPlayerTrackingCapability(playerType);
            CustomPlayerPathBox.Text = AppServices.SettingsStore.Get(SettingsKeys.PlaybackPlayerCustomPath) ?? string.Empty;
            CustomPlayerArgsBox.Text = AppServices.SettingsStore.Get(SettingsKeys.PlaybackPlayerCustomArgs) ?? string.Empty;
            if (AutoPlayNextEpisodeToggle is not null)
            {
                AutoPlayNextEpisodeToggle.IsOn = AppServices.PlaybackTracking.IsAutoPlayNextEpisodeEnabled();
            }
            if (AmbientRainBackdropToggle is not null)
            {
                var rawRain = AppServices.SettingsStore.Get(SettingsKeys.AmbientRainBackdrop);
                AmbientRainBackdropToggle.IsOn = !string.Equals(rawRain, "false", StringComparison.OrdinalIgnoreCase);
            }
            if (AutoCheckUpdatesToggle is not null)
            {
                var rawAutoUpdate = AppServices.SettingsStore.Get(SettingsKeys.AutoCheckForUpdates);
                AutoCheckUpdatesToggle.IsOn = !string.Equals(rawAutoUpdate, "false", StringComparison.OrdinalIgnoreCase);
            }
            var preferredSubLang = AppServices.Settings.CurrentPreferredSubtitleLanguage();
            PreferredSubtitleLanguageSelector.SelectedIndex = preferredSubLang switch
            {
                "ar" => 1,
                "en" => 2,
                _ => 0
            };
        }
        else
        {
            RefreshPlayerTrackingCapability(TBDMovies.Domain.Playback.MediaPlayerType.Default);
            if (AutoPlayNextEpisodeToggle is not null)
            {
                AutoPlayNextEpisodeToggle.IsOn = false;
            }
            if (AutoCheckUpdatesToggle is not null)
            {
                // Effective default is ON; showing OFF here would misreport the setting
                // whenever services are not available yet at sync time.
                AutoCheckUpdatesToggle.IsOn = true;
            }
        }
        _isSyncing = false;
    }

    private void RefreshPlayerTrackingCapability(TBDMovies.Domain.Playback.MediaPlayerType playerType)
    {
        PlayerTrackingCapabilityText.Text = LocalizationService.Text(
            playerType == TBDMovies.Domain.Playback.MediaPlayerType.Custom
                ? "PlayerManualTrackingOnly"
                : "PlayerAutoTrackingSupported");
    }

    /// <summary>
    /// Show credential state without copying a saved secret into any UI control.
    /// </summary>
    private void RefreshTmdbStatus()
    {
        var state = ReadTmdbState();
        var configured = state is TmdbCredentialState.Configured or TmdbCredentialState.AuthenticationFailed;
        TmdbStatusText.Text = LocalizationService.Text(state switch
        {
            TmdbCredentialState.Configured => "TmdbConnected",
            TmdbCredentialState.AuthenticationFailed => "TmdbAuthFailed",
            TmdbCredentialState.StorageUnavailable => "TmdbStorageUnavailable",
            _ => "NotConfigured",
        });
        TmdbStatusHelpText.Text = LocalizationService.Text(state switch
        {
            TmdbCredentialState.Configured => "TmdbSavedHelp",
            TmdbCredentialState.AuthenticationFailed => "TmdbAuthFailedHelp",
            TmdbCredentialState.StorageUnavailable => "TmdbStorageFailureHelp",
            _ => "TmdbNotConfiguredHelp",
        });
        TmdbConnectedDot.Visibility = state == TmdbCredentialState.Configured ? Visibility.Visible : Visibility.Collapsed;
        TmdbMissingDot.Visibility = state == TmdbCredentialState.Configured ? Visibility.Collapsed : Visibility.Visible;
        ChangeTokenButton.Content = LocalizationService.Text(state == TmdbCredentialState.AuthenticationFailed
            ? "TmdbUpdateCredential" : configured ? "TmdbChangeCredential" : "TmdbAddCredential");
        ChangeTokenButton.Visibility = _editingCredential ? Visibility.Collapsed : Visibility.Visible;
        TokenInputPanel.Visibility = _editingCredential ? Visibility.Visible : Visibility.Collapsed;
        UseTokenButton.Visibility = _editingCredential ? Visibility.Visible : Visibility.Collapsed;
        CancelTokenButton.Visibility = _editingCredential ? Visibility.Visible : Visibility.Collapsed;
        ClearTokenButton.Visibility = configured || state == TmdbCredentialState.StorageUnavailable ? Visibility.Visible : Visibility.Collapsed;
        TestConnectionButton.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        ChangeTokenButton.IsEnabled = !_credentialBusy;
        UseTokenButton.IsEnabled = !_credentialBusy;
        CancelTokenButton.IsEnabled = !_credentialBusy;
        ClearTokenButton.IsEnabled = !_credentialBusy;
        TestConnectionButton.IsEnabled = configured && !_credentialBusy;
        TokenBox.IsEnabled = !_credentialBusy;
    }

    private void LanguageSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || !_hasBeenShown)
        {
            return;
        }

        var targetLanguage = LanguageSelector.SelectedIndex == 1 ? UiLanguage.Arabic : UiLanguage.English;
        DispatcherQueue?.TryEnqueue(() =>
        {
            LocalizationService.SetLanguage(targetLanguage);
            LibraryDataChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void KeepForeignTitlesToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || !_hasBeenShown || !AppServices.IsAvailable)
        {
            return;
        }

        AppSettingsStore.SetKeepForeignTitlesInEnglish(KeepForeignTitlesToggle.IsOn);
        AppServices.BumpCatalogRevision();
        LibraryDataChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool _isRefreshingAllMetadata;
    private CancellationTokenSource? _refreshMetadataCts;

    private void RefreshAllMetadataInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        sender.Visibility = Visibility.Collapsed;
    }

    private async void RefreshAllMetadataButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_isRefreshingAllMetadata)
            {
                _refreshMetadataCts?.Cancel();
                return;
            }

            if (!AppServices.IsAvailable)
            {
                return;
            }

            if (ReadTmdbState() != TmdbCredentialState.Configured)
            {
                RefreshAllMetadataInfoBar.Severity = InfoBarSeverity.Warning;
                RefreshAllMetadataInfoBar.Message = LocalizationService.Text("RefreshAllMetadataNoProvider");
                RefreshAllMetadataInfoBar.Visibility = Visibility.Visible;
                RefreshAllMetadataInfoBar.IsOpen = true;
                return;
            }

            // Claim synchronously before the first await (B1-M3): the id listing is not
            // instant on a large library, and a second click in that window used to start a
            // concurrent batch that disposed the first batch's CTS and broke cancel.
            _isRefreshingAllMetadata = true;
            _refreshMetadataCts?.Dispose();
            var cts = new CancellationTokenSource();
            _refreshMetadataCts = cts;
            RefreshAllMetadataButton.Content = LocalizationService.Text("Cancel");
            try
            {
                var (movies, shows) = await Task.Run(() =>
                {
                    var mIds = AppServices.Library.ListMoviesIncludingCloud()
                        .Where(m => !string.IsNullOrWhiteSpace(m.ExternalId))
                        .Select(m => m.Id)
                        .ToArray();
                    var sIds = AppServices.Tv.ListShowsIncludingCloud()
                        .Where(s => !string.IsNullOrWhiteSpace(s.ExternalId))
                        .Select(s => s.Id)
                        .ToArray();
                    return (mIds, sIds);
                }, cts.Token);

                await RunMetadataRefreshBatchAsync(movies, shows, "RefreshAllMetadataProgressFormat", cts);
            }
            catch (OperationCanceledException)
            {
                // Cancelled while listing ids; the batch never started.
                _isRefreshingAllMetadata = false;
                if (ReferenceEquals(_refreshMetadataCts, cts))
                {
                    _refreshMetadataCts = null;
                }
                cts.Dispose();
                RefreshAllMetadataButton.Content = LocalizationService.Text("RefreshAllMetadataAction");
            }
            catch
            {
                _isRefreshingAllMetadata = false;
                if (ReferenceEquals(_refreshMetadataCts, cts))
                {
                    _refreshMetadataCts = null;
                }
                cts.Dispose();
                RefreshAllMetadataButton.Content = LocalizationService.Text("RefreshAllMetadataAction");
                throw;
            }
        }
        catch (Exception error)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record("MetadataRefresh", error, AppServices.DataFolder);
            if (RefreshAllMetadataInfoBar is not null)
            {
                RefreshAllMetadataInfoBar.Severity = InfoBarSeverity.Error;
                RefreshAllMetadataInfoBar.Message = MetadataErrorText.For(error);
                RefreshAllMetadataInfoBar.Visibility = Visibility.Visible;
                RefreshAllMetadataInfoBar.IsOpen = true;
            }
        }
    }

    private async Task RunMetadataRefreshBatchAsync(int[] movies, int[] shows, string progressFormatKey, CancellationTokenSource cts)
    {
        // The busy flag and CTS are claimed by the click handler before any await (B1-M3).
        var token = cts.Token;

        RefreshAllMetadataButton.Content = LocalizationService.Text("Cancel");
        RefreshAllMetadataInfoBar.Severity = InfoBarSeverity.Informational;
        RefreshAllMetadataInfoBar.Visibility = Visibility.Visible;
        RefreshAllMetadataInfoBar.IsOpen = true;

        try
        {
            var total = movies.Length + shows.Length;
            var processed = 0;
            var succeeded = 0;
            var failed = 0;
            var rateLimited = false;

            RefreshAllMetadataInfoBar.Message = LocalizationService.Digits(
                LocalizationService.Format(progressFormatKey, 0, total));

            await Task.Run(async () =>
            {
                foreach (var movieId in movies)
                {
                    if (rateLimited || token.IsCancellationRequested) break;
                    try
                    {
                        var updated = await AppServices.Matching.RefreshMovieMetadataAsync(movieId, token).ConfigureAwait(false);
                        if (updated is not null) succeeded++;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (TBDMovies.Application.External.MetadataServiceException ex) when (ex.Kind == TBDMovies.Application.External.MetadataFailureKind.RateLimited)
                    {
                        rateLimited = true;
                        break;
                    }
                    catch
                    {
                        failed++;
                    }

                    processed++;
                    var snap = processed;
                    DispatcherQueue?.TryEnqueue(() =>
                    {
                        if (IsLoaded)
                        {
                            RefreshAllMetadataInfoBar.Message = LocalizationService.Digits(
                                LocalizationService.Format(progressFormatKey, snap, total));
                        }
                    });
                    await Task.Delay(10, token).ConfigureAwait(false);
                }

                foreach (var showId in shows)
                {
                    if (rateLimited || token.IsCancellationRequested) break;
                    try
                    {
                        var updated = await AppServices.Matching.RefreshTvShowMetadataAsync(showId, fetchEpisodes: true, token).ConfigureAwait(false);
                        if (updated is not null) succeeded++;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (TBDMovies.Application.External.MetadataServiceException ex) when (ex.Kind == TBDMovies.Application.External.MetadataFailureKind.RateLimited)
                    {
                        rateLimited = true;
                        break;
                    }
                    catch
                    {
                        failed++;
                    }

                    processed++;
                    var snap = processed;
                    DispatcherQueue?.TryEnqueue(() =>
                    {
                        if (IsLoaded)
                        {
                            RefreshAllMetadataInfoBar.Message = LocalizationService.Digits(
                                LocalizationService.Format(progressFormatKey, snap, total));
                        }
                    });
                    await Task.Delay(10, token).ConfigureAwait(false);
                }
            }, CancellationToken.None);

            if (succeeded > 0)
            {
                AppServices.BumpCatalogRevision();
                LibraryDataChanged?.Invoke(this, EventArgs.Empty);
            }

            if (rateLimited)
            {
                RefreshAllMetadataInfoBar.Severity = InfoBarSeverity.Warning;
                RefreshAllMetadataInfoBar.Message = LocalizationService.Digits(
                    LocalizationService.Format("RefreshAllMetadataRateLimitedFormat", succeeded));
            }
            else
            {
                RefreshAllMetadataInfoBar.Severity = failed > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
                RefreshAllMetadataInfoBar.Message = LocalizationService.Digits(
                    failed > 0
                        ? LocalizationService.Format("RefreshAllMetadataPartialFormat", succeeded, failed)
                        : LocalizationService.Format("RefreshAllMetadataSuccessFormat", succeeded));
            }
        }
        catch (OperationCanceledException)
        {
            RefreshAllMetadataInfoBar.IsOpen = false;
            RefreshAllMetadataInfoBar.Visibility = Visibility.Collapsed;
        }
        catch (Exception error)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record("MetadataRefresh", error, AppServices.DataFolder);
            RefreshAllMetadataInfoBar.Severity = InfoBarSeverity.Error;
            RefreshAllMetadataInfoBar.Message = MetadataErrorText.For(error);
        }
        finally
        {
            _isRefreshingAllMetadata = false;
            if (ReferenceEquals(_refreshMetadataCts, cts))
            {
                _refreshMetadataCts = null;
            }
            cts.Dispose();
            RefreshAllMetadataButton.Content = LocalizationService.Text(_isRefreshingAllMetadata ? "Cancel" : "RefreshAllMetadataAction");
            RefreshAllMetadataButton.IsEnabled = true;
        }
    }

    private void PlayerSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || !_hasBeenShown || !AppServices.IsAvailable) return;
        var type = PlayerSelector.SelectedIndex switch
        {
            1 => TBDMovies.Domain.Playback.MediaPlayerType.Vlc,
            2 => TBDMovies.Domain.Playback.MediaPlayerType.Mpc,
            3 => TBDMovies.Domain.Playback.MediaPlayerType.Mpv,
            4 => TBDMovies.Domain.Playback.MediaPlayerType.Custom,
            _ => TBDMovies.Domain.Playback.MediaPlayerType.Default
        };
        try
        {
            AppServices.PlaybackTracking.SetPlayerType(type);
        }
        catch (Exception ex)
        {
            // A DB write throw in a SelectionChanged handler must not crash the app (B1-M4).
            // B-M6 (2026-12-31): revert to the persisted value (like the
            // autoplay toggle) instead of showing a setting never saved.
            TBDMovies.Application.Diagnostics.AppDiagnosticsLog.Record("SettingsPage.PlayerSelector", ex.Message);
            RevertPlayerSelectorToPersisted();
            ShowPlaybackSettingsSaveFailure(ex);
            return;
        }
        CustomPlayerPanel.Visibility = type == TBDMovies.Domain.Playback.MediaPlayerType.Custom ? Visibility.Visible : Visibility.Collapsed;
        RefreshPlayerTrackingCapability(type);
    }

    private void PreferredSubtitleLanguageSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || !_hasBeenShown || !AppServices.IsAvailable) return;
        var preference = PreferredSubtitleLanguageSelector.SelectedIndex switch
        {
            1 => "ar",
            2 => "en",
            _ => "ar,en"
        };
        try
        {
            AppServices.Settings.SetPreferredSubtitleLanguage(preference);
        }
        catch (Exception ex)
        {
            // B-M6: revert to the persisted value and surface the failure.
            TBDMovies.Application.Diagnostics.AppDiagnosticsLog.Record("SettingsPage.PreferredSubtitleLanguage", ex.Message);
            _isSyncing = true;
            try
            {
                PreferredSubtitleLanguageSelector.SelectedIndex =
                    AppServices.Settings.CurrentPreferredSubtitleLanguage() switch
                    {
                        "ar" => 1,
                        "en" => 2,
                        _ => 0
                    };
            }
            catch
            {
                // Persisted value unreadable too; leave the control as-is
                // rather than guessing, the failure is still surfaced.
            }
            finally { _isSyncing = false; }
            ShowSettingsStatus(
                InfoBarSeverity.Error,
                $"{LocalizationService.Text("Failed")}: {MetadataErrorText.For(ex)}");
        }
    }

    private void CustomPlayerPathBox_TextChanged(object sender, TextChangedEventArgs e) =>
        PersistCustomPlayerConfig(CustomPlayerPathBox);

    private void CustomPlayerArgsBox_TextChanged(object sender, TextChangedEventArgs e) =>
        PersistCustomPlayerConfig(CustomPlayerArgsBox);

    private void PersistCustomPlayerConfig(TextBox editedBox)
    {
        if (_isSyncing || !AppServices.IsAvailable) return;
        try
        {
            AppServices.PlaybackTracking.SetCustomPlayerConfig(CustomPlayerPathBox.Text, CustomPlayerArgsBox.Text);
        }
        catch (Exception ex)
        {
            // B-M6: revert both boxes to the persisted config (the write
            // is two settings, so one may have landed) and surface the
            // failure instead of showing text that was never saved.
            TBDMovies.Application.Diagnostics.AppDiagnosticsLog.Record("SettingsPage.CustomPlayerConfig", ex.Message);
            _isSyncing = true;
            try
            {
                CustomPlayerPathBox.Text = AppServices.SettingsStore.Get(SettingsKeys.PlaybackPlayerCustomPath) ?? string.Empty;
                CustomPlayerArgsBox.Text = AppServices.SettingsStore.Get(SettingsKeys.PlaybackPlayerCustomArgs) ?? string.Empty;
                editedBox.SelectionStart = editedBox.Text.Length;
            }
            catch
            {
                // Persisted config unreadable too; leave the text as-is
                // rather than guessing, the failure is still surfaced.
            }
            finally { _isSyncing = false; }
            ShowPlaybackSettingsSaveFailure(ex);
        }
    }

    /// <summary>Reverts the player selector (and its dependent panel) to the persisted player type, reentrancy-guarded (B-M6).</summary>
    private void RevertPlayerSelectorToPersisted()
    {
        _isSyncing = true;
        try
        {
            var persistedType = AppServices.PlaybackTracking.ResolvePlayerType();
            PlayerSelector.SelectedIndex = persistedType switch
            {
                TBDMovies.Domain.Playback.MediaPlayerType.Vlc => 1,
                TBDMovies.Domain.Playback.MediaPlayerType.Mpc => 2,
                TBDMovies.Domain.Playback.MediaPlayerType.Mpv => 3,
                TBDMovies.Domain.Playback.MediaPlayerType.Custom => 4,
                _ => 0
            };
            CustomPlayerPanel.Visibility = persistedType == TBDMovies.Domain.Playback.MediaPlayerType.Custom
                ? Visibility.Visible
                : Visibility.Collapsed;
            RefreshPlayerTrackingCapability(persistedType);
        }
        catch
        {
            // Persisted value unreadable too; leave the control as-is
            // rather than guessing, the failure is still surfaced.
        }
        finally { _isSyncing = false; }
    }

    /// <summary>Existing in-section failure InfoBar pattern (DetectPlayers error path), reused for playback settings saves (B-M6).</summary>
    private void ShowPlaybackSettingsSaveFailure(Exception ex)
    {
        DetectPlayersInfoBar.Severity = InfoBarSeverity.Error;
        DetectPlayersInfoBar.Title = LocalizationService.Text("Failed");
        DetectPlayersInfoBar.Message = MetadataErrorText.For(ex);
        DetectPlayersInfoBar.Visibility = Visibility.Visible;
        DetectPlayersInfoBar.IsOpen = true;
    }

    private void AutoPlayNextEpisodeToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || !_hasBeenShown || !AppServices.IsAvailable) return;
        var enabled = AutoPlayNextEpisodeToggle.IsOn;
        try
        {
            AppServices.PlaybackTracking.SetAutoPlayNextEpisodeEnabled(enabled);
        }
        catch (Exception ex)
        {
            TBDMovies.Application.Diagnostics.AppDiagnosticsLog.Record("SettingsPage.AutoPlayNextEpisode", ex.Message);
            _isSyncing = true;
            try { AutoPlayNextEpisodeToggle.IsOn = !enabled; }
            finally { _isSyncing = false; }
        }
    }

    private void AmbientRainBackdropToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || !_hasBeenShown || !AppServices.IsAvailable) return;
        var enabled = AmbientRainBackdropToggle.IsOn;
        try
        {
            AppServices.SettingsStore.Set(SettingsKeys.AmbientRainBackdrop, enabled ? "true" : "false", DateTimeOffset.UtcNow);
        }
        catch (Exception ex)
        {
            TBDMovies.Application.Diagnostics.AppDiagnosticsLog.Record("SettingsPage.AmbientRainBackdrop", ex.Message);
            _isSyncing = true;
            try { AmbientRainBackdropToggle.IsOn = !enabled; }
            finally { _isSyncing = false; }
            return;
        }
        TBDMovies.UI.Helpers.MotionHelper.NotifyAmbientRainChanged(enabled);
    }

    private void AutoCheckUpdatesToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || !_hasBeenShown || !AppServices.IsAvailable) return;
        var enabled = AutoCheckUpdatesToggle.IsOn;
        try
        {
            AppServices.SettingsStore.Set(SettingsKeys.AutoCheckForUpdates, enabled ? "true" : "false", DateTimeOffset.UtcNow);
            if (enabled)
            {
                AutoCheckUpdatesEnabled?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            // A DB write throw in a Toggled handler must not crash the app; revert the
            // toggle so it keeps showing the persisted value.
            TBDMovies.Application.Diagnostics.AppDiagnosticsLog.Record("SettingsPage.AutoCheckUpdatesToggle", ex.Message);
            _isSyncing = true;
            try { AutoCheckUpdatesToggle.IsOn = !enabled; }
            finally { _isSyncing = false; }
        }
    }

    private void UpdateStatusInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        sender.Visibility = Visibility.Collapsed;
    }

    private void UpdateStatusActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_settingsFoundUpdate is null) return;
        // Never start the update-exit path while database maintenance (restore/clear/backup)
        // is claimed; the dialog launch path re-checks, this gives immediate feedback here.
        if (Volatile.Read(ref _dbMaintenanceBusy) == 1 || AppServices.IsDbMaintenanceBusy)
        {
            UpdateStatusInfoBar.Severity = InfoBarSeverity.Warning;
            UpdateStatusInfoBar.Message = TBDMovies.UI.Helpers.AppUpdateFlow.DbMaintenanceBusyMessage;
            UpdateStatusInfoBar.Visibility = Visibility.Visible;
            UpdateStatusInfoBar.IsOpen = true;
            return;
        }
        UpdateInstallRequested?.Invoke(this, _settingsFoundUpdate);
    }

    private async void CheckForUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        var previousCts = _manualUpdateCheckCts;
        var cts = new CancellationTokenSource();
        _manualUpdateCheckCts = cts;
        if (previousCts is not null)
        {
            try { previousCts.Cancel(); }
            catch (ObjectDisposedException) { }
            previousCts.Dispose();
        }
        var ct = cts.Token;

        CheckForUpdatesButton.IsEnabled = false;
        _settingsFoundUpdate = null;
        UpdateStatusActionButton.Visibility = Visibility.Collapsed;
        UpdateStatusInfoBar.Severity = InfoBarSeverity.Informational;
        UpdateStatusInfoBar.Message = LocalizationService.Text("CheckingForUpdates");
        UpdateStatusInfoBar.Visibility = Visibility.Visible;
        UpdateStatusInfoBar.IsOpen = true;

        try
        {
            var currentVersion = TBDMovies.UI.Helpers.AppUpdateFlow.GetCurrentAppVersion();
            if (currentVersion is null)
            {
                // Unknown version: never guess, never offer a phantom update.
                UpdateStatusInfoBar.Severity = InfoBarSeverity.Warning;
                UpdateStatusInfoBar.Message = LocalizationService.Text("UpdateCheckFailed");
                UpdateStatusActionButton.Visibility = Visibility.Collapsed;
                return;
            }

            var result = await TBDMovies.UI.Helpers.AppUpdateFlow.Service.CheckForUpdateAsync(currentVersion, ct);
            if (ct.IsCancellationRequested) return;

            // Definitive results stamp now; failure/rate-limit stamp a ~2h backoff so the
            // startup auto-check does not immediately repeat a check that just failed.
            if (result.Status is TBDMovies.Application.Updates.UpdateCheckStatus.UpToDate
                or TBDMovies.Application.Updates.UpdateCheckStatus.UpdateAvailable)
            {
                TBDMovies.UI.Helpers.AppUpdateFlow.TryStampUpdateCheckNow();
            }
            else
            {
                TBDMovies.UI.Helpers.AppUpdateFlow.TryStampUpdateCheckBackoff();
            }

            switch (result.Status)
            {
                case TBDMovies.Application.Updates.UpdateCheckStatus.UpToDate:
                    // Nothing pending anymore: clear banner state and the persisted marker so
                    // a withdrawn/superseded release cannot resurrect later.
                    TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease = null;
                    TBDMovies.UI.Helpers.AppUpdateFlow.TryClearPendingUpdateVersion();
                    UpdateStatusInfoBar.Severity = InfoBarSeverity.Success;
                    UpdateStatusInfoBar.Message = LocalizationService.Format("UpdateUpToDate", currentVersion);
                    UpdateStatusActionButton.Visibility = Visibility.Collapsed;
                    break;
                case TBDMovies.Application.Updates.UpdateCheckStatus.UpdateAvailable when result.Release is not null:
                    _settingsFoundUpdate = result.Release;
                    // Manual check still offers a skipped version here (explicit user action),
                    // but it must not resurrect as a startup banner: only unskipped releases
                    // become the pending release / persisted pending marker.
                    string? skippedRaw = null;
                    try
                    {
                        if (AppServices.IsAvailable)
                        {
                            skippedRaw = AppServices.SettingsStore.Get(SettingsKeys.SkippedUpdateVersion);
                        }
                    }
                    catch { }
                    if (!TBDMovies.Application.Updates.AppUpdateService.IsVersionSkipped(result.Release.Version, skippedRaw))
                    {
                        TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease = result.Release;
                        TBDMovies.UI.Helpers.AppUpdateFlow.TryPersistPendingUpdateVersion(result.Release.Version);
                    }
                    else if (TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease is not null &&
                             TBDMovies.Application.Updates.AppUpdateService.IsVersionSkipped(
                                 TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease.Version, skippedRaw))
                    {
                        TBDMovies.UI.Helpers.AppUpdateFlow.PendingRelease = null;
                    }
                    UpdateStatusInfoBar.Severity = InfoBarSeverity.Informational;
                    UpdateStatusInfoBar.Message = LocalizationService.Format("UpdateAvailableBanner", result.Release.Version);
                    UpdateStatusActionButton.Content = LocalizationService.Text("UpdateNowAction");
                    UpdateStatusActionButton.Visibility = Visibility.Visible;
                    break;
                case TBDMovies.Application.Updates.UpdateCheckStatus.RateLimited:
                    UpdateStatusInfoBar.Severity = InfoBarSeverity.Warning;
                    UpdateStatusInfoBar.Message = LocalizationService.Text("UpdateRateLimited");
                    UpdateStatusActionButton.Visibility = Visibility.Collapsed;
                    break;
                default:
                    UpdateStatusInfoBar.Severity = InfoBarSeverity.Warning;
                    UpdateStatusInfoBar.Message = LocalizationService.Text("UpdateCheckFailed");
                    UpdateStatusActionButton.Visibility = Visibility.Collapsed;
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            UpdateStatusInfoBar.IsOpen = false;
            UpdateStatusInfoBar.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            TBDMovies.Application.Diagnostics.AppDiagnosticsLog.Record("SettingsPage.CheckForUpdates", ex.Message);
            TBDMovies.UI.Helpers.AppUpdateFlow.TryStampUpdateCheckBackoff();
            UpdateStatusInfoBar.Severity = InfoBarSeverity.Warning;
            UpdateStatusInfoBar.Message = LocalizationService.Text("UpdateCheckFailed");
            UpdateStatusActionButton.Visibility = Visibility.Collapsed;
        }
        finally
        {
            CheckForUpdatesButton.IsEnabled = true;
            if (ReferenceEquals(_manualUpdateCheckCts, cts))
            {
                _manualUpdateCheckCts = null;
                cts.Dispose();
            }
        }
    }

    private void DetectPlayersInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        sender.Visibility = Visibility.Collapsed;
    }

    private async void DetectPlayersButton_Click(object sender, RoutedEventArgs e)
    {
        var previousCts = _detectPlayersCts;
        _detectPlayersCts = new CancellationTokenSource();
        if (previousCts is not null)
        {
            try { previousCts.Cancel(); }
            catch (ObjectDisposedException) { }
            previousCts.Dispose();
        }

        var cts = _detectPlayersCts;
        var token = cts.Token;
        DetectPlayersButton.IsEnabled = false;

        try
        {
            var detected = await Task.Run(
                () => TBDMovies.FileSystem.Playback.PlayerProcessLauncher.DetectInstalledPlayers(),
                token);

            if (token.IsCancellationRequested || !IsLoaded)
            {
                return;
            }

            if (detected.Count > 0)
            {
                var summary = string.Join(Environment.NewLine, detected.Select(p => $"{p.DisplayName}: {p.ExecutablePath}"));
                DetectPlayersInfoBar.Severity = InfoBarSeverity.Success;
                DetectPlayersInfoBar.Title = LocalizationService.Digits(
                    LocalizationService.Format("DetectPlayersFoundTitleFormat", detected.Count));
                DetectPlayersInfoBar.Message = string.Empty;
                DetectPlayersMessageText.Text = summary;
            }
            else
            {
                DetectPlayersInfoBar.Severity = InfoBarSeverity.Informational;
                DetectPlayersInfoBar.Title = LocalizationService.Text("DetectPlayersNoneTitle");
                DetectPlayersInfoBar.Message = string.Empty;
                DetectPlayersMessageText.Text = LocalizationService.Text("DetectPlayersNoneMessage");
            }

            DetectPlayersInfoBar.Visibility = Visibility.Visible;
            DetectPlayersInfoBar.IsOpen = true;
        }
        catch (OperationCanceledException)
        {
            // Cancelled on deactivate or re-click.
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("DetectInstalledPlayers", error, AppServices.DataFolder);
            DetectPlayersInfoBar.Severity = InfoBarSeverity.Error;
            DetectPlayersInfoBar.Title = LocalizationService.Text("Failed");
            DetectPlayersInfoBar.Message = MetadataErrorText.For(error);
            DetectPlayersInfoBar.Visibility = Visibility.Visible;
            DetectPlayersInfoBar.IsOpen = true;
        }
        finally
        {
            DetectPlayersButton.IsEnabled = true;
        }
    }

    private async void BrowseCustomPlayerButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add(".exe");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.WindowHandle);
            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                CustomPlayerPathBox.Text = file.Path;
            }
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    /// <summary>Add another media root after explicit security confirmation. Adding never replaces or removes an existing root.</summary>
    private async void AddMediaFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await PickFolderAsync() is not { } path)
            {
                return;
            }

            var confirmed = await ConfirmTextAsync(
                LocalizationService.Text("AddFolderSecurityTitle"),
                LocalizationService.Format("AddFolderSecurityConfirm", path));
            if (!confirmed)
            {
                return;
            }

            if (!AppSettingsStore.AddMediaFolder(path))
            {
                AppToastService.Show(LocalizationService.Text("FolderAlreadyAdded"), InfoBarSeverity.Informational);
                RefreshFolders();
                return;
            }

            RefreshFolders();
            ScanFolderRequested?.Invoke(this, path);
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async void MediaFolderKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (sender is not ComboBox { Tag: MediaFolderDisplayRow row, SelectedIndex: >= 0 and <= 3 } combo)
            {
                return;
            }

            var newKind = (MediaFolderKind)combo.SelectedIndex;
            if (newKind == row.Kind)
            {
                return;
            }

            await UpdateMediaFolderRowAsync(row.Path, newKind, row.Enabled);
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async void MediaFolderEnabled_Toggled(object sender, RoutedEventArgs e)
    {
        try
        {
            if (sender is not ToggleSwitch { Tag: MediaFolderDisplayRow row } toggle)
            {
                return;
            }

            if (toggle.IsOn == row.Enabled)
            {
                return;
            }

            await UpdateMediaFolderRowAsync(row.Path, row.Kind, toggle.IsOn);
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async Task UpdateMediaFolderRowAsync(string path, MediaFolderKind kind, bool enabled)
    {
        try
        {
            AppSettingsStore.UpdateMediaFolder(path, kind, enabled);
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
        finally
        {
            RefreshFolders();
        }
    }

    private void ScanMediaFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path } && !string.IsNullOrWhiteSpace(path))
        {
            ScanFolderRequested?.Invoke(this, path);
        }
    }

    private void FolderMoreActionsButton_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button button)
        {
            var label = LocalizationService.Text("FolderMoreActions");
            ToolTipService.SetToolTip(button, label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        }
    }

    /// <summary>Replace the selected root with a newly picked one, in place. Never treated as an add.</summary>
    private async void ReplaceMediaFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string oldPath })
        {
            return;
        }

        try
        {
            if (await PickFolderAsync() is not { } newPath)
            {
                return;
            }

            if (!AppSettingsStore.ReplaceMediaFolder(oldPath, newPath))
            {
                AppToastService.Show(LocalizationService.Text("FolderAlreadyAdded"), InfoBarSeverity.Informational);
            }

            RefreshFolders();
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    /// <summary>
    /// Remove the selected root from the configuration. This only edits settings; the media files on that
    /// folder are never moved or deleted, and library/watch/list state is untouched.
    /// </summary>
    private async void RemoveMediaFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string path })
        {
            return;
        }

        try
        {
            var confirmed = await ConfirmTextAsync(
                LocalizationService.Text("RemoveFolder"),
                LocalizationService.Format("RemoveFolderConfirm", path));
            if (!confirmed)
            {
                return;
            }

            AppSettingsStore.RemoveMediaFolder(path);
            RefreshFolders();
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private static async Task<string?> PickFolderAsync()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.WindowHandle);
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    /// <summary>Shows the configured roots (each with Kind, Enabled, Scan, Replace, Remove), or the empty help when none is set.</summary>
    private void RefreshFolders()
    {
        var entries = AppSettingsStore.ConfiguredMediaFolderEntries;
        var rows = entries
            .Select(entry => new MediaFolderDisplayRow(entry.Path, entry.Kind, entry.Enabled))
            .ToArray();
        MediaFoldersRepeater.ItemsSource = rows;
        MediaFoldersEmptyText.Text = LocalizationService.Text("MediaFoldersNone");
        MediaFoldersEmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StartFolderReachabilityProbe(rows);
        RefreshInboundSettings();
        if (AppServices.IsAvailable)
        {
            AppServices.RefreshInboundWatcher();
        }
    }

    private void StartFolderReachabilityProbe(MediaFolderDisplayRow[] rows)
    {
        _folderProbeGeneration++;
        var generation = _folderProbeGeneration;
        var previous = _folderProbeCts;
        _folderProbeCts = null;
        if (previous is not null)
        {
            try { previous.Cancel(); }
            catch (ObjectDisposedException) { }
            previous.Dispose();
        }

        if (rows.Length == 0)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _folderProbeCts = cts;
        var token = cts.Token;
        var paths = rows.Select(row => row.Path).ToArray();

        _ = Task.Run(() => ProbeFolderReachability(paths, token), token).ContinueWith(task =>
        {
            if (task.IsCanceled || task.IsFaulted || token.IsCancellationRequested)
            {
                return;
            }

            var results = task.Result;
            DispatcherQueue?.TryEnqueue(() =>
            {
                if (generation != _folderProbeGeneration || token.IsCancellationRequested)
                {
                    return;
                }

                foreach (var row in rows)
                {
                    if (results.TryGetValue(row.Path, out var reachable))
                    {
                        row.IsReachable = reachable;
                    }
                }
            });
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private static Dictionary<string, bool> ProbeFolderReachability(string[] paths, CancellationToken token)
    {
        var results = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            bool reachable;
            try
            {
                reachable = !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);
            }
            catch (Exception)
            {
                reachable = false;
            }

            results[path] = reachable;
        }

        return results;
    }

    private void RefreshInboundSettings()
    {
        var previousSync = _isSyncing;
        _isSyncing = true;
        try
        {
            InboundAutoScanToggle.IsOn = AppSettingsStore.IsInboundAutoScanEnabled;
            var inboundFolder = AppSettingsStore.InboundFolder;
            InboundFolderPathText.Text = string.IsNullOrWhiteSpace(inboundFolder)
                ? LocalizationService.Text("InboundFolderNotSet")
                : inboundFolder;
            ClearInboundFolderButton.IsEnabled = !string.IsNullOrWhiteSpace(inboundFolder);
            var ignoredCount = AppSettingsStore.GetInboundIgnoredPaths().Count;
            InboundIgnoredCountText.Text = LocalizationService.Format("InboundIgnoredCountFormat", ignoredCount);
            ClearInboundIgnoredButton.IsEnabled = ignoredCount > 0;
        }
        finally
        {
            _isSyncing = previousSync;
        }
    }

    private void InboundAutoScanToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isSyncing || !_hasBeenShown || !AppServices.IsAvailable) return;
        AppSettingsStore.SetInboundAutoScanEnabled(InboundAutoScanToggle.IsOn);
        AppServices.RefreshInboundWatcher();
    }

    private async void BrowseInboundFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await PickFolderAsync() is not { } path)
            {
                return;
            }

            AppSettingsStore.SetInboundFolder(path);
            AppServices.RefreshInboundWatcher();
            RefreshInboundSettings();
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private void ClearInboundFolderButton_Click(object sender, RoutedEventArgs e)
    {
        AppSettingsStore.SetInboundFolder(null);
        AppServices.RefreshInboundWatcher();
        RefreshInboundSettings();
    }

    private async void ClearInboundIgnoredButton_Click(object sender, RoutedEventArgs e)
    {
        // Clearing is unrecoverable and the ignored files become eligible for auto-import
        // again, so confirm first like every other destructive Settings action (B1-M6).
        if (Interlocked.Exchange(ref _clearIgnoredBusy, 1) == 1)
        {
            return;
        }

        try
        {
            var ignoredCount = AppSettingsStore.GetInboundIgnoredPaths().Count;
            if (ignoredCount == 0)
            {
                return;
            }

            if (!await ConfirmTextAsync(
                    LocalizationService.Text("ClearIgnoredList"),
                    LocalizationService.Format("ClearIgnoredConfirmBodyFormat", ignoredCount)))
            {
                return;
            }

            AppSettingsStore.ClearInboundIgnoredPaths();
            // Deliberately no RefreshInboundWatcher(): the watcher reads the ignored set live on
            // each scan, and refreshing it triggers an initial scan that would immediately
            // re-import the files the user had deliberately ignored (B1-M6).
            RefreshInboundSettings();
        }
        finally
        {
            Interlocked.Exchange(ref _clearIgnoredBusy, 0);
        }
    }

    private async void ExportMoviesButton_Click(object sender, RoutedEventArgs e)
    {
        if (ExportMoviesButton is not null) ExportMoviesButton.IsEnabled = false;
        try
        {
            var movies = AppServices.Library.ListMoviesIncludingCloud();
            var shows = AppServices.Tv.ListShowsIncludingCloud();
            if (movies.Count == 0 && shows.Count == 0)
            {
                ExportFeedbackInfoBar.Severity = InfoBarSeverity.Informational;
                ExportFeedbackInfoBar.Message = LocalizationService.Text("ExportMoviesEmpty");
                OpenExportedFolderButton.Visibility = Visibility.Collapsed;
                ExportFeedbackInfoBar.IsOpen = true;
                return;
            }

            var savePicker = new Windows.Storage.Pickers.FileSavePicker();
            WinRT.Interop.InitializeWithWindow.Initialize(savePicker, MainWindow.WindowHandle);
            savePicker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;
            savePicker.SuggestedFileName = "library_export";
            savePicker.FileTypeChoices.Add("CSV (Spreadsheet)", new List<string> { ".csv" });
            savePicker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
            savePicker.FileTypeChoices.Add("Text Document", new List<string> { ".txt" });

            var file = await savePicker.PickSaveFileAsync();
            if (file is null) return;

            var ext = Path.GetExtension(file.Path).ToLowerInvariant();
            var (content, totalCount) = await Task.Run(() =>
            {
                var movieRows = new List<LibraryExportFormatter.ExportRow>(movies.Count);
                var showRows = new List<LibraryExportFormatter.ExportRow>(shows.Count);
                var movieRatings = AppServices.GetPersonalRatingsByKind("MOVIE");
                var showRatings = AppServices.GetPersonalRatingsByKind("SHOW");
                var favMovieIds = AppServices.Personal.ListPersonalMovies(PersonalLibrarySection.Liked).Select(m => m.Id).ToHashSet();
                var watchMovieIds = AppServices.Personal.ListPersonalMovies(PersonalLibrarySection.Watchlist).Select(m => m.Id).ToHashSet();
                var favShowIds = AppServices.ShowPersonal.ListShows(PersonalLibrarySection.Liked).Select(s => s.Id).ToHashSet();
                var watchShowIds = AppServices.ShowPersonal.ListShows(PersonalLibrarySection.Watchlist).Select(s => s.Id).ToHashSet();
                var locStore = AppServices.LocalizedMetadata;
                var movieAr = locStore?.GetByType("movie", "ar");
                var movieEn = locStore?.GetByType("movie", "en");
                var showAr = locStore?.GetByType("show", "ar");
                var showEn = locStore?.GetByType("show", "en");

                foreach (var movie in movies.OrderBy(m => m.Title, StringComparer.CurrentCultureIgnoreCase))
                {
                    var enTitle = movieEn is not null && movieEn.TryGetValue(movie.Id, out var ev) && !string.IsNullOrWhiteSpace(ev.EnglishTitle)
                        ? ev.EnglishTitle
                        : movie.CanonicalTitle ?? movie.Title;
                    string? arTitle = null;
                    if (movieAr is not null && movieAr.TryGetValue(movie.Id, out var av) && !string.IsNullOrWhiteSpace(av.ActiveTitle)
                        && (!string.Equals(av.ActiveTitle, av.EnglishTitle, StringComparison.Ordinal) || string.Equals(av.OriginalLanguage, "ar", StringComparison.OrdinalIgnoreCase)))
                    {
                        arTitle = av.ActiveTitle;
                    }

                    movieRows.Add(new LibraryExportFormatter.ExportRow(
                        Kind: "Movie",
                        Title: movie.Title,
                        EnglishTitle: enTitle,
                        ArabicTitle: arTitle,
                        Year: movie.Year,
                        TmdbId: movie.ExternalId,
                        Watched: movie.Watched,
                        PersonalRating: movieRatings.TryGetValue(movie.Id, out var r) ? r : null,
                        Favorite: favMovieIds.Contains(movie.Id),
                        Watchlist: watchMovieIds.Contains(movie.Id),
                        Genres: movie.Genres ?? []));
                }

                foreach (var show in shows.OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase))
                {
                    string? tmdbId = show.ExternalId;
                    if (string.IsNullOrWhiteSpace(tmdbId))
                    {
                        try { tmdbId = AppServices.Tv.GetShowDetails(show.Id)?.ExternalId; } catch { }
                    }

                    var enTitle = showEn is not null && showEn.TryGetValue(show.Id, out var ev) && !string.IsNullOrWhiteSpace(ev.EnglishTitle)
                        ? ev.EnglishTitle
                        : show.CanonicalTitle ?? show.Title;
                    string? arTitle = null;
                    if (showAr is not null && showAr.TryGetValue(show.Id, out var av) && !string.IsNullOrWhiteSpace(av.ActiveTitle)
                        && (!string.Equals(av.ActiveTitle, av.EnglishTitle, StringComparison.Ordinal) || string.Equals(av.OriginalLanguage, "ar", StringComparison.OrdinalIgnoreCase)))
                    {
                        arTitle = av.ActiveTitle;
                    }

                    showRows.Add(new LibraryExportFormatter.ExportRow(
                        Kind: "TV Show",
                        Title: show.Title,
                        EnglishTitle: enTitle,
                        ArabicTitle: arTitle,
                        Year: show.Year,
                        TmdbId: tmdbId,
                        Watched: show.EpisodeCount > 0 && show.WatchedEpisodeCount >= show.EpisodeCount,
                        PersonalRating: showRatings.TryGetValue(show.Id, out var r) ? r : null,
                        Favorite: favShowIds.Contains(show.Id),
                        Watchlist: watchShowIds.Contains(show.Id),
                        Genres: show.Genres ?? [],
                        SeasonsCount: show.SeasonCount,
                        EpisodesCount: show.EpisodeCount,
                        WatchedEpisodesCount: show.WatchedEpisodeCount));
                }

                var allRows = movieRows.Concat(showRows).ToArray();
                var formatted = ext switch
                {
                    ".csv" => LibraryExportFormatter.FormatCsv(allRows),
                    ".json" => LibraryExportFormatter.FormatJson(allRows),
                    _ => LibraryExportFormatter.FormatText(movieRows, showRows),
                };
                return (formatted, movieRows.Count + showRows.Count);
            });

            var encoding = ext == ".csv" ? new UTF8Encoding(encoderShouldEmitUTF8Identifier: true) : Encoding.UTF8;
            await File.WriteAllTextAsync(file.Path, content, encoding);

            _lastExportedFilePath = file.Path;
            ExportFeedbackInfoBar.Severity = InfoBarSeverity.Success;
            ExportFeedbackInfoBar.Message = string.Format(
                LocalizationService.Culture,
                LocalizationService.Text("ExportMoviesSuccessFormat"),
                LocalizationService.Digits(totalCount.ToString(LocalizationService.Culture)),
                file.Name);
            OpenExportedFolderButton.Visibility = Visibility.Visible;
            ExportFeedbackInfoBar.IsOpen = true;
        }
        catch (Exception error)
        {
            SecurityDiagnostics.Record("LibraryExport", error, AppServices.DataFolder);
            if (ExportFeedbackInfoBar is not null)
            {
                ExportFeedbackInfoBar.Severity = InfoBarSeverity.Error;
                ExportFeedbackInfoBar.Message = LocalizationService.Text("Failed");
                OpenExportedFolderButton.Visibility = Visibility.Collapsed;
                ExportFeedbackInfoBar.IsOpen = true;
            }
        }
        finally
        {
            if (ExportMoviesButton is not null) ExportMoviesButton.IsEnabled = true;
        }
    }

    private async void OpenExportedFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_lastExportedFilePath))
            {
                var dir = Path.GetDirectoryName(_lastExportedFilePath);
                if (!string.IsNullOrEmpty(dir) && await Task.Run(() => Directory.Exists(dir)))
                {
                    await Launcher.LaunchFolderPathAsync(dir);
                }
            }
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    /// <summary>Opening the data folder is fully implemented through the shell launcher.</summary>
    private async void OpenDataFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dataFolder = AppServices.DataFolder;
            if (!string.IsNullOrWhiteSpace(dataFolder) && await Task.Run(() => Directory.Exists(dataFolder)))
            {
                await Launcher.LaunchFolderPathAsync(dataFolder);
            }
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    /// <summary>
    /// Validate a new value before securely replacing the saved credential.
    /// </summary>
    private async void UseTokenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_credentialBusy) return;
        _credentialBusy = true;
        _credentialRequest = new CancellationTokenSource();
        RefreshTmdbStatus();
        try
        {
            var credential = TokenBox.Password;
            TokenBox.Password = string.Empty;
            var result = await AppServices.Settings.SaveTmdbCredentialAsync(
                credential, AppServices.TmdbClient, _credentialRequest.Token);
            if (result.Success)
            {
                _editingCredential = false;
                TmdbFeedback.IsOpen = false;
            }
            else ShowCredentialFeedback(CredentialFailureKey(result.Failure));
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            ShowCredentialFeedback("TmdbCredentialStorageError");
        }
        finally
        {
            TokenBox.Password = string.Empty;
            _credentialRequest.Dispose();
            _credentialRequest = null;
            _credentialBusy = false;
            RefreshTmdbStatus();
        }
    }

    private void ChangeTokenButton_Click(object sender, RoutedEventArgs e)
    {
        TokenBox.Password = string.Empty;
        _editingCredential = true;
        TmdbFeedback.IsOpen = false;
        RefreshTmdbStatus();
        TokenBox.Focus(FocusState.Programmatic);
    }

    private void CancelTokenButton_Click(object sender, RoutedEventArgs e)
    {
        TokenBox.Password = string.Empty;
        _editingCredential = false;
        TmdbFeedback.IsOpen = false;
        RefreshTmdbStatus();
    }

    private static TmdbCredentialState ReadTmdbState()
    {
        try
        {
            return AppServices.IsAvailable ? AppServices.Settings.GetTmdbCredentialState() : TmdbCredentialState.StorageUnavailable;
        }
        catch (Exception)
        {
            return TmdbCredentialState.StorageUnavailable;
        }
    }

    private async void ClearTokenButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_credentialBusy || !await ConfirmAsync("TmdbRemoveCredential", "TmdbRemoveConfirm")) return;
            if (_credentialBusy || !IsLoaded) return;
            _credentialBusy = true;
            RefreshTmdbStatus();
            try
            {
                if (await AppServices.Settings.RemoveTmdbCredentialAsync())
                {
                    TokenBox.Password = string.Empty;
                    _editingCredential = false;
                    TmdbFeedback.IsOpen = false;
                }
                else ShowCredentialFeedback("TmdbCredentialStorageError");
            }
            catch (Exception)
            {
                ShowCredentialFeedback("TmdbCredentialStorageError");
            }
            finally { _credentialBusy = false; RefreshTmdbStatus(); }
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async void TestConnectionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_credentialBusy) return;
        _credentialBusy = true;
        _credentialRequest = new CancellationTokenSource();
        RefreshTmdbStatus();
        try
        {
            var result = await AppServices.Settings.TestTmdbConnectionAsync(AppServices.Metadata, _credentialRequest.Token);
            var message = MetadataErrorText.For(result);
            TmdbFeedback.Severity = result.Success ? InfoBarSeverity.Success : InfoBarSeverity.Error;
            TmdbFeedback.Message = message;
            TmdbFeedback.IsOpen = _hasBeenShown && Visibility == Visibility.Visible;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            TmdbFeedback.Severity = InfoBarSeverity.Error;
            TmdbFeedback.Message = MetadataErrorText.For(ex);
            TmdbFeedback.IsOpen = _hasBeenShown && Visibility == Visibility.Visible;
        }
        finally
        {
            _credentialRequest.Dispose();
            _credentialRequest = null;
            _credentialBusy = false;
            RefreshTmdbStatus();
        }
    }

    private void ShowCredentialFeedback(string key)
    {
        TmdbFeedback.Severity = InfoBarSeverity.Warning;
        TmdbFeedback.Message = LocalizationService.Text(key);
        TmdbFeedback.IsOpen = _hasBeenShown && Visibility == Visibility.Visible;
    }

    private static string CredentialFailureKey(TmdbCredentialFailure failure) => failure switch
    {
        TmdbCredentialFailure.Empty => "TmdbCredentialEmpty",
        TmdbCredentialFailure.Authentication => "TmdbNewCredentialRejected",
        TmdbCredentialFailure.Network => "TmdbCredentialNetworkError",
        TmdbCredentialFailure.Timeout => "TmdbCredentialNetworkError",
        TmdbCredentialFailure.Storage => "TmdbCredentialStorageError",
        _ => "TmdbCredentialServiceError",
    };

    private void SetupGuideButton_Click(object sender, RoutedEventArgs e) =>
        _ = Launcher.LaunchUriAsync(new Uri("https://developer.themoviedb.org/docs/authentication-application"));

    private void ViewLogButton_Click(object sender, RoutedEventArgs e) =>
        OperationsLogRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Clears the entire watch history - movie, episode and events orphaned by deleted media - in one
    /// pass. Preferences and the watchlist are untouched, which is what the row promises.
    /// </summary>
    private async void ClearHistoryButton_Click(object sender, RoutedEventArgs e)
    {
        // Shared with clear-library/backup/restore: two confirmed maintenance actions must
        // never run concurrently against the same database. Claim before the confirm dialog
        // so no second dialog appears.
        if (!TryClaimDbMaintenance())
        {
            return;
        }

        try
        {
            if (!await ConfirmAsync("ClearHistory", "ClearHistoryHelp"))
            {
                return;
            }

            var removed = await Task.Run(() => AppServices.ClearWatchHistory());

            LibraryDataChanged?.Invoke(this, EventArgs.Empty);
            ShowSettingsStatus(
                InfoBarSeverity.Success,
                LocalizationService.Format("WatchEventsRemovedFormat", removed));
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
        finally
        {
            ReleaseDbMaintenance();
        }
    }

    /// <summary>
    /// Clears the local index only. The catalog rows go away; not one media file on disk is touched -
    /// that is the product contract and the service enforces it.
    /// </summary>
    private async void ClearLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryClaimDbMaintenance())
        {
            return;
        }

        try
        {
            if (!await ConfirmAsync("ClearLibraryData", "ClearLibraryDataHelp"))
            {
                return;
            }

            var result = await Task.Run(() => AppServices.ClearLibraryData());
            LibraryDataChanged?.Invoke(this, EventArgs.Empty);
            var message = LocalizationService.Format("LibraryClearedFormat", result.MoviesRemoved, result.MediaFilesRemoved);
            var severity = InfoBarSeverity.Success;
            if (string.Equals(result.Warning, "POSTER_CACHE_CLEANUP_FAILED", StringComparison.Ordinal))
            {
                message += Environment.NewLine + Environment.NewLine + LocalizationService.Text("PosterCacheCleanupFailed");
                severity = InfoBarSeverity.Warning;
            }
            ShowSettingsStatus(severity, message);
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
        finally
        {
            ReleaseDbMaintenance();
        }
    }

    private async void CreateBackupButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryClaimDbMaintenance())
        {
            return;
        }

        BackupFeedbackInfoBar.IsOpen = false;
        try
        {
            var backupPath = await Task.Run(() => AppServices.CreateDatabaseBackup());
            _lastBackupFilePath = backupPath;
            var fileName = Path.GetFileName(backupPath);
            BackupFeedbackInfoBar.Severity = InfoBarSeverity.Success;
            BackupFeedbackInfoBar.Message = LocalizationService.Format("BackupCreatedFormat", fileName);
            OpenBackupFolderButton.Visibility = Visibility.Visible;
            BackupFeedbackInfoBar.IsOpen = true;
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
        finally
        {
            ReleaseDbMaintenance();
        }
    }

    private async void OpenBackupFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(_lastBackupFilePath))
            {
                var dir = Path.GetDirectoryName(_lastBackupFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    await Launcher.LaunchFolderPathAsync(dir);
                }
            }
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private async void AvailableBackupsFlyout_Opening(object sender, object e)
    {
        var generation = ++_backupsFlyoutGeneration;
        try
        {
            AvailableBackupsFlyout.Items.Clear();
            AvailableBackupsFlyout.Items.Add(CreateBrowseBackupMenuItem());

            IReadOnlyList<TBDMovies.Infrastructure.Persistence.DatabaseBackupSummary> backups;
            try
            {
                backups = await Task.Run(() => AppServices.ListDatabaseBackups());
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record("SettingsBackups", ex, AppServices.DataFolder);
                backups = Array.Empty<TBDMovies.Infrastructure.Persistence.DatabaseBackupSummary>();
            }

            if (generation != _backupsFlyoutGeneration || !IsLoaded)
            {
                return;
            }

            AvailableBackupsFlyout.Items.Clear();

            if (backups.Count > 0)
            {
                foreach (var backup in backups)
                {
                    var localTime = backup.CreatedAt.ToLocalTime();
                    var sizeMb = (backup.SizeBytes / 1024.0 / 1024.0).ToString("F1", CultureInfo.InvariantCulture);
                    var label = $"{backup.FileName} ({LocalizationService.Digits(localTime.ToString("yyyy-MM-dd HH:mm", LocalizationService.Culture))}, {sizeMb} MB)";
                    var item = new MenuFlyoutItem
                    {
                        Text = label,
                        Icon = new FontIcon { Glyph = "\uE74E" }
                    };
                    var path = backup.FilePath;
                    item.Click += async (_, _) =>
                    {
                        try
                        {
                            await ExecuteRestoreAsync(path);
                        }
                        catch (Exception error)
                        {
                            SecurityDiagnostics.Record("SettingsRestore", error, AppServices.DataFolder);
                            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
                        }
                    };
                    AvailableBackupsFlyout.Items.Add(item);
                }

                AvailableBackupsFlyout.Items.Add(new MenuFlyoutSeparator());
            }
            else
            {
                var emptyItem = new MenuFlyoutItem
                {
                    Text = LocalizationService.Text("NoBackupsFound"),
                    IsEnabled = false
                };
                AvailableBackupsFlyout.Items.Add(emptyItem);
                AvailableBackupsFlyout.Items.Add(new MenuFlyoutSeparator());
            }

            AvailableBackupsFlyout.Items.Add(CreateBrowseBackupMenuItem());
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("SettingsBackups", ex, AppServices.DataFolder);
        }
    }

    private MenuFlyoutItem CreateBrowseBackupMenuItem()
    {
        var browseItem = new MenuFlyoutItem
        {
            Text = LocalizationService.Text("BrowseBackupFile"),
            Icon = new FontIcon { Glyph = "\uE838" }
        };
        browseItem.Click += async (_, _) =>
        {
            try
            {
                await BrowseAndRestoreAsync();
            }
            catch (Exception error)
            {
                SecurityDiagnostics.Record("SettingsRestore", error, AppServices.DataFolder);
                await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
            }
        };
        return browseItem;
    }

    private async Task BrowseAndRestoreAsync()
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        picker.FileTypeFilter.Add(".db");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.WindowHandle);
        var file = await picker.PickSingleFileAsync();
        if (file is not null && IsLoaded)
        {
            await ExecuteRestoreAsync(file.Path);
        }
    }

    private async Task ExecuteRestoreAsync(string backupPath)
    {
        // Claim the shared maintenance slot BEFORE async validation/confirmation. Previously
        // the button was disabled only after both, so a second backup could be picked
        // meanwhile and two restores would run back to back, the second silently overwriting
        // the first one's result and its .pre-restore snapshot; the shared claim also keeps
        // a clear/backup from starting while the database file is being swapped.
        if (!TryClaimDbMaintenance())
        {
            return;
        }

        try
        {
            await ExecuteRestoreCoreAsync(backupPath);
        }
        finally
        {
            ReleaseDbMaintenance();
        }
    }

    private async Task ExecuteRestoreCoreAsync(string backupPath)
    {
        var (withinSafeDirectory, isRestorable) = await Task.Run(() =>
        {
            var safe = AppServices.IsBackupWithinSafeDirectory(backupPath);
            if (!safe)
            {
                return (false, false);
            }

            var restorable = TBDMovies.Infrastructure.Persistence.DatabaseSafetyBackup.IsRestorableDatabase(backupPath, out _);
            return (true, restorable);
        });

        if (!IsLoaded)
        {
            return;
        }

        if (!withinSafeDirectory)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record(
                "SettingsRestore",
                $"Rejected restore outside backup directory: '{backupPath}'.",
                AppServices.DataFolder);
            await ShowMessageAsync(
                LocalizationService.Text("Failed"),
                LocalizationService.Text("RestoreOutsideBackupDirectory"));
            return;
        }

        if (!isRestorable)
        {
            await ShowMessageAsync(
                LocalizationService.Text("Failed"),
                LocalizationService.Text("InvalidBackupFile"));
            return;
        }

        if (!await ConfirmAsync("RestoreBackupConfirmTitle", "RestoreBackupConfirmHelp"))
        {
            return;
        }

        try
        {
            await Task.Run(() => AppServices.RestoreDatabaseBackup(backupPath));
            LibraryDataChanged?.Invoke(this, EventArgs.Empty);
            RefreshFolders();
            RefreshTmdbStatus();
            RefreshTraktStatus();
            RefreshSubDlStatus();
            ShowSettingsStatus(
                InfoBarSeverity.Success,
                LocalizationService.Text("BackupRestoreSuccess"));
        }
        catch (Exception error)
        {
            TBDMovies.Application.Diagnostics.SecurityDiagnostics.Record("SettingsRestore", error, AppServices.DataFolder);
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private void ShowSettingsStatus(InfoBarSeverity severity, string message)
    {
        if (!_hasBeenShown || Visibility != Visibility.Visible)
        {
            return;
        }

        AppToastService.Show(message, severity);
    }

    /// <summary>The destructive confirmations are real, native and correctly themed.</summary>
    private Task<bool> ConfirmAsync(string titleKey, string messageKey) =>
        ConfirmTextAsync(LocalizationService.Text(titleKey), LocalizationService.Text(messageKey));

    private async Task<bool> ConfirmTextAsync(string title, string message)
    {
        if (XamlRoot is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            FlowDirection = LocalizationService.FlowDirection,
            RequestedTheme = ThemeService.ElementTheme,
            Title = title,
            Content = message,
            PrimaryButtonText = LocalizationService.Text("Confirm"),
            CloseButtonText = LocalizationService.Text("Cancel"),
            DefaultButton = ContentDialogButton.Close,
        };

        // D-A24: a confirm queued behind another dialog must not pop up in a
        // later context acting on stale state; drop it after the wait
        // (None = not confirmed, the safe answer).
        return await ContentDialogCoordinator.ShowAsync(dialog, TimeSpan.FromSeconds(60))
            == ContentDialogResult.Primary;
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        if (XamlRoot is null)
        {
            return;
        }

        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                FlowDirection = LocalizationService.FlowDirection,
                RequestedTheme = ThemeService.ElementTheme,
                Title = title,
                Content = message,
                CloseButtonText = LocalizationService.Text("Close"),
            };

            await ContentDialogCoordinator.ShowAsync(dialog);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsPage.ShowMessageAsync] {ex.Message}");
        }
    }

    #region Trakt Integration Controls

    private async void RefreshTraktStatus()
    {
        var generation = _traktGeneration;

        try
        {
            var (config, state, isConfigured) = await Task.Run(() =>
            {
                var cfg = AppServices.TraktConfig;
                var trakt = AppServices.Trakt;
                var st = trakt?.GetSyncState();
                return (cfg, st, trakt is not null);
            });

            if (generation != _traktGeneration) return;
            _lastLoadedTraktConfig = config;

            var isOfficial = string.Equals(config.ClientId, TraktDefaults.OfficialClientId, StringComparison.Ordinal);
            var hasSavedConfig = !string.IsNullOrWhiteSpace(config.ClientId) && !string.IsNullOrWhiteSpace(config.RedirectUri);
            TraktConfigSummaryPanel.Visibility = hasSavedConfig && !_editingTraktConfig ? Visibility.Visible : Visibility.Collapsed;
            TraktConfigInputPanel.Visibility = hasSavedConfig && !_editingTraktConfig ? Visibility.Collapsed : Visibility.Visible;
            TraktEditConfigButton.Visibility = hasSavedConfig && !_editingTraktConfig ? Visibility.Visible : Visibility.Collapsed;
            TraktCancelConfigButton.Visibility = hasSavedConfig && _editingTraktConfig ? Visibility.Visible : Visibility.Collapsed;
            TraktConfigSummaryText.Text = isOfficial
                ? LocalizationService.Text("TraktOfficialAppSummary")
                : (hasSavedConfig ? LocalizationService.Text("TraktConfigConfigured") : string.Empty);
            TraktClientIdMaskedText.Text = hasSavedConfig
                ? (isOfficial ? LocalizationService.Text("TraktOfficialClientIdActive") : string.Format(LocalizationService.Text("TraktClientIdMaskedFormat"), MaskTraktClientId(config.ClientId)))
                : string.Empty;
            if (hasSavedConfig && !_editingTraktConfig)
            {
                // Do not retain saved values in input controls after returning to the ordinary view.
                TraktClientIdBox.Password = string.Empty;
                TraktClientIdBox.PlaceholderText = string.Empty;
                TraktRedirectUriBox.Text = string.Empty;
            }

            if (!isConfigured || state is null)
            {
                TraktConnectedDot.Visibility = Visibility.Collapsed;
                TraktSyncingDot.Visibility = Visibility.Collapsed;
                TraktDisconnectedDot.Visibility = Visibility.Visible;
                TraktStatusText.Text = LocalizationService.Text("TraktStatusNotConfigured");
                TraktAccountInfoText.Text = LocalizationService.Text("TraktNotConfiguredPrompt");
                TraktSyncInfoText.Text = string.Empty;
                TraktErrorText.Visibility = Visibility.Collapsed;

                TraktSaveConfigButton.IsEnabled = !_traktBusy;
                TraktConnectButton.IsEnabled = !_traktBusy && !string.IsNullOrWhiteSpace(config.ClientId) && !string.IsNullOrWhiteSpace(config.RedirectUri);
                TraktConnectButton.Visibility = Visibility.Visible;
                TraktSyncNowButton.Visibility = Visibility.Collapsed;
                TraktDisconnectButton.Visibility = Visibility.Collapsed;
                return;
            }

            if (state.IsSyncing)
            {
                TraktConnectedDot.Visibility = Visibility.Collapsed;
                TraktSyncingDot.Visibility = Visibility.Visible;
                TraktDisconnectedDot.Visibility = Visibility.Collapsed;
                TraktStatusText.Text = LocalizationService.Text("TraktStatusSyncing");
                TraktConnectButton.Visibility = Visibility.Collapsed;
                TraktSyncNowButton.IsEnabled = false;
                TraktDisconnectButton.IsEnabled = false;
            }
            else if (state.AuthState.IsConnected)
            {
                TraktConnectedDot.Visibility = Visibility.Visible;
                TraktSyncingDot.Visibility = Visibility.Collapsed;
                TraktDisconnectedDot.Visibility = Visibility.Collapsed;
                TraktStatusText.Text = LocalizationService.Text("TraktStatusConnected");
                TraktAccountInfoText.Text = string.Format(LocalizationService.Text("TraktConnectedAccountFormat"), state.CurrentAccountId ?? "Trakt User");
                TraktConnectButton.Visibility = Visibility.Collapsed;
                TraktSyncNowButton.Visibility = Visibility.Visible;
                TraktSyncNowButton.IsEnabled = !_traktBusy;
                TraktDisconnectButton.Visibility = Visibility.Visible;
                TraktDisconnectButton.IsEnabled = !_traktBusy;
            }
            else if (!string.IsNullOrWhiteSpace(state.LastAccountId))
            {
                TraktConnectedDot.Visibility = Visibility.Collapsed;
                TraktSyncingDot.Visibility = Visibility.Collapsed;
                TraktDisconnectedDot.Visibility = Visibility.Visible;
                TraktStatusText.Text = LocalizationService.Text("TraktStatusOfflineCache");
                TraktAccountInfoText.Text = string.Format(LocalizationService.Text("TraktOfflineAccountFormat"), state.LastAccountId);
                TraktConnectButton.Visibility = Visibility.Visible;
                TraktConnectButton.IsEnabled = !_traktBusy;
                TraktSyncNowButton.Visibility = Visibility.Collapsed;
                TraktDisconnectButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                TraktConnectedDot.Visibility = Visibility.Collapsed;
                TraktSyncingDot.Visibility = Visibility.Collapsed;
                TraktDisconnectedDot.Visibility = Visibility.Visible;
                TraktStatusText.Text = LocalizationService.Text("TraktStatusDisconnected");
                TraktAccountInfoText.Text = string.Empty;
                TraktConnectButton.Visibility = Visibility.Visible;
                TraktConnectButton.IsEnabled = !_traktBusy;
                TraktSyncNowButton.Visibility = Visibility.Collapsed;
                TraktDisconnectButton.Visibility = Visibility.Collapsed;
            }

            if (state.LastSyncSuccessAt.HasValue)
            {
                TraktSyncInfoText.Text = string.Format(LocalizationService.Text("TraktLastSyncFormat"), state.LastSyncSuccessAt.Value.ToLocalTime().ToString("g"));
            }
            else
            {
                TraktSyncInfoText.Text = LocalizationService.Text("TraktNeverSynced");
            }

            if (!string.IsNullOrWhiteSpace(state.LastSyncError))
            {
                TraktErrorText.Text = string.Format(LocalizationService.Text("TraktLastSyncErrorFormat"), state.LastSyncError);
                TraktErrorText.Visibility = Visibility.Visible;
            }
            else
            {
                TraktErrorText.Visibility = Visibility.Collapsed;
            }

            TraktSaveConfigButton.IsEnabled = !_traktBusy;
        }
        catch (Exception)
        {
            if (generation != _traktGeneration) return;
            TraktConnectedDot.Visibility = Visibility.Collapsed;
            TraktSyncingDot.Visibility = Visibility.Collapsed;
            TraktDisconnectedDot.Visibility = Visibility.Visible;
            TraktSaveConfigButton.IsEnabled = !_traktBusy;
            TraktStatusText.Text = LocalizationService.Text("TraktStatusReadError");
        }
    }

    private async void TraktSaveConfigButton_Click(object sender, RoutedEventArgs e)
    {
        if (_traktBusy) return;

        var typedClientId = TraktClientIdBox.Password?.Trim() ?? string.Empty;
        TraktClientIdBox.Password = string.Empty;
        // Audit 2026-12-30 (27-24): the box is cleared up front, so every
        // non-success exit below (validation, cancelled/throwing confirm,
        // failed save) restores what the user typed instead of forcing a
        // retype. Guarded on the box still being empty so a value typed
        // during an await is never overwritten.
        void RestoreTypedClientId()
        {
            if (typedClientId.Length > 0 && string.IsNullOrEmpty(TraktClientIdBox.Password))
            {
                TraktClientIdBox.Password = typedClientId;
                // Review S3: stay in editing mode after a restore, or the
                // finally RefreshTraktStatus() clears the box again when a
                // saved config exists while not editing (and the input
                // panel collapses with the restored text inside it).
                _editingTraktConfig = true;
            }
        }

        var isEditingExisting = _editingTraktConfig;
        var redirectUri = TraktRedirectUriBox.Text?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(typedClientId) && !isEditingExisting)
        {
            ShowTraktFeedback(LocalizationService.Text("TraktClientIdRequired"), InfoBarSeverity.Error);
            return;
        }

        if (string.IsNullOrWhiteSpace(redirectUri) || !Uri.TryCreate(redirectUri, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            RestoreTypedClientId();
            ShowTraktFeedback(LocalizationService.Text("TraktRedirectUriInvalid"), InfoBarSeverity.Error);
            return;
        }

        // Saving a Trakt config disconnects the account (ConfigureTraktAsync clears the
        // stored credentials) — that must never happen silently (B1-M5). Re-saving the
        // identical config is a no-op instead of a logout, and a real change while
        // connected asks first.
        var effectiveClientId = string.IsNullOrWhiteSpace(typedClientId) && isEditingExisting
            ? _lastLoadedTraktConfig?.ClientId ?? string.Empty
            : typedClientId;
        if (_lastLoadedTraktConfig is { } currentConfig
            && !string.IsNullOrWhiteSpace(effectiveClientId)
            && string.Equals(effectiveClientId, currentConfig.ClientId, StringComparison.Ordinal)
            && string.Equals(redirectUri, currentConfig.RedirectUri, StringComparison.Ordinal))
        {
            _editingTraktConfig = false;
            TraktClientIdBox.PlaceholderText = string.Empty;
            ShowTraktFeedback(LocalizationService.Text("TraktConfigSaved"), InfoBarSeverity.Success);
            RefreshTraktStatus();
            return;
        }

        var isTraktConnected = false;
        try
        {
            isTraktConnected = AppServices.Trakt?.GetSyncState().AuthState.IsConnected == true;
        }
        catch (Exception)
        {
            // If the state cannot be read, warn anyway: disconnecting silently is worse.
            isTraktConnected = _lastLoadedTraktConfig is { } loadedConfig
                && !string.IsNullOrWhiteSpace(loadedConfig.ClientId);
        }

        // Claim busy before the confirm await so a double-click cannot queue a second one.
        _traktBusy = true;
        TraktSaveConfigButton.IsEnabled = false;
        bool disconnectConfirmed;
        try
        {
            disconnectConfirmed = !isTraktConnected
                || await ConfirmAsync("ConfirmDisconnectTraktTitle", "TraktConfigChangeDisconnectBody");
        }
        catch (Exception ex)
        {
            // D-A24: a throwing confirm must not strand _traktBusy/button
            // disabled until the page is reopened (async void handler).
            _traktBusy = false;
            TraktSaveConfigButton.IsEnabled = true;
            RestoreTypedClientId();
            ShowTraktFeedback(MetadataErrorText.For(ex), InfoBarSeverity.Error);
            return;
        }

        if (!disconnectConfirmed)
        {
            _traktBusy = false;
            TraktSaveConfigButton.IsEnabled = true;
            RestoreTypedClientId();
            return;
        }

        var generation = Interlocked.Increment(ref _traktGeneration);
        var cts = new CancellationTokenSource();
        _traktActionCts = cts;

        try
        {
            var missingClientId = await Task.Run(async () =>
            {
                var effectiveClientId = string.IsNullOrWhiteSpace(typedClientId) && isEditingExisting
                    ? AppServices.TraktConfig.ClientId
                    : typedClientId;
                if (string.IsNullOrWhiteSpace(effectiveClientId))
                {
                    return true;
                }

                await AppServices.ConfigureTraktAsync(effectiveClientId, redirectUri, cts.Token).ConfigureAwait(false);
                return false;
            }, cts.Token);

            if (generation == _traktGeneration)
            {
                if (missingClientId)
                {
                    RestoreTypedClientId();
                    ShowTraktFeedback(LocalizationService.Text("TraktClientIdRequired"), InfoBarSeverity.Error);
                }
                else
                {
                    _editingTraktConfig = false;
                    TraktClientIdBox.PlaceholderText = string.Empty;
                    ShowTraktFeedback(LocalizationService.Text("TraktConfigSaved"), InfoBarSeverity.Success);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (generation == _traktGeneration)
            {
                RestoreTypedClientId();
            }
        }
        catch (Exception ex)
        {
            if (generation == _traktGeneration)
            {
                RestoreTypedClientId();
                ShowTraktFeedback(MetadataErrorText.For(ex), InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(_traktActionCts, cts))
            {
                _traktActionCts = null;
            }
            cts.Dispose();
            if (generation == _traktGeneration)
            {
                _traktBusy = false;
                TraktSaveConfigButton.IsEnabled = true;
                RefreshTraktStatus();
            }
        }
    }

    private async void TraktEditConfigButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_traktBusy) return;

            var generation = _traktGeneration;
            var config = _lastLoadedTraktConfig ?? await Task.Run(() => AppServices.TraktConfig);
            if (generation != _traktGeneration || !IsLoaded)
            {
                return;
            }

            _lastLoadedTraktConfig = config;
            if (string.IsNullOrWhiteSpace(config.ClientId) || string.IsNullOrWhiteSpace(config.RedirectUri))
            {
                return;
            }

            _editingTraktConfig = true;
            TraktClientIdBox.Password = string.Empty;
            TraktClientIdBox.PlaceholderText = MaskTraktClientId(config.ClientId);
            TraktRedirectUriBox.Text = config.RedirectUri;
            TraktConfigSummaryPanel.Visibility = Visibility.Collapsed;
            TraktEditConfigButton.Visibility = Visibility.Collapsed;
            TraktConfigInputPanel.Visibility = Visibility.Visible;
            TraktCancelConfigButton.Visibility = Visibility.Visible;
            TraktClientIdBox.Focus(FocusState.Programmatic);
            RefreshTraktStatus();
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("TraktConfig", ex, AppServices.DataFolder);
            if (IsLoaded)
            {
                ShowTraktFeedback(LocalizationService.Text("TraktStatusReadError"), InfoBarSeverity.Error);
            }
        }
    }

    private void TraktCancelConfigButton_Click(object sender, RoutedEventArgs e)
    {
        _editingTraktConfig = false;
        TraktClientIdBox.Password = string.Empty;
        TraktClientIdBox.PlaceholderText = string.Empty;
        TraktRedirectUriBox.Text = string.Empty;
        RefreshTraktStatus();
    }

    private static string MaskTraktClientId(string clientId)
    {
        var value = clientId.Trim();
        if (value.Length < 12)
        {
            return new string('•', Math.Max(8, value.Length));
        }

        return new string('•', value.Length - 4) + value[^4..];
    }

    private async void TraktConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (_traktBusy) return;

        var trakt = AppServices.Trakt;
        if (trakt is null)
        {
            ShowTraktFeedback(LocalizationService.Text("TraktNotConfiguredPrompt"), InfoBarSeverity.Warning);
            return;
        }

        _traktBusy = true;
        var generation = Interlocked.Increment(ref _traktGeneration);

        _traktAuthCts?.Cancel();
        var cts = new CancellationTokenSource();
        _traktAuthCts = cts;

        TraktConnectButton.IsEnabled = false;
        TraktDeviceAuthPanel.Visibility = Visibility.Visible;
        TraktFeedback.IsOpen = false;

        try
        {
            var deviceCode = await Task.Run(async () =>
            {
                return await trakt.BeginAuthAsync(cts.Token).ConfigureAwait(false);
            }, cts.Token);

            if (generation != _traktGeneration) return;

            TraktUserCodeText.Text = deviceCode.UserCode;

            // Validate HTTPS Trakt host before user clicks link; no automatic browser launch during generation.
            _validatedVerificationUrl = ValidateTraktVerificationUrl(deviceCode.VerificationUrl);
            TraktOpenVerificationUrlButton.IsEnabled = _validatedVerificationUrl is not null;

            var authState = await Task.Run(async () =>
            {
                return await trakt.CompleteAuthAsync(deviceCode, cts.Token).ConfigureAwait(false);
            }, cts.Token);

            if (generation != _traktGeneration) return;

            if (authState.IsConnected)
            {
                TraktDeviceAuthPanel.Visibility = Visibility.Collapsed;
                ShowTraktFeedback(LocalizationService.Text("TraktAuthSuccess"), InfoBarSeverity.Success);
            }
        }
        catch (OperationCanceledException)
        {
            if (generation == _traktGeneration)
            {
                TraktDeviceAuthPanel.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("TraktAuth", ex, AppServices.DataFolder);
            if (generation == _traktGeneration)
            {
                TraktDeviceAuthPanel.Visibility = Visibility.Collapsed;
                ShowTraktFeedback(LocalizationService.Text("TraktAuthFailed"), InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(_traktAuthCts, cts))
            {
                _traktAuthCts = null;
            }
            cts.Dispose();
            if (generation == _traktGeneration)
            {
                _traktBusy = false;
                TraktConnectButton.IsEnabled = true;
                RefreshTraktStatus();
            }
        }
    }

    private async void TraktOpenVerificationUrlButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_validatedVerificationUrl is not null &&
                Uri.TryCreate(_validatedVerificationUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps &&
                IsTraktHost(uri.Host))
            {
                await Windows.System.Launcher.LaunchUriAsync(uri);
            }
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("TraktUrl", ex, AppServices.DataFolder);
            ShowTraktFeedback(LocalizationService.Text("TraktLaunchUrlError"), InfoBarSeverity.Error);
        }
    }

    private void TraktCancelAuthButton_Click(object sender, RoutedEventArgs e)
    {
        Interlocked.Increment(ref _traktGeneration);
        _traktAuthCts?.Cancel();
        _traktAuthCts = null;
        _traktBusy = false;
        TraktDeviceAuthPanel.Visibility = Visibility.Collapsed;
        TraktConnectButton.IsEnabled = true;
        TraktSaveConfigButton.IsEnabled = true;
        RefreshTraktStatus();
    }

    private async void TraktSyncNowButton_Click(object sender, RoutedEventArgs e)
    {
        if (_traktBusy) return;

        var trakt = AppServices.Trakt;
        if (trakt is null) return;

        _traktBusy = true;
        var generation = Interlocked.Increment(ref _traktGeneration);
        var cts = new CancellationTokenSource();
        _traktActionCts = cts;

        TraktSyncNowButton.IsEnabled = false;
        TraktDisconnectButton.IsEnabled = false;
        TraktConnectedDot.Visibility = Visibility.Collapsed;
        TraktSyncingDot.Visibility = Visibility.Visible;
        TraktDisconnectedDot.Visibility = Visibility.Collapsed;
        TraktStatusText.Text = LocalizationService.Text("TraktStatusSyncing");

        try
        {
            var result = await Task.Run(async () =>
            {
                return await trakt.SyncAsync(cts.Token).ConfigureAwait(false);
            }, cts.Token);

            if (generation == _traktGeneration)
            {
                if (result.Success)
                {
                    ShowTraktFeedback(LocalizationService.Text("TraktSyncSuccess") ?? "Trakt synchronization completed successfully.", InfoBarSeverity.Success);
                }
                else
                {
                    ShowTraktFeedback(result.AbortReason ?? "Synchronization did not complete.", InfoBarSeverity.Warning);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("TraktSync", ex, AppServices.DataFolder);
            if (generation == _traktGeneration)
            {
                ShowTraktFeedback(LocalizationService.Text("TraktSyncFailed"), InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(_traktActionCts, cts))
            {
                _traktActionCts = null;
            }
            cts.Dispose();
            if (generation == _traktGeneration)
            {
                _traktBusy = false;
                TraktSyncNowButton.IsEnabled = true;
                TraktDisconnectButton.IsEnabled = true;
                RefreshTraktStatus();
            }
        }
    }

    private async void TraktDisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_traktBusy) return;

            var trakt = AppServices.Trakt;
            if (trakt is null) return;

            if (!await ConfirmAsync("ConfirmDisconnectTraktTitle", "ConfirmDisconnectTraktBody"))
            {
                return;
            }

            if (_traktBusy || !IsLoaded) return;

            _traktBusy = true;
            var generation = Interlocked.Increment(ref _traktGeneration);
            var cts = new CancellationTokenSource();
            _traktActionCts = cts;

            TraktDisconnectButton.IsEnabled = false;

            try
            {
                await Task.Run(async () =>
                {
                    await trakt.DisconnectAsync(cts.Token).ConfigureAwait(false);
                }, cts.Token);

                if (generation == _traktGeneration)
                {
                    ShowTraktFeedback(LocalizationService.Text("TraktDisconnectedFeedback") ?? "Disconnected from Trakt. Offline cache is retained.", InfoBarSeverity.Informational);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                SecurityDiagnostics.Record("TraktDisconnect", ex, AppServices.DataFolder);
                if (generation == _traktGeneration)
                {
                    ShowTraktFeedback(LocalizationService.Text("TraktDisconnectFailed"), InfoBarSeverity.Error);
                }
            }
            finally
            {
                if (ReferenceEquals(_traktActionCts, cts))
                {
                    _traktActionCts = null;
                }
                cts.Dispose();
                if (generation == _traktGeneration)
                {
                    _traktBusy = false;
                    TraktDisconnectButton.IsEnabled = true;
                    RefreshTraktStatus();
                }
            }
        }
        catch (Exception ex)
        {
            SecurityDiagnostics.Record("TraktDisconnect", ex, AppServices.DataFolder);
            if (IsLoaded)
            {
                ShowTraktFeedback(LocalizationService.Text("TraktDisconnectFailed"), InfoBarSeverity.Error);
            }
        }
    }

    private void ShowTraktFeedback(string message, InfoBarSeverity severity)
    {
        TraktFeedback.Message = message;
        TraktFeedback.Severity = severity;
        TraktFeedback.IsOpen = _hasBeenShown && Visibility == Visibility.Visible;
    }

    private static bool IsTraktHost(string host) =>
        host.Equals("trakt.tv", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".trakt.tv", StringComparison.OrdinalIgnoreCase);

    private static string? ValidateTraktVerificationUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        if (Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            IsTraktHost(uri.Host))
        {
            return uri.AbsoluteUri;
        }
        return null;
    }

    private void RefreshSubDlStatus()
    {
        var configured = AppSettingsStore.IsSubDlConfigured();
        SubDlConnectedDot.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
        SubDlMissingDot.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
        SubDlStatusText.Text = LocalizationService.Text(configured ? "TmdbConnected" : "NotConfigured");
        SubDlApiKeyBox.PlaceholderText = configured ? "••••••••••••" : string.Empty;
        RemoveSubDlApiKeyButton.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowSubDlFeedback(string message, InfoBarSeverity severity)
    {
        SubDlFeedback.Message = message;
        SubDlFeedback.Severity = severity;
        SubDlFeedback.IsOpen = _hasBeenShown && Visibility == Visibility.Visible;
    }

    private void SaveSubDlApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        var candidate = SubDlApiKeyBox.Password;
        SubDlApiKeyBox.Password = string.Empty;

        var sanitized = TBDMovies.Application.Services.SettingsService.SanitizeAndValidateSubDlApiKey(candidate);
        if (sanitized is null)
        {
            ShowSubDlFeedback(LocalizationService.Text("SubDlInvalidKey"), InfoBarSeverity.Warning);
            RefreshSubDlStatus();
            return;
        }

        if (AppSettingsStore.SaveSubDlApiKey(sanitized))
        {
            ShowSubDlFeedback(LocalizationService.Text("SubDlKeySaved"), InfoBarSeverity.Success);
        }
        else
        {
            ShowSubDlFeedback(LocalizationService.Text("TmdbCredentialStorageError"), InfoBarSeverity.Error);
        }

        RefreshSubDlStatus();
    }

    private async void RemoveSubDlApiKeyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!await ConfirmAsync("ConfirmRemoveSubDlTitle", "ConfirmRemoveSubDlBody"))
            {
                return;
            }

            if (!IsLoaded)
            {
                return;
            }

            SubDlApiKeyBox.Password = string.Empty;
            if (AppSettingsStore.RemoveSubDlApiKey())
            {
                SubDlFeedback.IsOpen = false;
            }
            else
            {
                ShowSubDlFeedback(LocalizationService.Text("TmdbCredentialStorageError"), InfoBarSeverity.Error);
            }

            RefreshSubDlStatus();
        }
        catch (Exception error)
        {
            await ShowMessageAsync(LocalizationService.Text("Failed"), MetadataErrorText.For(error));
        }
    }

    private void GetSubDlKeyButton_Click(object sender, RoutedEventArgs e)
    {
        _ = Windows.System.Launcher.LaunchUriAsync(new Uri("https://subdl.com"));
    }

    #endregion
}

/// <summary>One configured media root in Settings with async online/offline reachability state.</summary>
public sealed class MediaFolderDisplayRow : INotifyPropertyChanged
{
    private bool? _isReachable;

    public MediaFolderDisplayRow(string path, MediaFolderKind kind, bool enabled)
    {
        Path = path;
        Kind = kind;
        Enabled = enabled;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Path { get; }
    public MediaFolderKind Kind { get; }
    public bool Enabled { get; }
    public int KindIndex => (int)Kind;
    public string ReplaceLabel => LocalizationService.Text("ReplaceFolder");
    public string RemoveLabel => LocalizationService.Text("RemoveFolder");
    public string ScanNowLabel => LocalizationService.Text("ScanNow");
    public string EnabledLabel => LocalizationService.Text("FolderEnabled");
    public string KindAutoLabel => LocalizationService.Text("FolderKindAuto");
    public string KindMoviesLabel => LocalizationService.Text("FolderKindMovies");
    public string KindTvLabel => LocalizationService.Text("FolderKindTv");
    public string KindMixedLabel => LocalizationService.Text("FolderKindMixed");

    public bool? IsReachable
    {
        get => _isReachable;
        set
        {
            if (_isReachable == value)
            {
                return;
            }

            _isReachable = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsReachable)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusBadgeVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OnlineDotVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OfflineDotVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
        }
    }

    public Visibility StatusBadgeVisibility => _isReachable.HasValue ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OnlineDotVisibility => _isReachable == true ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OfflineDotVisibility => _isReachable == false ? Visibility.Visible : Visibility.Collapsed;
    public string StatusText => _isReachable == true
        ? LocalizationService.Text("FolderStatusOnline")
        : LocalizationService.Text("FolderStatusOffline");
}
