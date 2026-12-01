using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using REM.Models;
using REM.Services;
using REM.ViewModels;
using REM.Views;

namespace REM.Modules;

public sealed class StreamWatcherModule : IAppModule, IHeaderConfigurableModule, ICloseableModule, IFullscreenModule
{
    private readonly DatabaseService _database;
    private readonly ActionLogService _actionLog;
    private readonly DialogService _dialogService;
    private readonly YtDlpService _ytDlp;
    private readonly YouTubeAudioService _youtube;
    private readonly TwitchHelixService _twitch;
    private readonly IDownloadDispatcher _downloadDispatcher;
    private readonly VideoPlayerService _engine;
    private readonly TwitchChatService _chatService;
    private readonly TwitchEmoteCacheService _emoteCache;
    private readonly SponsorBlockService _sponsorBlock;
    private readonly MediaQueueController _queue = new();

    private Control? _activeView;
    private StreamWatcherViewModel? _activeViewModel;
    private MediaHandoffPayload? _pendingHandoff;
    private Action<bool>? _onFullscreenChanged;
    private ModuleState _state = ModuleState.Stopped;
    private long _activeProfileId;
    private bool _disposed;

    public StreamWatcherModule(
        DatabaseService database,
        ActionLogService actionLog,
        DialogService dialogService,
        YtDlpService ytDlp,
        YouTubeAudioService youtube,
        TwitchHelixService twitch,
        VideoMediaResolverService videoResolver,
        SponsorBlockService sponsorBlock,
        IDownloadDispatcher downloadDispatcher)
    {
        _database = database;
        _actionLog = actionLog;
        _dialogService = dialogService;
        _ytDlp = ytDlp;
        _youtube = youtube;
        _twitch = twitch;
        _sponsorBlock = sponsorBlock;
        _downloadDispatcher = downloadDispatcher;

        _engine = new VideoPlayerService(
            database,
            videoResolver,
            actionLog,
            bandwidthProviderKey: "libvlc-stream-watch",
            volumeSettingKey: DatabaseService.KeyWatchVolume,
            qualitySettingKey: DatabaseService.KeyWatchQuality);

        _chatService = new TwitchChatService(actionLog);
        _emoteCache = new TwitchEmoteCacheService(actionLog);

        _engine.PlaybackStateChanged += OnEnginePlaybackStateChanged;
        _engine.EndReached += OnEngineEndReached;
        StatusSummary = "Stopped · Video & Chat unloaded";
    }

    public string Id => "stream-watcher";
    public string Name => "Stream Watcher (YT/Twitch)";
    public string Description => "Watch YouTube & Twitch via LibVLC with quality control and toggleable 7TV chat";
    public string IconGlyph => "W";
    public Geometry IconGeometry => IconCatalog.StreamWatch;
    public string AccentHex => "#FF3B5C";

    public ModuleState State => _state;
    public bool HasActiveView => _activeView is not null;
    public string StatusSummary { get; private set; }
    public VideoPlayerService Engine => _engine;
    internal MediaQueueController Queue => _queue;
    public Action<string>? OpenModuleSettingsRequested { get; set; }
    // same deal as AudioStreamerModule: detach/kill video VLC before handing the queue off
    public Action<MediaHandoffPayload>? SwitchToAudioStreamerRequested { get; set; }
    public Action<string>? SendToWatchPartyRequested { get; set; }

    public Task AcceptHandoffAsync(MediaHandoffPayload payload)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        if (_activeViewModel is not null)
        {
            _pendingHandoff = null;
            return _activeViewModel.AcceptHandoffAsync(payload);
        }

        _pendingHandoff = payload;
        return Task.CompletedTask;
    }

    public async Task PlayNextFromQueueAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (_activeViewModel is { } vm)
        {
            await Dispatcher.UIThread.InvokeAsync(() => vm.PlayNextCommand.ExecuteAsync(null));
            return;
        }

        if (_queue.TryAdvanceNext(userInitiated: true, out var next) && next is not null)
        {
            await PlayQueuedHeadlessAsync(next).ConfigureAwait(false);
        }
    }

    public async Task PlayPreviousFromQueueAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (_activeViewModel is { } vm)
        {
            await Dispatcher.UIThread.InvokeAsync(() => vm.PlayPreviousCommand.ExecuteAsync(null));
            return;
        }

        if (_engine.DurationMs > 0 && _engine.PositionMs > 4_000)
        {
            await _engine.SeekAsync(0).ConfigureAwait(false);
            return;
        }

        if (_queue.TryStepPrevious(out var prev) && prev is not null)
        {
            await PlayQueuedHeadlessAsync(prev).ConfigureAwait(false);
        }
        else if (_engine.DurationMs > 0)
        {
            await _engine.SeekAsync(0).ConfigureAwait(false);
        }
    }

    public event EventHandler<ModuleState>? StateChanged;
    public event EventHandler? StatusSummaryChanged;

    public void SetActiveProfile(long profileId)
    {
        _activeProfileId = profileId;
        _activeViewModel?.SetProfile(profileId);
    }

    public void RefreshSettings()
    {
        _activeViewModel?.RefreshFromSettings();
    }

    public Control OpenUI()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_activeView is null || _activeViewModel is null)
        {
            _activeViewModel = new StreamWatcherViewModel(
                this,
                _activeProfileId,
                _database,
                _actionLog,
                _dialogService,
                _ytDlp,
                _youtube,
                _twitch,
                _engine,
                _chatService,
                _emoteCache,
                _sponsorBlock,
                _queue,
                _downloadDispatcher,
                () => OpenModuleSettingsRequested?.Invoke(Id),
                payload => SwitchToAudioStreamerRequested?.Invoke(payload),
                url => SendToWatchPartyRequested?.Invoke(url));

            _activeViewModel.IsHeaderVisible = _database.LoadSettings().ShowAppHeaderBar;
            _activeViewModel.FullscreenChanged += OnViewModelFullscreenChanged;

            _activeView = new StreamWatcherView
            {
                DataContext = _activeViewModel
            };

            if (_pendingHandoff is { } handoff)
            {
                _pendingHandoff = null;
                _ = _activeViewModel.AcceptHandoffAsync(handoff);
            }
        }

        SetState(ModuleState.RunningUI);
        UpdateStatusSummary();
        return _activeView;
    }

    public void RunHeadless() => RunHeadless(VideoHeadlessMode.KeepVideoStream);

    public void RunHeadless(VideoHeadlessMode mode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        DisposeViewAndReleaseChat();
        _ = _engine.DetachVideoSurfaceAsync(mode);
        if (_engine.IsPaused)
        {
            _ = _engine.ResumeAsync();
        }

        SetState(ModuleState.RunningHeadless);
        UpdateStatusSummary();
        MemoryTrimService.ScheduleTrim();
    }

    public async Task<bool> PromptAndRunHeadlessAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(_engine.CurrentSourceUrl))
        {
            RunHeadless(VideoHeadlessMode.KeepVideoStream);
            return true;
        }

        var choice = await _dialogService.ShowAsync(new DialogRequest(
            DialogKind.Confirm,
            "Run Stream Watcher Headless",
            "Choose how to handle streaming in the background (Twitch chat disconnects automatically to save RAM):\n\n• Audio Only (Save Data): Switches to an audio-only stream to save bandwidth (~1s rebuffer).\n• Keep Video Stream: Instant gapless audio, but continues downloading video data.",
            _engine.CurrentTitle,
            [
                new DialogButtonOption("audio-only", "Audio Only (Save Data)", IsPrimary: true),
                new DialogButtonOption("keep-video", "Keep Video Stream"),
                new DialogButtonOption("cancel", "Cancel")
            ]));

        switch (choice)
        {
            case "audio-only":
                RunHeadless(VideoHeadlessMode.AudioOnlyStream);
                return true;
            case "keep-video":
                RunHeadless(VideoHeadlessMode.KeepVideoStream);
                return true;
            default:
                return false;
        }
    }

    public void Pause()
    {
        if (_disposed || _state == ModuleState.Stopped)
        {
            return;
        }

        DisposeViewAndReleaseChat();
        _ = _engine.PauseAsync();
        SetState(ModuleState.Paused);
        UpdateStatusSummary();
        MemoryTrimService.ScheduleTrim();
    }

    public void Kill()
    {
        if (_disposed)
        {
            return;
        }

        DisposeViewAndReleaseChat();

        try
        {
            _engine.StopAndDisposeEngineAsync().GetAwaiter().GetResult();
        }
        catch
        {
        }

        GC.Collect(2, GCCollectionMode.Optimized);
        SetState(ModuleState.Stopped);
        StatusSummary = "Stopped · Video & Chat disposed";
        StatusSummaryChanged?.Invoke(this, EventArgs.Empty);
        MemoryTrimService.ScheduleTrim();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _engine.PlaybackStateChanged -= OnEnginePlaybackStateChanged;
        _engine.EndReached -= OnEngineEndReached;
        DisposeViewAndReleaseChat();

        try
        {
            _engine.Dispose();
        }
        catch
        {
        }

        _chatService.Dispose();
        _emoteCache.Dispose();
        GC.SuppressFinalize(this);
    }

    private void OnEngineEndReached(object? sender, long? finishedPlaylistItemId)
    {
        if (_disposed || _activeViewModel is not null)
        {
            return;
        }

        if (_queue.TryAdvanceNext(userInitiated: false, out var next) && next is not null)
        {
            _ = PlayQueuedHeadlessAsync(next);
        }
    }

    private async Task PlayQueuedHeadlessAsync(QueuedMediaItem item)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await _engine.PlaySourceAsync(
                item.Url,
                titleOverride: item.Title,
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _actionLog.Log("Warning", $"Headless Stream Watcher queue advance failed: {ex.Message}");
        }
    }

    public void SetHeaderVisibility(bool visible)
    {
        if (_activeViewModel is not null)
        {
            _activeViewModel.IsHeaderVisible = visible;
        }
    }

    public void AttachCloseCallback(Action closeToDashboard)
    {
        if (_activeViewModel is not null)
        {
            _activeViewModel.RequestCloseToDashboard = closeToDashboard;
        }
    }

    public void AttachFullscreenCallback(Action<bool> onFullscreenChanged) =>
        _onFullscreenChanged = onFullscreenChanged;

    internal void OnViewLeft() => _activeViewModel?.ResetExpandedFeedsToDefault();

    private void OnViewModelFullscreenChanged(object? sender, bool isFullscreen) =>
        _onFullscreenChanged?.Invoke(isFullscreen);

    private void OnEnginePlaybackStateChanged(object? sender, VideoPlaybackSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(UpdateStatusSummary);
    }

    private void SetState(ModuleState next)
    {
        if (_state == next)
        {
            return;
        }

        _state = next;
        StateChanged?.Invoke(this, next);
    }

    private void UpdateStatusSummary()
    {
        var title = _engine.CurrentTitle;
        if (string.IsNullOrWhiteSpace(title))
        {
            StatusSummary = _state switch
            {
                ModuleState.RunningUI => "Ready · Browse YouTube or Twitch",
                ModuleState.RunningHeadless => "Headless · Idle",
                ModuleState.Paused => "Paused",
                _ => "Stopped · Video & Chat unloaded"
            };
        }
        else
        {
            var mode = _state == ModuleState.RunningHeadless
                ? (_engine.HeadlessMode == VideoHeadlessMode.AudioOnlyStream ? "Headless · Audio Only" : "Headless · Video Stream")
                : _state == ModuleState.Paused || _engine.IsPaused ? "Paused"
                : _engine.IsPlaying ? "Watching" : "Ready";
            StatusSummary = $"{mode} · {title}";
        }

        StatusSummaryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void DisposeViewAndReleaseChat()
    {
        if (_activeViewModel is not null)
        {
            _activeViewModel.FullscreenChanged -= OnViewModelFullscreenChanged;
        }

        _onFullscreenChanged?.Invoke(false);

        if (_activeView is StreamWatcherView watchView)
        {
            watchView.DetachSurface();
        }

        if (_activeView is not null)
        {
            _activeView.DataContext = null;
            _activeView = null;
        }

        _activeViewModel?.Dispose();
        _activeViewModel = null;

        try
        {
            _chatService.DisconnectAsync().GetAwaiter().GetResult();
        }
        catch
        {
        }

        _emoteCache.ClearAll();
    }
}
