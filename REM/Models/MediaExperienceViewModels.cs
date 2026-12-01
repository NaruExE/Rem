using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace REM.Models;

public sealed record AudioSpeedOption(float Rate, string Label)
{
    public override string ToString() => Label;

    public static IReadOnlyList<AudioSpeedOption> Defaults { get; } =
    [
        new(0.75f, "0.75x"),
        new(1.0f, "1x"),
        new(1.25f, "1.25x"),
        new(1.5f, "1.5x"),
        new(2.0f, "2x")
    ];
}

public sealed record SleepTimerOption(int Minutes, string Label, bool EndOfTrack = false)
{
    public override string ToString() => Label;

    public static IReadOnlyList<SleepTimerOption> Defaults { get; } =
    [
        new(0, "Off"),
        new(15, "15 min"),
        new(30, "30 min"),
        new(45, "45 min"),
        new(60, "60 min"),
        new(-1, "End of Current Track", EndOfTrack: true)
    ];
}

public sealed class SkeletonCardPlaceholder
{
    public static IReadOnlyList<SkeletonCardPlaceholder> Eight { get; } =
    [
        new(), new(), new(), new(),
        new(), new(), new(), new()
    ];
}

public sealed partial class QueuedMediaRowViewModel : ObservableObject
{
    private readonly Func<int, Task> _onPlayIndex;
    private readonly Action<int, int> _onMoveDelta;
    private readonly Action<int> _onRemove;

    public QueuedMediaRowViewModel(
        QueuedMediaItem item,
        int queueIndex,
        bool isCurrent,
        int totalCount,
        Func<int, Task> onPlayIndex,
        Action<int, int> onMoveDelta,
        Action<int> onRemove)
    {
        Item = item;
        QueueIndex = queueIndex;
        IsCurrent = isCurrent;
        CanMoveUp = queueIndex > 0;
        CanMoveDown = queueIndex + 1 < totalCount;
        _onPlayIndex = onPlayIndex;
        _onMoveDelta = onMoveDelta;
        _onRemove = onRemove;
    }

    public QueuedMediaItem Item { get; }
    public int QueueIndex { get; }
    public bool IsCurrent { get; }
    public bool CanMoveUp { get; }
    public bool CanMoveDown { get; }
    public string IndexDisplay => $"{QueueIndex + 1}.";
    public string Title => Item.Title;
    public string Channel => Item.Channel;
    public string DurationDisplay => Item.DurationDisplay;
    public string SourceType => Item.SourceType;

    [RelayCommand]
    private Task PlayAsync() => _onPlayIndex(QueueIndex);

    [RelayCommand]
    private void MoveUp() => _onMoveDelta(QueueIndex, -1);

    [RelayCommand]
    private void MoveDown() => _onMoveDelta(QueueIndex, 1);

    [RelayCommand]
    private void Remove() => _onRemove(QueueIndex);
}

public sealed partial class MediaPlaylistCardViewModel : ObservableObject, IDisposable
{
    private readonly Action<MediaPlaylistCardViewModel> _onOpen;
    private readonly Func<MediaPlaylistCardViewModel, Task> _onPlayAll;
    private readonly Func<MediaPlaylistCardViewModel, Task> _onShufflePlay;
    private readonly Func<MediaPlaylistCardViewModel, Task> _onRename;
    private readonly Func<MediaPlaylistCardViewModel, Task> _onDelete;
    private bool _disposed;

    public MediaPlaylistCardViewModel(
        MediaPlaylistRecord record,
        Action<MediaPlaylistCardViewModel> onOpen,
        Func<MediaPlaylistCardViewModel, Task> onPlayAll,
        Func<MediaPlaylistCardViewModel, Task> onShufflePlay,
        Func<MediaPlaylistCardViewModel, Task> onRename,
        Func<MediaPlaylistCardViewModel, Task> onDelete)
    {
        Record = record;
        _onOpen = onOpen;
        _onPlayAll = onPlayAll;
        _onShufflePlay = onShufflePlay;
        _onRename = onRename;
        _onDelete = onDelete;
    }

    public MediaPlaylistRecord Record { get; }
    public string Name => Record.Name;
    public string Summary => Record.DurationSummary;
    public string? CoverUrl => Record.CoverThumbnailUrl;
    public bool HasSourceUrl => !string.IsNullOrWhiteSpace(Record.SourcePlaylistUrl);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCover))]
    private Bitmap? _coverBitmap;

    public bool HasCover => CoverBitmap is not null;

    public void SetCover(Bitmap? bitmap)
    {
        if (_disposed)
        {
            bitmap?.Dispose();
            return;
        }

        var prev = CoverBitmap;
        CoverBitmap = bitmap;
        prev?.Dispose();
    }

    [RelayCommand]
    private void Open() => _onOpen(this);

    [RelayCommand]
    private Task PlayAllAsync() => _onPlayAll(this);

    [RelayCommand]
    private Task ShufflePlayAsync() => _onShufflePlay(this);

    [RelayCommand]
    private Task RenameAsync() => _onRename(this);

    [RelayCommand]
    private Task DeleteAsync() => _onDelete(this);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CoverBitmap?.Dispose();
        CoverBitmap = null;
    }
}

public sealed partial class MediaPlaylistItemRowViewModel : ObservableObject
{
    private readonly Func<MediaPlaylistItemRowViewModel, Task> _onPlayFromHere;
    private readonly Action<MediaPlaylistItemRowViewModel> _onPlayNext;
    private readonly Action<MediaPlaylistItemRowViewModel> _onAddToQueue;
    private readonly Action<MediaPlaylistItemRowViewModel, int> _onMoveDelta;
    private readonly Action<MediaPlaylistItemRowViewModel> _onRemove;

    public MediaPlaylistItemRowViewModel(
        MediaPlaylistItemRecord record,
        int displayIndex,
        int totalCount,
        Func<MediaPlaylistItemRowViewModel, Task> onPlayFromHere,
        Action<MediaPlaylistItemRowViewModel> onPlayNext,
        Action<MediaPlaylistItemRowViewModel> onAddToQueue,
        Action<MediaPlaylistItemRowViewModel, int> onMoveDelta,
        Action<MediaPlaylistItemRowViewModel> onRemove)
    {
        Record = record;
        DisplayIndex = displayIndex;
        CanMoveUp = displayIndex > 1;
        CanMoveDown = displayIndex < totalCount;
        _onPlayFromHere = onPlayFromHere;
        _onPlayNext = onPlayNext;
        _onAddToQueue = onAddToQueue;
        _onMoveDelta = onMoveDelta;
        _onRemove = onRemove;
    }

    public MediaPlaylistItemRecord Record { get; }
    public int DisplayIndex { get; }
    public bool CanMoveUp { get; }
    public bool CanMoveDown { get; }
    public string IndexDisplay => $"{DisplayIndex}.";
    public string Title => Record.Title;
    public string Channel => Record.Channel;
    public string DurationDisplay => Record.DurationDisplay;
    public string SourceType => Record.SourceType;

    [RelayCommand]
    private Task PlayFromHereAsync() => _onPlayFromHere(this);

    [RelayCommand]
    private void PlayNext() => _onPlayNext(this);

    [RelayCommand]
    private void AddToQueue() => _onAddToQueue(this);

    [RelayCommand]
    private void MoveUp() => _onMoveDelta(this, -1);

    [RelayCommand]
    private void MoveDown() => _onMoveDelta(this, 1);

    [RelayCommand]
    private void Remove() => _onRemove(this);
}

public sealed partial class MediaChapterRowViewModel : ObservableObject
{
    private readonly Action<MediaChapter> _onJump;

    public MediaChapterRowViewModel(MediaChapter chapter, Action<MediaChapter> onJump)
    {
        Chapter = chapter;
        _onJump = onJump;
    }

    public MediaChapter Chapter { get; }
    public string StartDisplay => Chapter.StartDisplay;
    public string Title => Chapter.Title;

    [RelayCommand]
    private void Jump() => _onJump(Chapter);
}

public sealed partial class MediaSubtitleOptionViewModel : ObservableObject
{
    private readonly Func<MediaSubtitleTrackInfo, Task> _onSelect;

    public MediaSubtitleOptionViewModel(MediaSubtitleTrackInfo info, Func<MediaSubtitleTrackInfo, Task> onSelect)
    {
        Info = info;
        _onSelect = onSelect;
    }

    public MediaSubtitleTrackInfo Info { get; }
    public string Label => Info.Label;
    public string LanguageCode => Info.LanguageCode;

    [RelayCommand]
    private Task SelectAsync() => _onSelect(Info);
}

public sealed partial class MediaLyricsLineRowViewModel : ObservableObject
{
    private readonly Action<double> _onSeek;

    public MediaLyricsLineRowViewModel(double timestampSeconds, string text, Action<double> onSeek)
    {
        TimestampSeconds = timestampSeconds;
        Text = text;
        _onSeek = onSeek;
    }

    public double TimestampSeconds { get; }
    public string Text { get; }

    [ObservableProperty]
    private bool _isActive;

    [RelayCommand]
    private void SeekToLine() => _onSeek(TimestampSeconds);
}

public sealed partial class SleepTimerRowViewModel : ObservableObject
{
    private readonly Action<SleepTimerOption> _onSelect;

    public SleepTimerRowViewModel(SleepTimerOption option, Action<SleepTimerOption> onSelect)
    {
        Option = option;
        _onSelect = onSelect;
    }

    public SleepTimerOption Option { get; }
    public string Label => Option.Label;

    [RelayCommand]
    private void Select() => _onSelect(Option);
}

public sealed partial class MediaPlaylistPickerRowViewModel : ObservableObject
{
    private readonly Func<MediaPlaylistRecord, Task> _onPick;

    public MediaPlaylistPickerRowViewModel(MediaPlaylistRecord record, Func<MediaPlaylistRecord, Task> onPick)
    {
        Record = record;
        _onPick = onPick;
    }

    public MediaPlaylistRecord Record { get; }
    public string Name => Record.Name;
    public string Summary => Record.DurationSummary;

    [RelayCommand]
    private Task PickAsync() => _onPick(Record);
}
