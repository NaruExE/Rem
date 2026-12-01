using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using REM.Models;
using REM.Services;

namespace REM.ViewModels;

public sealed partial class StreamWatcherViewModel
{
    private SponsorBlockService _sponsorBlock = null!;
    private MediaQueueController _queue = null!;
    private Action<MediaHandoffPayload>? _onSwitchToAudio;
    private Action<string>? _onSendToWatchParty;

    private CancellationTokenSource? _metaCts;
    private CancellationTokenSource? _loadingThumbCts;
    private CancellationTokenSource? _preResolveCts;
    private CancellationTokenSource? _sleepCts;
    private CancellationTokenSource? _uptimeCts;
    private DateTimeOffset? _currentLiveStartedAtUtc;
    private IReadOnlyList<SponsorBlockSegment> _sponsorSegments = [];
    private readonly HashSet<string> _skippedSponsorUuids = new(StringComparer.Ordinal);
    private double _lastSponsorUndoSeconds;
    private DateTime _lastResumeSaveUtc = DateTime.MinValue;
    private string? _preResolvingNextUrl;
    private string? _preResolvedNextUrl;
    private bool _endOfTrackSleepArmed;
    private bool _isAdvancingQueue;
    private YouTubeSearchItem? _pendingPlaylistAddItem;
    private List<MediaPlaylistItemRecord> _allOpenedPlaylistItems = [];
    private long _renamingPlaylistId;

    public IReadOnlyList<SleepTimerRowViewModel> SleepTimerRows { get; private set; } = [];
    public IReadOnlyList<SkeletonCardPlaceholder> SkeletonCards => SkeletonCardPlaceholder.Eight;

    public ObservableCollection<QueuedMediaRowViewModel> QueueItems { get; } = [];
    public ObservableCollection<MediaPlaylistCardViewModel> Playlists { get; } = [];
    public ObservableCollection<MediaPlaylistItemRowViewModel> OpenedPlaylistItems { get; } = [];
    public ObservableCollection<MediaChapterRowViewModel> CurrentChapters { get; } = [];
    public ObservableCollection<MediaSubtitleOptionViewModel> AvailableSubtitles { get; } = [];
    public ObservableCollection<MediaPlaylistPickerRowViewModel> AddToPlaylistChoices { get; } = [];

    [ObservableProperty]
    private bool _isFeedLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowVideoSurface))]
    [NotifyPropertyChangedFor(nameof(ShowWatchLoadingScreen))]
    [NotifyPropertyChangedFor(nameof(ShowAudioOnlyStage))]
    [NotifyPropertyChangedFor(nameof(ShowBufferingPill))]
    private bool _isResolvingMedia;

    [ObservableProperty]
    private string _loadingStageText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadingThumbnail))]
    private Bitmap? _loadingThumbnailBitmap;

    public bool HasLoadingThumbnail => LoadingThumbnailBitmap is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBufferingPill))]
    private string _bufferingPillText = string.Empty;

    public bool ShowBufferingPill => !string.IsNullOrEmpty(BufferingPillText) && !IsResolvingMedia && IsWatchMode;
    public bool IsAudioOnlyWatchMode => _engine.IsAudioOnlyQuality;
    // mutually exclusive with VlcVideoView because Win32 HWND punches a hole straight through Avalonia layers
    public bool ShowVideoSurface => IsWatchMode && !IsResolvingMedia && !IsAudioOnlyWatchMode;
    public bool ShowWatchLoadingScreen => IsWatchMode && IsResolvingMedia;
    public bool ShowAudioOnlyStage => IsWatchMode && !IsResolvingMedia && IsAudioOnlyWatchMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWatchSidebar))]
    [NotifyPropertyChangedFor(nameof(IsShowingChatInSidebar))]
    [NotifyPropertyChangedFor(nameof(IsShowingQueueInSidebar))]
    private bool _isQueueSidebarOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChatTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsQueueTabSelected))]
    [NotifyPropertyChangedFor(nameof(IsShowingChatInSidebar))]
    [NotifyPropertyChangedFor(nameof(IsShowingQueueInSidebar))]
    private string _activeSidebarTab = "Chat";

    public bool IsChatTabSelected => ActiveSidebarTab == "Chat";
    public bool IsQueueTabSelected => ActiveSidebarTab == "Queue";
    public bool ShowWatchSidebar => IsWatchMode && ((IsCurrentSourceTwitch && IsChatEnabled) || IsQueueSidebarOpen);
    public bool IsShowingChatInSidebar => ShowWatchSidebar && IsCurrentSourceTwitch && IsChatEnabled && ActiveSidebarTab == "Chat";
    public bool IsShowingQueueInSidebar => ShowWatchSidebar && (!IsCurrentSourceTwitch || !IsChatEnabled || ActiveSidebarTab == "Queue");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QueueBadgeLabel))]
    [NotifyPropertyChangedFor(nameof(HasQueueItems))]
    private int _queueCount;

    public bool HasQueueItems => QueueCount > 0;
    public string QueueBadgeLabel => QueueCount > 0 ? $"Queue ({QueueCount})" : "Queue";

    [ObservableProperty]
    private bool _isQueueShuffled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepeatLabel))]
    [NotifyPropertyChangedFor(nameof(IsRepeatActive))]
    private MediaRepeatMode _repeatMode = MediaRepeatMode.Off;

    public bool IsRepeatActive => RepeatMode != MediaRepeatMode.Off;
    public string RepeatLabel => RepeatMode switch
    {
        MediaRepeatMode.All => "Repeat All",
        MediaRepeatMode.One => "Repeat 1",
        _ => "Repeat Off"
    };

    [ObservableProperty]
    private bool _hasNextTrack;

    [ObservableProperty]
    private bool _hasPreviousTrack;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPlaySavedList))]
    private bool _isSavedTabSelected;

    public bool CanPlaySavedList => IsSavedTabSelected && YouTubeFeedItems.Count > 0;

    [ObservableProperty]
    private bool _isPlaylistsTabSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenedPlaylist))]
    [NotifyPropertyChangedFor(nameof(OpenedPlaylistTitle))]
    [NotifyPropertyChangedFor(nameof(OpenedPlaylistSummary))]
    private MediaPlaylistRecord? _openedPlaylist;

    public bool HasOpenedPlaylist => OpenedPlaylist is not null;
    public string OpenedPlaylistTitle => OpenedPlaylist?.Name ?? string.Empty;
    public string OpenedPlaylistSummary => OpenedPlaylist?.DurationSummary ?? string.Empty;

    [ObservableProperty]
    private string _playlistFilterQuery = string.Empty;

    partial void OnPlaylistFilterQueryChanged(string value) => RefreshFilteredOpenedPlaylistItems();

    [ObservableProperty]
    private bool _isPlaylistCreateOpen;

    [ObservableProperty]
    private string _newPlaylistNameInput = string.Empty;

    [ObservableProperty]
    private bool _isPlaylistImportOpen;

    [ObservableProperty]
    private string _importPlaylistUrlInput = string.Empty;

    [ObservableProperty]
    private bool _isPlaylistRenameOpen;

    [ObservableProperty]
    private string _renamePlaylistInput = string.Empty;

    [ObservableProperty]
    private bool _isAddToPlaylistPickerOpen;

    [ObservableProperty]
    private string _addToPlaylistItemTitle = string.Empty;

    [ObservableProperty]
    private string _quickNewPlaylistName = string.Empty;

    [ObservableProperty]
    private bool _hasLoadedExternalPlaylist;

    [ObservableProperty]
    private string _loadedExternalPlaylistTitle = string.Empty;

    [ObservableProperty]
    private string _loadedExternalPlaylistUrl = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLiveUptime))]
    private string _liveUptimeText = string.Empty;

    public bool HasLiveUptime => IsWatchMode && IsCurrentSourceTwitch && !string.IsNullOrEmpty(LiveUptimeText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentChapters))]
    private string _currentChapterTitle = string.Empty;

    public bool HasCurrentChapters => CurrentChapters.Count > 0;

    [ObservableProperty]
    private bool _hasAvailableSubtitles;

    [ObservableProperty]
    private string _activeSubtitleLabel = "CC";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSponsorSkipBanner))]
    private string _sponsorSkipBannerText = string.Empty;

    public bool HasSponsorSkipBanner => !string.IsNullOrEmpty(SponsorSkipBannerText);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSleepTimer))]
    private string _sleepTimerBadge = string.Empty;

    public bool HasSleepTimer => !string.IsNullOrEmpty(SleepTimerBadge);

    [ObservableProperty]
    private bool _sleepTimerKillEngine;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResumeBanner))]
    private string _resumeBannerText = string.Empty;

    public bool HasResumeBanner => !string.IsNullOrEmpty(ResumeBannerText);

    private void InitializeWatchFeatures(
        SponsorBlockService sponsorBlock,
        MediaQueueController queue,
        Action<MediaHandoffPayload>? onSwitchToAudio,
        Action<string>? onSendToWatchParty)
    {
        _sponsorBlock = sponsorBlock;
        _queue = queue;
        _onSwitchToAudio = onSwitchToAudio;
        _onSendToWatchParty = onSendToWatchParty;

        SleepTimerRows = SleepTimerOption.Defaults.Select(opt => new SleepTimerRowViewModel(opt, SetSleepTimer)).ToList();
        _engine.EndReached += OnEngineEndReached;
        _queue.QueueChanged += OnQueueChanged;
        SyncQueueUi();
    }

    private void DisposeWatchFeatures()
    {
        _engine.EndReached -= OnEngineEndReached;
        _queue.QueueChanged -= OnQueueChanged;

        CancelAndDispose(ref _metaCts);
        CancelAndDispose(ref _loadingThumbCts);
        CancelAndDispose(ref _preResolveCts);
        CancelAndDispose(ref _sleepCts);
        CancelAndDispose(ref _uptimeCts);

        var prevThumb = LoadingThumbnailBitmap;
        LoadingThumbnailBitmap = null;
        prevThumb?.Dispose();

        ClearPlaylistCards();
        OpenedPlaylistItems.Clear();
        QueueItems.Clear();
        CurrentChapters.Clear();
        AvailableSubtitles.Clear();
        _onSwitchToAudio = null;
        _onSendToWatchParty = null;
    }

    public async Task AcceptHandoffAsync(MediaHandoffPayload payload)
    {
        if (_disposed)
        {
            return;
        }

        if (payload.QueueSnapshot.Count > 0)
        {
            _queue.ImportSnapshot(
                payload.QueueSnapshot,
                payload.CurrentQueueIndex,
                payload.IsShuffled,
                payload.RepeatMode);
        }
        else
        {
            _queue.SetSingleAndPlay(new QueuedMediaItem(
                Guid.NewGuid().ToString("N"),
                payload.VideoId ?? payload.Url,
                payload.Title,
                payload.Channel,
                payload.Url,
                payload.ThumbnailUrl,
                null,
                payload.IsLive,
                payload.SourceType));
        }

        var isTwitch = string.Equals(payload.SourceType, "Twitch", StringComparison.OrdinalIgnoreCase) ||
                       YouTubeAudioService.IsTwitchUrl(payload.Url);
        var login = isTwitch ? ExtractTwitchLoginFromUrl(payload.Url) : null;
        var ytItem = !isTwitch && !string.IsNullOrWhiteSpace(payload.VideoId)
            ? new YouTubeSearchItem(payload.VideoId, payload.Title, payload.Channel, null, payload.Url, payload.ThumbnailUrl)
            : null;
        var startMs = payload.PositionSeconds > 2 && !payload.IsLive
            ? (long)Math.Round(payload.PositionSeconds * 1000.0)
            : 0L;

        await StartWatchingStreamAsync(
            url: payload.Url,
            title: payload.Title,
            channelLabel: payload.Channel,
            isTwitch: isTwitch,
            twitchLogin: login,
            twitchUserId: null,
            ytItem: ytItem,
            overrideStartPositionMs: startMs > 0 ? startMs : null);
    }

    private void PrepareWatchLoadingStage(
        bool isTwitch,
        string stageText,
        string? thumbUrl,
        DateTimeOffset? liveStartedAtUtc)
    {
        CancelAndDispose(ref _metaCts);
        CancelAndDispose(ref _uptimeCts);
        _currentLiveStartedAtUtc = liveStartedAtUtc;
        LiveUptimeText = string.Empty;

        CurrentChapters.Clear();
        CurrentChapterTitle = string.Empty;
        OnPropertyChanged(nameof(HasCurrentChapters));

        AvailableSubtitles.Clear();
        HasAvailableSubtitles = false;
        ActiveSubtitleLabel = "CC";

        _sponsorSegments = [];
        _skippedSponsorUuids.Clear();
        SponsorSkipBannerText = string.Empty;
        ResumeBannerText = string.Empty;

        IsResolvingMedia = true;
        LoadingStageText = stageText;
        ActiveSidebarTab = isTwitch && IsChatEnabled ? "Chat" : "Queue";

        if (ShowThumbnails && !string.IsNullOrWhiteSpace(thumbUrl))
        {
            _ = LoadLoadingThumbnailAsync(thumbUrl);
        }
        else
        {
            var prev = LoadingThumbnailBitmap;
            LoadingThumbnailBitmap = null;
            prev?.Dispose();
        }
    }

    private void CompleteWatchLoadingStage(string? resolvedTitle)
    {
        IsResolvingMedia = false;
        LoadingStageText = string.Empty;
        var prev = LoadingThumbnailBitmap;
        LoadingThumbnailBitmap = null;
        prev?.Dispose();

        if (!string.IsNullOrWhiteSpace(resolvedTitle))
        {
            CurrentTitle = resolvedTitle;
        }

        if (IsCurrentSourceTwitch)
        {
            StartLiveUptimeTimer();
        }
    }

    private void CancelWatchLoadingStage(string bannerText)
    {
        IsResolvingMedia = false;
        LoadingStageText = string.Empty;
        var prev = LoadingThumbnailBitmap;
        LoadingThumbnailBitmap = null;
        prev?.Dispose();
        StatusBannerText = bannerText;
    }

    private async Task LoadLoadingThumbnailAsync(string url)
    {
        CancelAndDispose(ref _loadingThumbCts);
        var cts = new CancellationTokenSource();
        _loadingThumbCts = cts;
        try
        {
            var bmp = await _youtube.LoadSmallThumbnailAsync(url, cts.Token);
            if (bmp is not null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || cts.IsCancellationRequested || !IsResolvingMedia)
                    {
                        bmp.Dispose();
                        return;
                    }

                    var prev = LoadingThumbnailBitmap;
                    LoadingThumbnailBitmap = bmp;
                    prev?.Dispose();
                });
            }
        }
        catch
        {
        }
    }

    [RelayCommand]
    private void CancelMediaLoad()
    {
        CancelAndDispose(ref _workCts);
        CancelWatchLoadingStage("Loading cancelled.");
        BackToBrowse();
    }

    [RelayCommand]
    private void SwitchBackToVideoQuality()
    {
        SelectedQualityOption = QualityOptions.FirstOrDefault(q => q.Key == "best") ?? QualityOptions[0];
    }

    [RelayCommand]
    private async Task JumpToLiveAsync()
    {
        if (_disposed || !IsLiveStream)
        {
            return;
        }

        IsResolvingMedia = true;
        LoadingStageText = "Jumping to live edge...";
        try
        {
            await _engine.ReloadLiveEdgeAsync();
            ShowTransientBanner("Synced to live edge.");
        }
        finally
        {
            IsResolvingMedia = false;
            LoadingStageText = string.Empty;
        }
    }

    [RelayCommand]
    private void ToggleQueueSidebar()
    {
        if (IsQueueSidebarOpen && ActiveSidebarTab == "Queue")
        {
            IsQueueSidebarOpen = false;
            if (IsCurrentSourceTwitch && IsChatEnabled)
            {
                ActiveSidebarTab = "Chat";
            }
            return;
        }

        ActiveSidebarTab = "Queue";
        IsQueueSidebarOpen = true;
    }

    [RelayCommand]
    private void SelectSidebarTab(string? tab)
    {
        ActiveSidebarTab = string.Equals(tab, "Chat", StringComparison.OrdinalIgnoreCase) && IsCurrentSourceTwitch && IsChatEnabled
            ? "Chat"
            : "Queue";
    }

    private void OnQueueChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(SyncQueueUi);

    private void SyncQueueUi()
    {
        if (_disposed)
        {
            return;
        }

        var snapshot = _queue.Items;
        var currentIndex = _queue.CurrentIndex;
        QueueItems.Clear();
        for (var i = 0; i < snapshot.Count; i++)
        {
            var idx = i;
            QueueItems.Add(new QueuedMediaRowViewModel(
                snapshot[i],
                idx,
                idx == currentIndex,
                snapshot.Count,
                JumpToQueueIndexAsync,
                MoveQueueItemByDelta,
                RemoveQueueIndex));
        }

        QueueCount = snapshot.Count;
        IsQueueShuffled = _queue.IsShuffled;
        RepeatMode = _queue.RepeatMode;
        HasNextTrack = _queue.HasNext;
        HasPreviousTrack = _queue.HasPrevious || (HasMedia && !IsLiveStream && SeekMaxSeconds > 4);
    }

    private Task JumpToQueueIndexAsync(int index)
    {
        if (_disposed || _queue.JumpToIndex(index) is not { } target)
        {
            return Task.CompletedTask;
        }

        return PlayQueuedMediaItemAsync(target);
    }

    private Task PlayQueuedMediaItemAsync(QueuedMediaItem item)
    {
        var isTwitch = string.Equals(item.SourceType, "Twitch", StringComparison.OrdinalIgnoreCase);
        return StartWatchingStreamAsync(
            url: item.Url,
            title: item.Title,
            channelLabel: item.Channel,
            isTwitch: isTwitch,
            twitchLogin: isTwitch ? ExtractTwitchLoginFromUrl(item.Url) : null,
            twitchUserId: null,
            ytItem: !isTwitch ? item.ToYouTubeSearchItem() : null,
            twitchStartedAtUtc: item.LiveStartedAtUtc);
    }

    private void MoveQueueItemByDelta(int index, int delta) =>
        _queue.MoveItem(index, index + delta);

    private void RemoveQueueIndex(int index) =>
        _queue.RemoveAt(index);

    [RelayCommand]
    public async Task PlayNextAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (!_queue.TryAdvanceNext(userInitiated: true, out var next) || next is null)
        {
            ShowTransientBanner("End of queue.");
            return;
        }

        await PlayQueuedMediaItemAsync(next);
    }

    [RelayCommand]
    public async Task PlayPreviousAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (HasMedia && !IsLiveStream && _engine.PositionMs > 4_000)
        {
            await _engine.SeekAsync(0);
            return;
        }

        if (_queue.TryStepPrevious(out var prev) && prev is not null)
        {
            await PlayQueuedMediaItemAsync(prev);
        }
        else if (HasMedia && !IsLiveStream)
        {
            await _engine.SeekAsync(0);
        }
    }

    [RelayCommand]
    private void ToggleShuffle()
    {
        var shuffled = _queue.ToggleShuffle();
        ShowTransientBanner(shuffled ? "Shuffle On" : "Shuffle Off");
    }

    [RelayCommand]
    private void CycleRepeatMode()
    {
        var mode = _queue.CycleRepeatMode();
        ShowTransientBanner($"Repeat: {mode}");
    }

    [RelayCommand]
    private void ClearUpNext() => _queue.ClearUpNext();

    [RelayCommand]
    private async Task SaveQueueAsPlaylistAsync()
    {
        var items = _queue.Items;
        if (_disposed || items.Count == 0)
        {
            return;
        }

        var name = items.Count == 1 ? items[0].Title : $"Watch Queue ({items.Count})";
        var pl = _database.CreateMediaPlaylist(_profileId, name);
        _database.AddMediaPlaylistItems(pl.Id, items);
        ActivityNotice = $"Saved {items.Count} item(s) to playlist '{pl.Name}'.";
        if (IsPlaylistsTabSelected)
        {
            await LoadPlaylistsTabAsync();
        }
    }

    [RelayCommand]
    private void PlayAllLoadedPlaylist()
    {
        if (SearchResults.Count == 0)
        {
            return;
        }

        var first = _queue.PlayAll(SearchResults.Select(r => QueuedMediaItem.FromYouTube(r.Item)), shuffle: false);
        if (first is not null)
        {
            _ = PlayQueuedMediaItemAsync(first);
        }
    }

    [RelayCommand]
    private async Task ImportLoadedExternalPlaylistAsync()
    {
        if (_disposed || SearchResults.Count == 0)
        {
            return;
        }

        var title = string.IsNullOrWhiteSpace(LoadedExternalPlaylistTitle) ? "Imported YouTube Playlist" : LoadedExternalPlaylistTitle;
        var pl = _database.CreateMediaPlaylist(_profileId, title, sourcePlaylistUrl: LoadedExternalPlaylistUrl);
        _database.AddMediaPlaylistItems(pl.Id, SearchResults.Select(r => QueuedMediaItem.FromYouTube(r.Item)));
        ActivityNotice = $"Saved playlist '{pl.Name}' ({SearchResults.Count} videos).";
        if (IsPlaylistsTabSelected)
        {
            await LoadPlaylistsTabAsync();
        }
    }

    [RelayCommand]
    private void PlayAllSaved()
    {
        if (YouTubeFeedItems.Count == 0)
        {
            return;
        }

        var first = _queue.PlayAll(YouTubeFeedItems.Select(x => QueuedMediaItem.FromYouTube(x.Item)), shuffle: false);
        if (first is not null)
        {
            _ = PlayQueuedMediaItemAsync(first);
        }
    }

    [RelayCommand]
    private void ShuffleSaved()
    {
        if (YouTubeFeedItems.Count == 0)
        {
            return;
        }

        var first = _queue.PlayAll(YouTubeFeedItems.Select(x => QueuedMediaItem.FromYouTube(x.Item)), shuffle: true);
        if (first is not null)
        {
            _ = PlayQueuedMediaItemAsync(first);
        }
    }

    [RelayCommand]
    private void SwitchToAudio()
    {
        if (_disposed || !HasMedia || _onSwitchToAudio is null)
        {
            return;
        }

        var url = _currentMediaUrl ?? _engine.CurrentSourceUrl ?? _queue.CurrentItem?.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var (snapItems, snapIdx, snapShuffled, snapRepeat) = _queue.ExportSnapshot();
        var payload = new MediaHandoffPayload(
            url,
            CurrentTitle,
            CurrentChannelSubtitle,
            _currentYouTubeItem?.VideoId,
            _currentYouTubeItem?.EffectiveThumbnailUrl,
            IsLiveStream ? 0 : (_engine.PositionMs / 1000.0),
            IsLiveStream,
            IsCurrentSourceTwitch ? "Twitch" : "YouTube",
            snapItems,
            snapIdx,
            snapShuffled,
            snapRepeat);

        _onSwitchToAudio(payload);
    }

    [RelayCommand]
    private void SendToWatchParty()
    {
        if (_disposed || _onSendToWatchParty is null)
        {
            return;
        }

        var url = _currentMediaUrl ?? _engine.CurrentSourceUrl;
        if (!string.IsNullOrWhiteSpace(url))
        {
            _onSendToWatchParty(url);
        }
    }

    [RelayCommand]
    private void JumpToChapter(MediaChapter? chapter)
    {
        if (chapter is null || IsLiveStream)
        {
            return;
        }

        _ = _engine.SeekAsync((long)Math.Round(chapter.StartSeconds * 1000.0));
        UpdateCurrentChapterFromPosition(chapter.StartSeconds);
    }

    private async Task SelectSubtitleTrackAsync(MediaSubtitleTrackInfo info)
    {
        if (_disposed)
        {
            return;
        }

        var ok = await _engine.AddExternalSubtitleUrlAsync(info.Url);
        ActiveSubtitleLabel = ok ? $"CC · {info.LanguageCode.ToUpperInvariant()}" : "CC";
        ShowTransientBanner(ok ? $"Loaded subtitles: {info.Label}" : "Could not attach subtitles.");
    }

    [RelayCommand]
    private void UndoLastSponsorSkip()
    {
        if (_disposed || _lastSponsorUndoSeconds < 0)
        {
            return;
        }

        SponsorSkipBannerText = string.Empty;
        _ = _engine.SeekAsync((long)Math.Round(_lastSponsorUndoSeconds * 1000.0));
    }

    [RelayCommand]
    private void StartOverCurrent()
    {
        ResumeBannerText = string.Empty;
        if (!IsLiveStream)
        {
            _ = _engine.SeekAsync(0);
        }
    }

    [RelayCommand]
    private void SetSleepTimer(SleepTimerOption? option)
    {
        CancelAndDispose(ref _sleepCts);
        _endOfTrackSleepArmed = false;

        if (option is null || (option.Minutes <= 0 && !option.EndOfTrack))
        {
            SleepTimerBadge = string.Empty;
            return;
        }

        if (option.EndOfTrack)
        {
            _endOfTrackSleepArmed = true;
            SleepTimerBadge = "Sleep: End";
            return;
        }

        var cts = new CancellationTokenSource();
        _sleepCts = cts;
        var remaining = TimeSpan.FromMinutes(option.Minutes);
        SleepTimerBadge = $"Sleep: {(int)Math.Ceiling(remaining.TotalMinutes)}m";

        _ = Task.Run(async () =>
        {
            try
            {
                var endsAt = DateTimeOffset.UtcNow + remaining;
                while (!cts.Token.IsCancellationRequested && !_disposed)
                {
                    var left = endsAt - DateTimeOffset.UtcNow;
                    if (left <= TimeSpan.Zero)
                    {
                        await TriggerSleepExpiryAsync(cts.Token).ConfigureAwait(false);
                        return;
                    }

                    var label = left.TotalSeconds <= 60
                        ? $"Sleep: {Math.Max(1, (int)left.TotalSeconds)}s"
                        : $"Sleep: {Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))}m";
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_disposed && !cts.IsCancellationRequested)
                        {
                            SleepTimerBadge = label;
                        }
                    });

                    await Task.Delay(left.TotalSeconds <= 60 ? 1000 : 15_000, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, cts.Token);
    }

    [RelayCommand]
    private void CancelSleepTimer() => SetSleepTimer(null);

    private async Task TriggerSleepExpiryAsync(CancellationToken ct)
    {
        var originalVol = _engine.Volume;
        for (var step = 4; step >= 1; step--)
        {
            if (ct.IsCancellationRequested || _disposed)
            {
                return;
            }

            await _engine.SetVolumeAsync(Math.Max(0, (originalVol * step) / 5)).ConfigureAwait(false);
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }

        await _engine.PauseAsync().ConfigureAwait(false);
        await _engine.SetVolumeAsync(originalVol).ConfigureAwait(false);

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            SleepTimerBadge = string.Empty;
            _endOfTrackSleepArmed = false;
            ShowTransientBanner(SleepTimerKillEngine ? "Sleep timer stopped Stream Watcher." : "Sleep timer paused video.");
            if (SleepTimerKillEngine)
            {
                _module.Kill();
            }
        });
    }

    private void StartLiveUptimeTimer()
    {
        CancelAndDispose(ref _uptimeCts);
        if (_currentLiveStartedAtUtc is null || !IsCurrentSourceTwitch)
        {
            LiveUptimeText = string.Empty;
            return;
        }

        UpdateLiveUptimeText();
        var cts = new CancellationTokenSource();
        _uptimeCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.Token.IsCancellationRequested && !_disposed)
                {
                    await Task.Delay(30_000, cts.Token).ConfigureAwait(false);
                    Dispatcher.UIThread.Post(UpdateLiveUptimeText);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, cts.Token);
    }

    private void UpdateLiveUptimeText()
    {
        if (_currentLiveStartedAtUtc is not { } started || !IsCurrentSourceTwitch)
        {
            LiveUptimeText = string.Empty;
            return;
        }

        var elapsed = DateTimeOffset.UtcNow - started;
        if (elapsed < TimeSpan.Zero)
        {
            LiveUptimeText = string.Empty;
            return;
        }

        LiveUptimeText = elapsed.TotalHours >= 1
            ? $"LIVE · {(int)elapsed.TotalHours}h {elapsed.Minutes:D2}m"
            : $"LIVE · {Math.Max(1, elapsed.Minutes)}m";
    }

    private void EnqueueYouTubePlayNext(YouTubeSearchItem item)
    {
        _queue.EnqueueNext(QueuedMediaItem.FromYouTube(item));
        ActivityNotice = $"Playing next: {item.Title}";
    }

    private void EnqueueYouTubeLast(YouTubeSearchItem item)
    {
        _queue.EnqueueLast(QueuedMediaItem.FromYouTube(item));
        ActivityNotice = $"Added to queue: {item.Title}";
    }

    private void EnqueueTwitchPlayNext(TwitchLiveStream stream)
    {
        _queue.EnqueueNext(QueuedMediaItem.FromTwitch(stream));
        ActivityNotice = $"Playing next: {stream.UserName}";
    }

    private void EnqueueTwitchLast(TwitchLiveStream stream)
    {
        _queue.EnqueueLast(QueuedMediaItem.FromTwitch(stream));
        ActivityNotice = $"Added to queue: {stream.UserName}";
    }

    private void OnEngineEndReached(object? sender, long? finishedPlaylistItemId)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (_disposed || _isAdvancingQueue)
            {
                return;
            }

            if (_endOfTrackSleepArmed)
            {
                _endOfTrackSleepArmed = false;
                SleepTimerBadge = string.Empty;
                ShowTransientBanner("Sleep timer ended playback.");
                if (SleepTimerKillEngine)
                {
                    _module.Kill();
                }
                return;
            }

            if (_currentYouTubeItem is not null && ReadBoolSetting(DatabaseService.KeyMediaResumeEnabled, defaultValue: true))
            {
                _database.SaveYouTubeWatchPosition(_profileId, _currentYouTubeItem.VideoId, 0, _currentYouTubeItem.Duration?.TotalSeconds ?? 0);
            }

            if (_queue.TryAdvanceNext(userInitiated: false, out var next) && next is not null)
            {
                _isAdvancingQueue = true;
                try
                {
                    await PlayQueuedMediaItemAsync(next);
                }
                finally
                {
                    _isAdvancingQueue = false;
                }
            }
        });
    }

    private void HandleWatchStateChangedFeatures(VideoPlaybackSnapshot snap)
    {
        OnPropertyChanged(nameof(IsAudioOnlyWatchMode));
        OnPropertyChanged(nameof(ShowVideoSurface));
        OnPropertyChanged(nameof(ShowAudioOnlyStage));
        SyncQueueUi();
    }

    private void HandleWatchBufferingChangedFeatures(float percent)
    {
        BufferingPillText = percent < 99.5f && HasMedia && !IsResolvingMedia ? $"Buffering {percent:0}%" : string.Empty;
    }

    private void HandleWatchPositionChangedFeatures(long posMs)
    {
        if (_disposed || !HasMedia)
        {
            return;
        }

        var posSec = posMs / 1000.0;
        var durSec = _engine.DurationMs / 1000.0;

        UpdateCurrentChapterFromPosition(posSec);

        if (!IsLiveStream &&
            _sponsorSegments.Count > 0 &&
            ReadBoolSetting(DatabaseService.KeyWatchSponsorBlockEnabled, defaultValue: false) &&
            SponsorBlockService.TryFindSegmentAt(_sponsorSegments, posSec, _skippedSponsorUuids, out var hit) &&
            hit is not null)
        {
            _skippedSponsorUuids.Add(hit.Uuid);
            _lastSponsorUndoSeconds = hit.StartSeconds;
            SponsorSkipBannerText = $"Skipped {hit.Category}";
            _ = _engine.SeekAsync((long)Math.Round(hit.EndSeconds * 1000.0));
        }

        if (!IsLiveStream &&
            _currentYouTubeItem is not null &&
            ReadBoolSetting(DatabaseService.KeyMediaResumeEnabled, defaultValue: true) &&
            (DateTime.UtcNow - _lastResumeSaveUtc).TotalSeconds >= 10)
        {
            _lastResumeSaveUtc = DateTime.UtcNow;
            _database.SaveYouTubeWatchPosition(_profileId, _currentYouTubeItem.VideoId, posSec, durSec);
        }

        if (!IsLiveStream && durSec > 35 && durSec - posSec <= 22 &&
            ReadBoolSetting(DatabaseService.KeyMediaPreResolveNext, defaultValue: true))
        {
            TriggerPreResolveNext();
        }
    }

    private void TriggerPreResolveNext()
    {
        var next = _queue.PeekNext();
        if (next is null || next.IsLive ||
            string.Equals(_preResolvedNextUrl, next.Url, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(_preResolvingNextUrl, next.Url, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _preResolvingNextUrl = next.Url;
        CancelAndDispose(ref _preResolveCts);
        var cts = new CancellationTokenSource();
        _preResolveCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await _ytDlp.FetchVideoChaptersAndSubtitlesAsync(next.Url, includeSubtitles: false, cts.Token).ConfigureAwait(false);
                _preResolvedNextUrl = next.Url;
            }
            catch
            {
            }
            finally
            {
                _preResolvingNextUrl = null;
            }
        }, cts.Token);
    }

    private async Task LoadVideoChaptersSubtitlesAndSponsorAsync(string url, string? videoId)
    {
        if (_disposed)
        {
            return;
        }

        CancelAndDispose(ref _metaCts);
        var cts = new CancellationTokenSource();
        _metaCts = cts;
        var loadChapters = ReadBoolSetting(DatabaseService.KeyMediaChaptersEnabled, defaultValue: true);
        var autoSubs = ReadBoolSetting(DatabaseService.KeyWatchSubtitlesEnabled, defaultValue: false);
        var useSponsor = ReadBoolSetting(DatabaseService.KeyWatchSponsorBlockEnabled, defaultValue: false);

        try
        {
            var metaTask = _ytDlp.FetchVideoChaptersAndSubtitlesAsync(url, includeSubtitles: true, cts.Token);
            var sponsorTask = useSponsor && !string.IsNullOrWhiteSpace(videoId)
                ? _sponsorBlock.GetSegmentsAsync(videoId, cts.Token)
                : Task.FromResult<IReadOnlyList<SponsorBlockSegment>>([]);

            await Task.WhenAll(metaTask, sponsorTask);
            var (chapters, subs) = await metaTask;
            var segs = await sponsorTask;

            if (_disposed || cts.IsCancellationRequested)
            {
                return;
            }

            Dispatcher.UIThread.Post(async () =>
            {
                if (_disposed || cts.IsCancellationRequested)
                {
                    return;
                }

                if (loadChapters && chapters.Count > 0)
                {
                    CurrentChapters.Clear();
                    foreach (var ch in chapters)
                    {
                        CurrentChapters.Add(new MediaChapterRowViewModel(ch, c => JumpToChapter(c)));
                    }

                    OnPropertyChanged(nameof(HasCurrentChapters));
                    UpdateCurrentChapterFromPosition(_engine.PositionMs / 1000.0);
                }

                AvailableSubtitles.Clear();
                foreach (var sub in subs)
                {
                    AvailableSubtitles.Add(new MediaSubtitleOptionViewModel(sub, SelectSubtitleTrackAsync));
                }

                HasAvailableSubtitles = AvailableSubtitles.Count > 0;
                _sponsorSegments = segs;

                if (autoSubs && subs.Count > 0)
                {
                    var preferred = subs.FirstOrDefault(s => s.LanguageCode.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                        ?? subs[0];
                    await SelectSubtitleTrackAsync(preferred);
                }
            });
        }
        catch
        {
        }
    }

    private void UpdateCurrentChapterFromPosition(double posSeconds)
    {
        if (CurrentChapters.Count == 0)
        {
            CurrentChapterTitle = string.Empty;
            return;
        }

        MediaChapterRowViewModel? active = null;
        foreach (var ch in CurrentChapters)
        {
            if (ch.Chapter.StartSeconds <= posSeconds + 0.5)
            {
                active = ch;
            }
            else
            {
                break;
            }
        }

        CurrentChapterTitle = active?.Title ?? string.Empty;
    }

    private static string FormatSecondsShort(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return "0:00";
        }

        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
    }

    private Task LoadPlaylistsTabAsync()
    {
        ClearPlaylistCards();
        var records = _database.GetMediaPlaylists(_profileId);
        foreach (var rec in records)
        {
            Playlists.Add(new MediaPlaylistCardViewModel(
                rec,
                OpenPlaylistDetail,
                PlayPlaylistCardAsync,
                ShufflePlaylistCardAsync,
                RenamePlaylistCardAsync,
                DeletePlaylistCardAsync));
        }

        if (Playlists.Count == 0)
        {
            YouTubeFeedError = "No playlists yet — click '+ New Playlist' or 'Import YT Playlist' to create one.";
        }
        else if (ShowThumbnails)
        {
            _ = LoadPlaylistCoverThumbnailsAsync(Playlists.ToList());
        }

        return Task.CompletedTask;
    }

    private async Task LoadPlaylistCoverThumbnailsAsync(List<MediaPlaylistCardViewModel> cards)
    {
        var ct = ResetThumbToken();
        foreach (var card in cards)
        {
            if (ct.IsCancellationRequested || _disposed || !ShowThumbnails || string.IsNullOrWhiteSpace(card.CoverUrl))
            {
                continue;
            }

            var bmp = await _youtube.LoadSmallThumbnailAsync(card.CoverUrl, ct);
            if (bmp is not null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || ct.IsCancellationRequested || !ShowThumbnails)
                    {
                        bmp.Dispose();
                        return;
                    }

                    card.SetCover(bmp);
                });
            }
        }
    }

    private void ClearPlaylistCards()
    {
        foreach (var p in Playlists)
        {
            p.Dispose();
        }

        Playlists.Clear();
    }

    private void OpenPlaylistDetail(MediaPlaylistCardViewModel card)
    {
        OpenedPlaylist = card.Record;
        PlaylistFilterQuery = string.Empty;
        ReloadOpenedPlaylistItems();
    }

    private void ReloadOpenedPlaylistItems()
    {
        if (OpenedPlaylist is null)
        {
            _allOpenedPlaylistItems = [];
            OpenedPlaylistItems.Clear();
            return;
        }

        _allOpenedPlaylistItems = _database.GetMediaPlaylistItems(OpenedPlaylist.Id);
        OpenedPlaylist = _database.GetMediaPlaylists(_profileId).FirstOrDefault(p => p.Id == OpenedPlaylist.Id) ?? OpenedPlaylist;
        RefreshFilteredOpenedPlaylistItems();
    }

    private void RefreshFilteredOpenedPlaylistItems()
    {
        OpenedPlaylistItems.Clear();
        var filter = PlaylistFilterQuery.Trim();
        var source = string.IsNullOrWhiteSpace(filter)
            ? _allOpenedPlaylistItems
            : _allOpenedPlaylistItems.Where(x =>
                x.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                x.Channel.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        for (var i = 0; i < source.Count; i++)
        {
            OpenedPlaylistItems.Add(new MediaPlaylistItemRowViewModel(
                source[i],
                i + 1,
                source.Count,
                PlayPlaylistFromRowAsync,
                row => EnqueueYouTubePlayNext(QueuedMediaItem.FromPlaylistItem(row.Record).ToYouTubeSearchItem()),
                row => EnqueueYouTubeLast(QueuedMediaItem.FromPlaylistItem(row.Record).ToYouTubeSearchItem()),
                MovePlaylistItemRow,
                RemovePlaylistItemRow));
        }
    }

    private Task PlayPlaylistFromRowAsync(MediaPlaylistItemRowViewModel row)
    {
        var items = _allOpenedPlaylistItems.Select(QueuedMediaItem.FromPlaylistItem).ToList();
        var idx = _allOpenedPlaylistItems.FindIndex(x => x.Id == row.Record.Id);
        var active = _queue.PlayAll(items, shuffle: false, startIndex: Math.Max(0, idx));
        return active is not null ? PlayQueuedMediaItemAsync(active) : Task.CompletedTask;
    }

    private void MovePlaylistItemRow(MediaPlaylistItemRowViewModel row, int delta)
    {
        if (OpenedPlaylist is null)
        {
            return;
        }

        _database.MoveMediaPlaylistItem(OpenedPlaylist.Id, row.Record.Id, delta);
        ReloadOpenedPlaylistItems();
    }

    private void RemovePlaylistItemRow(MediaPlaylistItemRowViewModel row)
    {
        if (OpenedPlaylist is null)
        {
            return;
        }

        _database.RemoveMediaPlaylistItem(OpenedPlaylist.Id, row.Record.Id);
        ReloadOpenedPlaylistItems();
    }

    [RelayCommand]
    private async Task CloseOpenedPlaylistAsync()
    {
        OpenedPlaylist = null;
        OpenedPlaylistItems.Clear();
        _allOpenedPlaylistItems = [];
        await LoadPlaylistsTabAsync();
    }

    [RelayCommand]
    private void PlayOpenedPlaylist()
    {
        if (_allOpenedPlaylistItems.Count == 0)
        {
            return;
        }

        var active = _queue.PlayAll(_allOpenedPlaylistItems.Select(QueuedMediaItem.FromPlaylistItem), shuffle: false);
        if (active is not null)
        {
            _ = PlayQueuedMediaItemAsync(active);
        }
    }

    [RelayCommand]
    private void ShuffleOpenedPlaylist()
    {
        if (_allOpenedPlaylistItems.Count == 0)
        {
            return;
        }

        var active = _queue.PlayAll(_allOpenedPlaylistItems.Select(QueuedMediaItem.FromPlaylistItem), shuffle: true);
        if (active is not null)
        {
            _ = PlayQueuedMediaItemAsync(active);
        }
    }

    [RelayCommand]
    private void AddOpenedPlaylistToQueue()
    {
        if (_allOpenedPlaylistItems.Count == 0)
        {
            return;
        }

        var queued = _allOpenedPlaylistItems.Select(QueuedMediaItem.FromPlaylistItem).ToList();
        _queue.EnqueueRangeLast(queued);
        ActivityNotice = $"Added {queued.Count} videos to queue.";
    }

    private Task PlayPlaylistCardAsync(MediaPlaylistCardViewModel card)
    {
        var items = _database.GetMediaPlaylistItems(card.Record.Id).Select(QueuedMediaItem.FromPlaylistItem).ToList();
        if (items.Count == 0)
        {
            ActivityNotice = $"Playlist '{card.Name}' is empty.";
            return Task.CompletedTask;
        }

        var first = _queue.PlayAll(items, shuffle: false);
        return first is not null ? PlayQueuedMediaItemAsync(first) : Task.CompletedTask;
    }

    private Task ShufflePlaylistCardAsync(MediaPlaylistCardViewModel card)
    {
        var items = _database.GetMediaPlaylistItems(card.Record.Id).Select(QueuedMediaItem.FromPlaylistItem).ToList();
        if (items.Count == 0)
        {
            ActivityNotice = $"Playlist '{card.Name}' is empty.";
            return Task.CompletedTask;
        }

        var first = _queue.PlayAll(items, shuffle: true);
        return first is not null ? PlayQueuedMediaItemAsync(first) : Task.CompletedTask;
    }

    private Task RenamePlaylistCardAsync(MediaPlaylistCardViewModel card)
    {
        _renamingPlaylistId = card.Record.Id;
        RenamePlaylistInput = card.Name;
        IsPlaylistCreateOpen = false;
        IsPlaylistImportOpen = false;
        IsPlaylistRenameOpen = true;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private async Task ConfirmRenamePlaylistAsync()
    {
        var name = RenamePlaylistInput.Trim();
        if (_renamingPlaylistId <= 0 || string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        _database.RenameMediaPlaylist(_profileId, _renamingPlaylistId, name);
        IsPlaylistRenameOpen = false;
        _renamingPlaylistId = 0;
        RenamePlaylistInput = string.Empty;
        await LoadPlaylistsTabAsync();
    }

    [RelayCommand]
    private void CancelRenamePlaylist()
    {
        IsPlaylistRenameOpen = false;
        _renamingPlaylistId = 0;
        RenamePlaylistInput = string.Empty;
    }

    private async Task DeletePlaylistCardAsync(MediaPlaylistCardViewModel card)
    {
        var ok = await _dialogService.ShowConfirmAsync(
            "Delete Playlist",
            $"Delete '{card.Name}'? This only removes the playlist, not your Saved YouTube videos.",
            "Delete",
            isDanger: true);
        if (!ok || _disposed)
        {
            return;
        }

        _database.DeleteMediaPlaylist(_profileId, card.Record.Id);
        await LoadPlaylistsTabAsync();
    }

    [RelayCommand]
    private void TogglePlaylistCreate()
    {
        IsPlaylistCreateOpen = !IsPlaylistCreateOpen;
        IsPlaylistImportOpen = false;
        IsPlaylistRenameOpen = false;
        if (!IsPlaylistCreateOpen)
        {
            NewPlaylistNameInput = string.Empty;
        }
    }

    [RelayCommand]
    private async Task CreatePlaylistAsync()
    {
        var name = NewPlaylistNameInput.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        _database.CreateMediaPlaylist(_profileId, name);
        NewPlaylistNameInput = string.Empty;
        IsPlaylistCreateOpen = false;
        YouTubeFeedError = string.Empty;
        await LoadPlaylistsTabAsync();
    }

    [RelayCommand]
    private void TogglePlaylistImport()
    {
        IsPlaylistImportOpen = !IsPlaylistImportOpen;
        IsPlaylistCreateOpen = false;
        IsPlaylistRenameOpen = false;
        if (!IsPlaylistImportOpen)
        {
            ImportPlaylistUrlInput = string.Empty;
        }
    }

    [RelayCommand]
    private async Task ImportYouTubePlaylistAsync()
    {
        var raw = ImportPlaylistUrlInput.Trim();
        if (string.IsNullOrWhiteSpace(raw) || _disposed)
        {
            return;
        }

        var normalized = YouTubeAudioService.NormalizeMediaInputUrl(raw);
        var ct = ResetWorkToken();
        IsBusy = true;
        ActivityNotice = "Fetching playlist entries via yt-dlp...";
        try
        {
            var res = await _ytDlp.FetchYouTubePlaylistAsync(normalized, 150, ResolveConfiguredCookieArg(out _), ct);
            if (!res.Success || res.Items.Count == 0)
            {
                await _dialogService.ShowWarningAsync("Playlist Import Failed", "Could not import playlist.", res.ErrorMessage ?? "No items found.");
                return;
            }

            var plName = string.IsNullOrWhiteSpace(res.PlaylistTitle) ? "Imported Playlist" : res.PlaylistTitle!;
            var pl = _database.CreateMediaPlaylist(_profileId, plName, sourcePlaylistUrl: normalized);
            _database.AddMediaPlaylistItems(pl.Id, res.Items.Select(QueuedMediaItem.FromYouTube));
            ImportPlaylistUrlInput = string.Empty;
            IsPlaylistImportOpen = false;
            YouTubeFeedError = string.Empty;
            ActivityNotice = $"Imported '{pl.Name}' ({res.Items.Count} videos).";
            await LoadPlaylistsTabAsync();
        }
        finally
        {
            if (!_disposed)
            {
                IsBusy = false;
            }
        }
    }

    private void OpenAddToPlaylistPicker(YouTubeSearchItem item)
    {
        _pendingPlaylistAddItem = item;
        AddToPlaylistItemTitle = item.Title;
        QuickNewPlaylistName = string.Empty;
        AddToPlaylistChoices.Clear();
        foreach (var pl in _database.GetMediaPlaylists(_profileId))
        {
            AddToPlaylistChoices.Add(new MediaPlaylistPickerRowViewModel(pl, ConfirmAddToPlaylistAsync));
        }

        IsAddToPlaylistPickerOpen = true;
    }

    [RelayCommand]
    private void OpenAddCurrentToPlaylistPicker()
    {
        if (_currentYouTubeItem is not null)
        {
            OpenAddToPlaylistPicker(_currentYouTubeItem);
        }
    }

    private async Task ConfirmAddToPlaylistAsync(MediaPlaylistRecord playlist)
    {
        if (_pendingPlaylistAddItem is null)
        {
            return;
        }

        _database.AddMediaPlaylistItems(playlist.Id, [QueuedMediaItem.FromYouTube(_pendingPlaylistAddItem)]);
        ActivityNotice = $"Added \"{_pendingPlaylistAddItem.Title}\" to '{playlist.Name}'.";
        IsAddToPlaylistPickerOpen = false;
        _pendingPlaylistAddItem = null;
        if (IsPlaylistsTabSelected)
        {
            await LoadPlaylistsTabAsync();
        }
    }

    [RelayCommand]
    private async Task CreateAndAddToPlaylistAsync()
    {
        var name = QuickNewPlaylistName.Trim();
        if (string.IsNullOrWhiteSpace(name) || _pendingPlaylistAddItem is null)
        {
            return;
        }

        var pl = _database.CreateMediaPlaylist(_profileId, name);
        _database.AddMediaPlaylistItems(pl.Id, [QueuedMediaItem.FromYouTube(_pendingPlaylistAddItem)]);
        ActivityNotice = $"Created '{pl.Name}' & added \"{_pendingPlaylistAddItem.Title}\".";
        IsAddToPlaylistPickerOpen = false;
        _pendingPlaylistAddItem = null;
        if (IsPlaylistsTabSelected)
        {
            await LoadPlaylistsTabAsync();
        }
    }

    [RelayCommand]
    private void CancelAddToPlaylist()
    {
        IsAddToPlaylistPickerOpen = false;
        _pendingPlaylistAddItem = null;
    }
}
