using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using REM.Models;
using REM.Services;
using REM.ViewModels;
using REM.Views;

namespace REM.Modules;

public sealed class AudioStreamerModule : IAppModule, IHeaderConfigurableModule, ICloseableModule
{
    private readonly DatabaseService _database;
    private readonly ActionLogService _actionLog;
    private readonly DialogService _dialogService;
    private readonly YtDlpService _ytDlp;
    private readonly YouTubeAudioService _youtube;
    private readonly TwitchHelixService _twitch;
    private readonly LrclibService _lrclib;
    private readonly IDownloadDispatcher _downloadDispatcher;
    private readonly AudioPlaybackEngine _engine;
    private readonly MediaQueueController _queue = new();

    private Control? _activeView;
    private AudioStreamerViewModel? _activeViewModel;
    private MediaHandoffPayload? _pendingHandoff;
    private ModuleState _state = ModuleState.Stopped;
    private long _activeProfileId;
    private bool _disposed;

    public AudioStreamerModule(
        DatabaseService database,
        ActionLogService actionLog,
        DialogService dialogService,
        YtDlpService ytDlp,
        YouTubeAudioService youtube,
        TwitchHelixService twitch,
        LrclibService lrclib,
        IDownloadDispatcher downloadDispatcher)
    {
        _database = database;
        _actionLog = actionLog;
        _dialogService = dialogService;
        _ytDlp = ytDlp;
        _youtube = youtube;
        _twitch = twitch;
        _lrclib = lrclib;
        _downloadDispatcher = downloadDispatcher;

        _engine = new AudioPlaybackEngine(_actionLog);
        if (int.TryParse(_database.GetSetting(DatabaseService.KeyAudioVolume), out var vol))
        {
            _engine.Volume = vol;
        }

        if (float.TryParse(_database.GetSetting(DatabaseService.KeyAudioSpeed), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var spd))
        {
            _engine.SetPlaybackSpeed(spd);
        }

        var eqEnabled = string.Equals(_database.GetSetting(DatabaseService.KeyAudioEqEnabled), "1", StringComparison.Ordinal);
        var eqPreset = _database.GetSetting(DatabaseService.KeyAudioEqPreset);
        _engine.ApplyEqualizer(eqEnabled, eqPreset);

        _engine.PlaybackStateChanged += OnEnginePlaybackStateChanged;
        _engine.EndReached += OnEngineEndReached;
        StatusSummary = "Stopped · LibVLC unloaded";
    }

    public string Id => "audio-streamer";
    public string Name => "Audio Streamer (YT/Twitch)";
    public string Description => "Audio-only YouTube & Twitch REM";
    public string IconGlyph => "A";
    public Geometry IconGeometry => IconCatalog.AudioStreamer;
    public string AccentHex => "#9146FF";

    public ModuleState State => _state;
    public bool HasActiveView => _activeView is not null;
    public string StatusSummary { get; private set; }
    internal AudioPlaybackEngine AudioEngine => _engine;
    internal MediaQueueController Queue => _queue;

    public Action<string>? OpenModuleSettingsRequested { get; set; }
    // kill outgoing libvlc BEFORE handoff hits or audio & video play on top of each other like idiots
    public Action<REM.Models.MediaHandoffPayload>? SwitchToStreamWatcherRequested { get; set; }

    public Task AcceptHandoffAsync(REM.Models.MediaHandoffPayload payload)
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

        if (!_engine.IsLive && _engine.CurrentSeconds > 4)
        {
            _engine.SeekSeconds(0);
            return;
        }

        if (_queue.TryStepPrevious(out var prev) && prev is not null)
        {
            await PlayQueuedHeadlessAsync(prev).ConfigureAwait(false);
        }
        else if (!_engine.IsLive && _engine.DurationSeconds > 0)
        {
            _engine.SeekSeconds(0);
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
            _activeViewModel = new AudioStreamerViewModel(
                this,
                _activeProfileId,
                _database,
                _actionLog,
                _dialogService,
                _ytDlp,
                _youtube,
                _twitch,
                _lrclib,
                _engine,
                _queue,
                _downloadDispatcher,
                () => OpenModuleSettingsRequested?.Invoke(Id),
                payload => SwitchToStreamWatcherRequested?.Invoke(payload));

            _activeViewModel.IsHeaderVisible = _database.LoadSettings().ShowAppHeaderBar;

            _activeView = new AudioStreamerView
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

    public void RunHeadless()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        DisposeView();
        _youtube.ReleaseIdleClient();
        _ = _engine.ResumeIfPausedAsync();
        SetState(ModuleState.RunningHeadless);
        UpdateStatusSummary();
    }

    public void Pause()
    {
        if (_disposed || _state == ModuleState.Stopped)
        {
            return;
        }

        DisposeView();
        _youtube.ReleaseIdleClient();
        _ = _engine.PauseIfPlayingAsync();
        SetState(ModuleState.Paused);
        UpdateStatusSummary();
    }

    public void Kill()
    {
        if (_disposed)
        {
            return;
        }

        DisposeView();
        _youtube.ReleaseIdleClient();
        _engine.StopAndDisposeEngine();
        SetState(ModuleState.Stopped);
        StatusSummary = "Stopped · LibVLC disposed";
        StatusSummaryChanged?.Invoke(this, EventArgs.Empty);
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
        DisposeView();
        _engine.Dispose();
        GC.SuppressFinalize(this);
    }

    private void OnEngineEndReached(object? sender, REM.Models.ExtractedAudioTrack? finishedTrack)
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

    private async Task PlayQueuedHeadlessAsync(REM.Models.QueuedMediaItem item)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var allowFallback = !string.Equals(_database.GetSetting(DatabaseService.KeyAudioYtDlpFallback), "0", StringComparison.Ordinal);
            var cookieBrowser = _database.GetSetting(DatabaseService.KeyAudioYouTubeCookieBrowser);
            var qualityPreset = _database.GetSetting(DatabaseService.KeyAudioQualityPreset) ?? "max";

            REM.Models.ExtractedAudioTrack track;
            if (string.Equals(item.SourceType, "Twitch", StringComparison.OrdinalIgnoreCase))
            {
                var res = await _ytDlp.ExtractAudioStreamUrlAsync(item.Url, isTwitch: true, CancellationToken.None, cookieBrowser, qualityPreset).ConfigureAwait(false);
                if (!res.Success || string.IsNullOrWhiteSpace(res.StreamUrl))
                {
                    return;
                }

                track = new REM.Models.ExtractedAudioTrack(
                    string.IsNullOrWhiteSpace(item.Title) ? (res.ResolvedTitle ?? "Twitch Audio") : item.Title,
                    item.Channel,
                    res.StreamUrl,
                    true,
                    null,
                    "Twitch · Audio Only");
            }
            else if (File.Exists(item.Url))
            {
                track = new REM.Models.ExtractedAudioTrack(item.Title, item.Channel, new Uri(item.Url).AbsoluteUri, false, item.Duration, "Local Audio");
            }
            else
            {
                track = await _youtube.ExtractAudioOnlyAsync(
                    item.Url,
                    allowFallback,
                    CancellationToken.None,
                    cookieBrowser,
                    knownTitle: item.Title,
                    knownChannel: item.Channel,
                    knownDuration: item.Duration,
                    qualityPreset: qualityPreset).ConfigureAwait(false);
            }

            await _engine.PlayAsync(track, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _actionLog.Log("Warning", $"Headless queue advance failed: {ex.Message}");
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

    internal void OnViewLeft()
    {
        _activeViewModel?.ResetExpandedFeedsToDefault();
    }

    private void OnEnginePlaybackStateChanged(object? sender, EventArgs e)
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
        var track = _engine.CurrentTrack;
        if (track is null)
        {
            StatusSummary = _state switch
            {
                ModuleState.RunningUI => "Ready · Search YouTube or browse Twitch",
                ModuleState.RunningHeadless => "Headless · Idle",
                ModuleState.Paused => "Paused",
                _ => "Stopped · LibVLC disposed"
            };
        }
        else
        {
            var mode = _state == ModuleState.RunningHeadless ? "Headless" :
                       _state == ModuleState.Paused ? "Paused" :
                       _engine.IsPlaying ? "Playing" : "Ready";
            StatusSummary = $"{mode} · {track.Title} ({track.Channel})";
        }

        StatusSummaryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void DisposeView()
    {
        if (_activeView is not null)
        {
            _activeView.DataContext = null;
            _activeView = null;
        }

        _activeViewModel?.Dispose();
        _activeViewModel = null;
    }
}
