using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using REM.Models;
using REM.Services;

namespace REM.ViewModels;

public sealed partial class AudioStreamerViewModel
{
    private LrclibService _lrclib = null!;
    private MediaQueueController _queue = null!;
    private Action<MediaHandoffPayload>? _onSwitchToVideo;

    private CancellationTokenSource? _metaCts;
    private CancellationTokenSource? _preResolveCts;
    private CancellationTokenSource? _lyricsCts;
    private CancellationTokenSource? _sleepCts;
    private (string Url, ExtractedAudioTrack Track)? _preResolvedNext;
    private string? _preResolvingUrl;
    private DateTime _lastResumeSaveUtc = DateTime.MinValue;
    private string? _lastLyricsKey;
    private bool _suppressEqSave;
    private bool _suppressSpeedSave;
    private bool _endOfTrackSleepArmed;
    private bool _isAdvancingQueue;
    private YouTubeSearchItem? _pendingPlaylistAddItem;
    private List<MediaPlaylistItemRecord> _allOpenedPlaylistItems = [];

    public IReadOnlyList<AudioSpeedOption> SpeedOptions => AudioSpeedOption.Defaults;
    public IReadOnlyList<AudioEqualizerPreset> EqPresets => AudioEqualizerPreset.AllPresets;
    public IReadOnlyList<SleepTimerRowViewModel> SleepTimerRows { get; private set; } = [];
    public IReadOnlyList<SkeletonCardPlaceholder> SkeletonCards => SkeletonCardPlaceholder.Eight;

    public ObservableCollection<QueuedMediaRowViewModel> QueueItems { get; } = [];
    public ObservableCollection<MediaPlaylistCardViewModel> Playlists { get; } = [];
    public ObservableCollection<MediaPlaylistItemRowViewModel> OpenedPlaylistItems { get; } = [];
    public ObservableCollection<MediaChapterRowViewModel> CurrentChapters { get; } = [];
    public ObservableCollection<MediaLyricsLineRowViewModel> LyricsLines { get; } = [];
    public ObservableCollection<MediaPlaylistPickerRowViewModel> AddToPlaylistChoices { get; } = [];

    [ObservableProperty]
    private bool _isFeedLoading;

    [ObservableProperty]
    private bool _isResolvingTrack;

    [ObservableProperty]
    private string _loadingStageText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBufferingText))]
    private string _bufferingText = string.Empty;

    public bool HasBufferingText => !string.IsNullOrEmpty(BufferingText);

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

    private long _renamingPlaylistId;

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
    [NotifyPropertyChangedFor(nameof(IsQueueDrawerOpen))]
    [NotifyPropertyChangedFor(nameof(IsLyricsDrawerOpen))]
    private bool _isSideDrawerOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQueueTabActive))]
    [NotifyPropertyChangedFor(nameof(IsLyricsTabActive))]
    [NotifyPropertyChangedFor(nameof(IsQueueDrawerOpen))]
    [NotifyPropertyChangedFor(nameof(IsLyricsDrawerOpen))]
    private string _activeSideDrawerTab = "Queue";

    public bool IsQueueTabActive => ActiveSideDrawerTab == "Queue";
    public bool IsLyricsTabActive => ActiveSideDrawerTab == "Lyrics";
    public bool IsQueueDrawerOpen => IsSideDrawerOpen && IsQueueTabActive;
    public bool IsLyricsDrawerOpen => IsSideDrawerOpen && IsLyricsTabActive;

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
    private AudioSpeedOption? _selectedSpeedOption;

    partial void OnSelectedSpeedOptionChanged(AudioSpeedOption? value)
    {
        if (_suppressSpeedSave || value is null || _disposed)
        {
            return;
        }

        _engine.SetPlaybackSpeed(value.Rate);
        _database.SaveSetting(DatabaseService.KeyAudioSpeed, value.Rate.ToString(CultureInfo.InvariantCulture));
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EqButtonLabel))]
    private bool _isEqEnabled;

    partial void OnIsEqEnabledChanged(bool value)
    {
        if (_suppressEqSave || _disposed)
        {
            return;
        }

        var key = SelectedEqPreset?.Key ?? "flat";
        _engine.ApplyEqualizer(value, key);
        _database.SaveSetting(DatabaseService.KeyAudioEqEnabled, value ? "1" : "0");
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EqButtonLabel))]
    private AudioEqualizerPreset? _selectedEqPreset;

    partial void OnSelectedEqPresetChanged(AudioEqualizerPreset? value)
    {
        if (_suppressEqSave || value is null || _disposed)
        {
            return;
        }

        var enabled = !string.Equals(value.Key, "off", StringComparison.OrdinalIgnoreCase);
        _suppressEqSave = true;
        IsEqEnabled = enabled;
        _suppressEqSave = false;

        _engine.ApplyEqualizer(enabled, value.Key);
        _database.SaveSetting(DatabaseService.KeyAudioEqEnabled, enabled ? "1" : "0");
        _database.SaveSetting(DatabaseService.KeyAudioEqPreset, value.Key);
    }

    public string EqButtonLabel => IsEqEnabled && SelectedEqPreset is { Key: not "off" }
        ? $"EQ · {SelectedEqPreset.Label}"
        : "EQ";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCurrentChapters))]
    private string _currentChapterTitle = string.Empty;

    public bool HasCurrentChapters => CurrentChapters.Count > 0;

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

    [ObservableProperty]
    private string _lyricsStatusText = "Open Lyrics tab while playing a track.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlainLyrics))]
    private string _plainLyricsText = string.Empty;

    public bool HasPlainLyrics => !string.IsNullOrWhiteSpace(PlainLyricsText);

    private void InitializeAudioFeatures(
        LrclibService lrclib,
        MediaQueueController queue,
        Action<MediaHandoffPayload>? onSwitchToVideo)
    {
        _lrclib = lrclib;
        _queue = queue;
        _onSwitchToVideo = onSwitchToVideo;
        SleepTimerRows = SleepTimerOption.Defaults.Select(opt => new SleepTimerRowViewModel(opt, SetSleepTimer)).ToList();

        _engine.BufferingChanged += OnEngineBufferingChanged;
        _engine.EndReached += OnEngineEndReached;
        _queue.QueueChanged += OnQueueChanged;

        _suppressSpeedSave = true;
        var savedRate = _engine.PlaybackSpeed;
        SelectedSpeedOption = SpeedOptions.FirstOrDefault(o => Math.Abs(o.Rate - savedRate) < 0.05f)
            ?? SpeedOptions[1];
        _suppressSpeedSave = false;

        _suppressEqSave = true;
        IsEqEnabled = _engine.IsEqualizerEnabled;
        var presetKey = string.IsNullOrWhiteSpace(_engine.EqualizerPresetKey)
            ? (_database.GetSetting(DatabaseService.KeyAudioEqPreset) ?? "flat")
            : _engine.EqualizerPresetKey;
        SelectedEqPreset = AudioEqualizerPreset.FindByKey(IsEqEnabled ? presetKey : "off");
        _suppressEqSave = false;

        SyncQueueUi();
    }

    private void DisposeAudioFeatures()
    {
        _engine.BufferingChanged -= OnEngineBufferingChanged;
        _engine.EndReached -= OnEngineEndReached;
        _queue.QueueChanged -= OnQueueChanged;

        CancelAndDispose(ref _metaCts);
        CancelAndDispose(ref _preResolveCts);
        CancelAndDispose(ref _lyricsCts);
        CancelAndDispose(ref _sleepCts);

        ClearPlaylistCards();
        OpenedPlaylistItems.Clear();
        QueueItems.Clear();
        LyricsLines.Clear();
        CurrentChapters.Clear();
        _onSwitchToVideo = null;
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

        var item = _queue.CurrentItem ?? new QueuedMediaItem(
            Guid.NewGuid().ToString("N"),
            payload.VideoId ?? payload.Url,
            payload.Title,
            payload.Channel,
            payload.Url,
            payload.ThumbnailUrl,
            null,
            payload.IsLive,
            payload.SourceType);

        var ct = ResetWorkToken();
        IsBusy = true;
        try
        {
            await PlayQueuedItemCoreAsync(
                item,
                startSeconds: payload.PositionSeconds > 2 ? payload.PositionSeconds : null,
                ct);
        }
        finally
        {
            if (!_disposed)
            {
                IsBusy = false;
            }
        }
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
        HasPreviousTrack = _queue.HasPrevious || (!IsLiveTrack && SeekMaxSeconds > 4);
    }

    private async Task JumpToQueueIndexAsync(int index)
    {
        if (_disposed || _queue.JumpToIndex(index) is not { } target)
        {
            return;
        }

        var ct = ResetWorkToken();
        IsBusy = true;
        try
        {
            await PlayQueuedItemCoreAsync(target, startSeconds: null, ct);
        }
        finally
        {
            if (!_disposed)
            {
                IsBusy = false;
            }
        }
    }

    private void MoveQueueItemByDelta(int index, int delta) =>
        _queue.MoveItem(index, index + delta);

    private void RemoveQueueIndex(int index) =>
        _queue.RemoveAt(index);

    [RelayCommand]
    private void CancelTrackLoad()
    {
        CancelAndDispose(ref _workCts);
        IsResolvingTrack = false;
        LoadingStageText = string.Empty;
        ActivityNotice = "Cancelled loading.";
    }

    [RelayCommand]
    private void ToggleSideDrawerTab(string? tab)
    {
        var requested = string.Equals(tab, "Lyrics", StringComparison.OrdinalIgnoreCase) ? "Lyrics" : "Queue";
        if (IsSideDrawerOpen && string.Equals(ActiveSideDrawerTab, requested, StringComparison.Ordinal))
        {
            IsSideDrawerOpen = false;
            if (requested == "Lyrics")
            {
                ClearLyricsState();
            }
            return;
        }

        ActiveSideDrawerTab = requested;
        IsSideDrawerOpen = true;
        if (requested == "Lyrics")
        {
            _ = LoadLyricsForCurrentTrackAsync();
        }
        else
        {
            ClearLyricsState();
        }
    }

    [RelayCommand]
    public async Task PlayNextAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (!_queue.TryAdvanceNext(userInitiated: true, out var next) || next is null)
        {
            ActivityNotice = "End of queue.";
            return;
        }

        var ct = ResetWorkToken();
        IsBusy = true;
        try
        {
            await PlayQueuedItemCoreAsync(next, startSeconds: null, ct);
        }
        finally
        {
            if (!_disposed)
            {
                IsBusy = false;
            }
        }
    }

    [RelayCommand]
    public async Task PlayPreviousAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (!IsLiveTrack && _engine.CurrentSeconds > 4)
        {
            _engine.SeekSeconds(0);
            PositionDisplay = "0:00";
            return;
        }

        if (_queue.TryStepPrevious(out var prev) && prev is not null)
        {
            var ct = ResetWorkToken();
            IsBusy = true;
            try
            {
                await PlayQueuedItemCoreAsync(prev, startSeconds: null, ct);
            }
            finally
            {
                if (!_disposed)
                {
                    IsBusy = false;
                }
            }
        }
        else if (!IsLiveTrack && _engine.DurationSeconds > 0)
        {
            _engine.SeekSeconds(0);
        }
    }

    [RelayCommand]
    private void ToggleShuffle()
    {
        var shuffled = _queue.ToggleShuffle();
        ActivityNotice = shuffled ? "Queue shuffle enabled." : "Queue shuffle disabled.";
    }

    [RelayCommand]
    private void CycleRepeatMode()
    {
        var mode = _queue.CycleRepeatMode();
        ActivityNotice = $"Repeat: {mode}.";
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

        var defaultName = items.Count == 1 ? items[0].Title : $"Queue Mix ({items.Count})";
        var pl = _database.CreateMediaPlaylist(_profileId, defaultName);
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

        var queued = SearchResults.Select(r => QueuedMediaItem.FromYouTube(r.Item)).ToList();
        var first = _queue.PlayAll(queued, shuffle: false);
        if (first is not null)
        {
            _ = PlayQueuedDirectAsync(first);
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
        ActivityNotice = $"Saved playlist '{pl.Name}' ({SearchResults.Count} tracks).";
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
            _ = PlayQueuedDirectAsync(first);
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
            _ = PlayQueuedDirectAsync(first);
        }
    }

    [RelayCommand]
    private void SwitchToVideo()
    {
        if (_disposed || !HasCurrentTrack || _onSwitchToVideo is null)
        {
            return;
        }

        var url = _currentMediaUrl ?? _queue.CurrentItem?.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var (snapItems, snapIdx, snapShuffled, snapRepeat) = _queue.ExportSnapshot();
        var payload = new MediaHandoffPayload(
            url,
            CurrentTrackTitle,
            CurrentTrackChannel,
            _currentYouTubeItem?.VideoId,
            _currentYouTubeItem?.EffectiveThumbnailUrl,
            IsLiveTrack ? 0 : _engine.CurrentSeconds,
            IsLiveTrack,
            IsLiveTrack && CurrentSourceLabel.Contains("Twitch", StringComparison.OrdinalIgnoreCase) ? "Twitch" : "YouTube",
            snapItems,
            snapIdx,
            snapShuffled,
            snapRepeat);

        _onSwitchToVideo(payload);
    }

    [RelayCommand]
    private void JumpToChapter(MediaChapter? chapter)
    {
        if (chapter is null || IsLiveTrack)
        {
            return;
        }

        _engine.SeekSeconds(chapter.StartSeconds);
        PositionDisplay = FormatSeconds(chapter.StartSeconds);
        UpdateCurrentChapterFromPosition(chapter.StartSeconds);
    }

    [RelayCommand]
    private void StartOverCurrent()
    {
        ResumeBannerText = string.Empty;
        if (!IsLiveTrack)
        {
            _engine.SeekSeconds(0);
            PositionDisplay = "0:00";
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
            SleepTimerBadge = "Sleep: End of track";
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

                    var minsLeft = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));
                    var label = left.TotalSeconds <= 60 ? $"Sleep: {Math.Max(1, (int)left.TotalSeconds)}s" : $"Sleep: {minsLeft}m";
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
        // fade volume down over 5s so falling asleep to music doesn't slam into dead silence
        var originalVol = _engine.Volume;
        for (var step = 4; step >= 1; step--)
        {
            if (ct.IsCancellationRequested || _disposed)
            {
                return;
            }

            _engine.Volume = Math.Max(0, (originalVol * step) / 5);
            await Task.Delay(1000, ct).ConfigureAwait(false);
        }

        await _engine.PauseIfPlayingAsync().ConfigureAwait(false);
        _engine.Volume = originalVol;

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            SleepTimerBadge = string.Empty;
            _endOfTrackSleepArmed = false;
            ActivityNotice = SleepTimerKillEngine ? "Sleep timer stopped LibVLC." : "Sleep timer paused playback.";
            if (SleepTimerKillEngine)
            {
                _module.Kill();
            }
        });
    }

    private async Task PlayQueuedDirectAsync(QueuedMediaItem item)
    {
        var ct = ResetWorkToken();
        IsBusy = true;
        try
        {
            await PlayQueuedItemCoreAsync(item, startSeconds: null, ct);
        }
        finally
        {
            if (!_disposed)
            {
                IsBusy = false;
            }
        }
    }

    private async Task PlayQueuedItemCoreAsync(QueuedMediaItem item, double? startSeconds, CancellationToken ct)
    {
        CancelAndDispose(ref _metaCts);
        ResumeBannerText = string.Empty;
        CurrentChapters.Clear();
        CurrentChapterTitle = string.Empty;
        OnPropertyChanged(nameof(HasCurrentChapters));

        IsResolvingTrack = true;
        LoadingStageText = $"Resolving stream for \"{item.Title}\"...";
        try
        {
            if (string.Equals(item.SourceType, "Twitch", StringComparison.OrdinalIgnoreCase))
            {
                await ExtractAndPlayTwitchUrlAsync(item.Url, item.Title, item.Channel, null, ct);
                return;
            }

            ExtractedAudioTrack track;
            if (_preResolvedNext is { } pre && string.Equals(pre.Url, item.Url, StringComparison.OrdinalIgnoreCase))
            {
                track = pre.Track;
                _preResolvedNext = null;
            }
            else if (File.Exists(item.Url))
            {
                track = new ExtractedAudioTrack(item.Title, item.Channel, new Uri(item.Url).AbsoluteUri, false, item.Duration, "Local Audio");
            }
            else
            {
                var allowFallback = ReadBoolSetting(DatabaseService.KeyAudioYtDlpFallback, defaultValue: true);
                var cookieArg = ResolveConfiguredCookieArg(out _);
                var qualityPreset = _database.GetSetting(DatabaseService.KeyAudioQualityPreset) ?? "max";
                track = await _youtube.ExtractAudioOnlyAsync(
                    item.Url,
                    allowFallback,
                    ct,
                    cookieArg,
                    knownTitle: item.Title,
                    knownChannel: item.Channel,
                    knownDuration: item.Duration,
                    qualityPreset: qualityPreset);
            }

            LoadingStageText = $"Starting LibVLC audio: \"{track.Title}\"...";

            var effectiveStart = startSeconds ?? 0;
            var videoId = string.IsNullOrWhiteSpace(item.VideoId)
                ? (YouTubeAudioService.TryExtractYouTubeVideoId(item.Url) ?? item.Url)
                : item.VideoId;

            if (!startSeconds.HasValue &&
                !track.IsLive &&
                ReadBoolSetting(DatabaseService.KeyMediaResumeEnabled, defaultValue: true))
            {
                var positions = _database.GetYouTubeWatchPositions(_profileId);
                if (positions.TryGetValue(videoId, out var saved))
                {
                    var totalDur = saved.DurationSeconds > 0 ? saved.DurationSeconds : (track.Duration?.TotalSeconds ?? 0);
                    if (totalDur >= 120 && saved.PositionSeconds >= 15 && saved.PositionSeconds < totalDur - 15)
                    {
                        effectiveStart = saved.PositionSeconds;
                        ResumeBannerText = $"Resumed at {FormatSeconds(effectiveStart)}";
                    }
                }
            }

            await _engine.PlayAsync(track, ct, startSeconds: effectiveStart);
            var playedItem = new YouTubeSearchItem(
                videoId,
                string.IsNullOrWhiteSpace(track.Title) ? item.Title : track.Title,
                string.IsNullOrWhiteSpace(track.Channel) ? item.Channel : track.Channel,
                track.Duration ?? item.Duration,
                item.Url,
                item.ThumbnailUrl);
            RecordPlayedYouTube(playedItem);
            ActivityNotice = string.Empty;
            _actionLog.Log("Audio", $"Playing audio: {track.Title}");

            _ = LoadTrackChaptersAsync(item.Url);
            if (IsLyricsDrawerOpen)
            {
                _ = LoadLyricsForCurrentTrackAsync();
            }
        }
        catch (OperationCanceledException)
        {
            ActivityNotice = string.Empty;
        }
        catch (Exception ex)
        {
            ActivityNotice = string.Empty;
            if (!_disposed)
            {
                _actionLog.Log("Error", $"Audio playback failed: {ex.Message}");
                await _dialogService.ShowErrorAsync("Audio Playback Error", $"Failed to play \"{item.Title}\".", ex.Message);
            }
        }
        finally
        {
            if (!_disposed)
            {
                IsResolvingTrack = false;
                LoadingStageText = string.Empty;
            }
        }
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

    private void OnEngineBufferingChanged(object? sender, float percent)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            BufferingText = percent < 99.5f && HasCurrentTrack ? $"Buffering {percent:0}%" : string.Empty;
        });
    }

    private void OnEngineEndReached(object? sender, ExtractedAudioTrack? finishedTrack)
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
                ActivityNotice = "Sleep timer ended playback.";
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
                    var ct = ResetWorkToken();
                    await PlayQueuedItemCoreAsync(next, startSeconds: null, ct);
                }
                finally
                {
                    _isAdvancingQueue = false;
                }
            }
        });
    }

    private void HandleAudioStateChangedFeatures() => SyncQueueUi();

    private void HandleAudioPositionChangedFeatures()
    {
        if (_disposed || !HasCurrentTrack)
        {
            return;
        }

        var pos = _engine.CurrentSeconds;
        var dur = _engine.DurationSeconds;

        UpdateCurrentChapterFromPosition(pos);
        if (IsLyricsDrawerOpen)
        {
            UpdateActiveLyricsLine(pos);
        }

        if (!IsLiveTrack && _currentYouTubeItem is not null &&
            ReadBoolSetting(DatabaseService.KeyMediaResumeEnabled, defaultValue: true) &&
            (DateTime.UtcNow - _lastResumeSaveUtc).TotalSeconds >= 10)
        {
            _lastResumeSaveUtc = DateTime.UtcNow;
            _database.SaveYouTubeWatchPosition(_profileId, _currentYouTubeItem.VideoId, pos, dur);
        }

        if (!IsLiveTrack && dur > 35 && dur - pos <= 22 &&
            ReadBoolSetting(DatabaseService.KeyMediaPreResolveNext, defaultValue: true))
        {
            TriggerPreResolveNext();
        }
    }

    private void TriggerPreResolveNext()
    {
        var next = _queue.PeekNext();
        if (next is null || next.IsLive ||
            string.Equals(_preResolvedNext?.Url, next.Url, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(_preResolvingUrl, next.Url, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _preResolvingUrl = next.Url;
        CancelAndDispose(ref _preResolveCts);
        var cts = new CancellationTokenSource();
        _preResolveCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                var allowFallback = ReadBoolSetting(DatabaseService.KeyAudioYtDlpFallback, defaultValue: true);
                var cookieArg = ResolveConfiguredCookieArg(out _);
                var qualityPreset = _database.GetSetting(DatabaseService.KeyAudioQualityPreset) ?? "max";
                var track = await _youtube.ExtractAudioOnlyAsync(
                    next.Url,
                    allowFallback,
                    cts.Token,
                    cookieArg,
                    knownTitle: next.Title,
                    knownChannel: next.Channel,
                    knownDuration: next.Duration,
                    qualityPreset: qualityPreset).ConfigureAwait(false);
                _preResolvedNext = (next.Url, track);
            }
            catch
            {
            }
            finally
            {
                _preResolvingUrl = null;
            }
        }, cts.Token);
    }

    private async Task LoadTrackChaptersAsync(string url)
    {
        if (_disposed || !ReadBoolSetting(DatabaseService.KeyMediaChaptersEnabled, defaultValue: true) ||
            !YouTubeAudioService.IsYouTubeUrl(url))
        {
            return;
        }

        CancelAndDispose(ref _metaCts);
        var cts = new CancellationTokenSource();
        _metaCts = cts;
        try
        {
            var (chapters, _) = await _ytDlp.FetchVideoChaptersAndSubtitlesAsync(url, includeSubtitles: false, cts.Token);
            if (_disposed || cts.IsCancellationRequested || chapters.Count == 0)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || cts.IsCancellationRequested)
                {
                    return;
                }

                CurrentChapters.Clear();
                foreach (var ch in chapters)
                {
                    CurrentChapters.Add(new MediaChapterRowViewModel(ch, c => JumpToChapter(c)));
                }

                OnPropertyChanged(nameof(HasCurrentChapters));
                UpdateCurrentChapterFromPosition(_engine.CurrentSeconds);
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

    private async Task LoadLyricsForCurrentTrackAsync()
    {
        if (_disposed || !HasCurrentTrack)
        {
            ClearLyricsState();
            LyricsStatusText = "Play a song to search lyrics on LRCLIB.";
            return;
        }

        var (artist, title) = ParseArtistAndTitle(CurrentTrackTitle, CurrentTrackChannel);
        var durSec = (int)Math.Round(SeekMaxSeconds);
        var key = $"{artist}|{title}|{durSec}";
        if (string.Equals(_lastLyricsKey, key, StringComparison.Ordinal) &&
            (LyricsLines.Count > 0 || !string.IsNullOrWhiteSpace(PlainLyricsText)))
        {
            return;
        }

        _lastLyricsKey = key;
        CancelAndDispose(ref _lyricsCts);
        var cts = new CancellationTokenSource();
        _lyricsCts = cts;
        LyricsLines.Clear();
        PlainLyricsText = string.Empty;
        LyricsStatusText = $"Searching lyrics for \"{title}\"...";

        try
        {
            var result = await _lrclib.GetLyricsAsync(artist, title, durSec, cts.Token);
            if (_disposed || cts.IsCancellationRequested)
            {
                return;
            }

            if (result is null)
            {
                LyricsStatusText = $"No lyrics found on LRCLIB for \"{title}\".";
                return;
            }

            if (result.IsSynced && result.SyncedLines.Count > 0)
            {
                foreach (var line in result.SyncedLines)
                {
                    LyricsLines.Add(new MediaLyricsLineRowViewModel(line.Timestamp.TotalSeconds, line.Text, s =>
                    {
                        if (!IsLiveTrack)
                        {
                            _engine.SeekSeconds(s);
                        }
                    }));
                }

                LyricsStatusText = $"{result.MatchedArtist ?? artist} — {result.MatchedTitle ?? title}";
                UpdateActiveLyricsLine(_engine.CurrentSeconds);
            }
            else if (!string.IsNullOrWhiteSpace(result.PlainLyrics))
            {
                PlainLyricsText = result.PlainLyrics;
                LyricsStatusText = $"{result.MatchedArtist ?? artist} — {result.MatchedTitle ?? title} (Plain)";
            }
            else
            {
                LyricsStatusText = "Instrumental / no lyrics text available.";
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LyricsStatusText = $"Lyrics error: {ex.Message}";
        }
    }

    private void ClearLyricsState()
    {
        CancelAndDispose(ref _lyricsCts);
        LyricsLines.Clear();
        PlainLyricsText = string.Empty;
        _lastLyricsKey = null;
    }

    private void UpdateActiveLyricsLine(double posSeconds)
    {
        if (LyricsLines.Count == 0)
        {
            return;
        }

        var activeIdx = -1;
        for (var i = 0; i < LyricsLines.Count; i++)
        {
            if (LyricsLines[i].TimestampSeconds <= posSeconds + 0.35)
            {
                activeIdx = i;
            }
            else
            {
                break;
            }
        }

        for (var i = 0; i < LyricsLines.Count; i++)
        {
            var shouldBeActive = i == activeIdx;
            if (LyricsLines[i].IsActive != shouldBeActive)
            {
                LyricsLines[i].IsActive = shouldBeActive;
            }
        }
    }

    private static (string Artist, string Title) ParseArtistAndTitle(string rawTitle, string rawChannel)
    {
        var dashIdx = rawTitle.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 1 && dashIdx < rawTitle.Length - 4)
        {
            var left = rawTitle[..dashIdx].Trim();
            var right = rawTitle[(dashIdx + 3)..].Trim();
            return (LrclibService.SanitizePrimaryArtist(left), LrclibService.SanitizeTrackTitle(right));
        }

        var cleanChannel = rawChannel.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase)
            ? rawChannel[..^8].Trim()
            : rawChannel;
        return (LrclibService.SanitizePrimaryArtist(cleanChannel), LrclibService.SanitizeTrackTitle(rawTitle));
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
        else if (ShowYouTubeThumbnails)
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
            if (ct.IsCancellationRequested || _disposed || string.IsNullOrWhiteSpace(card.CoverUrl))
            {
                continue;
            }

            var bmp = await _youtube.LoadSmallThumbnailAsync(card.CoverUrl, ct);
            if (bmp is not null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || ct.IsCancellationRequested)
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

    private async Task PlayPlaylistFromRowAsync(MediaPlaylistItemRowViewModel row)
    {
        var items = _allOpenedPlaylistItems.Select(QueuedMediaItem.FromPlaylistItem).ToList();
        var idx = _allOpenedPlaylistItems.FindIndex(x => x.Id == row.Record.Id);
        var active = _queue.PlayAll(items, shuffle: false, startIndex: Math.Max(0, idx));
        if (active is not null)
        {
            await PlayQueuedDirectAsync(active);
        }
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
            _ = PlayQueuedDirectAsync(active);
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
            _ = PlayQueuedDirectAsync(active);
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
        ActivityNotice = $"Added {queued.Count} tracks to queue.";
    }

    private async Task PlayPlaylistCardAsync(MediaPlaylistCardViewModel card)
    {
        var items = _database.GetMediaPlaylistItems(card.Record.Id).Select(QueuedMediaItem.FromPlaylistItem).ToList();
        if (items.Count == 0)
        {
            ActivityNotice = $"Playlist '{card.Name}' is empty.";
            return;
        }

        var first = _queue.PlayAll(items, shuffle: false);
        if (first is not null)
        {
            await PlayQueuedDirectAsync(first);
        }
    }

    private async Task ShufflePlaylistCardAsync(MediaPlaylistCardViewModel card)
    {
        var items = _database.GetMediaPlaylistItems(card.Record.Id).Select(QueuedMediaItem.FromPlaylistItem).ToList();
        if (items.Count == 0)
        {
            ActivityNotice = $"Playlist '{card.Name}' is empty.";
            return;
        }

        var first = _queue.PlayAll(items, shuffle: true);
        if (first is not null)
        {
            await PlayQueuedDirectAsync(first);
        }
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
            $"Delete '{card.Name}'? This only removes the playlist entry, not YouTube Saved videos.",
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
            ActivityNotice = $"Imported '{pl.Name}' ({res.Items.Count} tracks).";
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

    private async Task ConfirmAddToPlaylistAsync(MediaPlaylistRecord? playlist)
    {
        if (playlist is null || _pendingPlaylistAddItem is null)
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
