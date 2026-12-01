using REM.Models;

namespace REM.Services;

public sealed class MediaQueueController
{
    private readonly object _sync = new();
    private readonly List<QueuedMediaItem> _items = [];
    private List<QueuedMediaItem> _unshuffledBackup = [];
    private int _currentIndex = -1;
    private bool _isShuffled;
    private MediaRepeatMode _repeatMode = MediaRepeatMode.Off;

    public event EventHandler? QueueChanged;

    public IReadOnlyList<QueuedMediaItem> Items
    {
        get
        {
            lock (_sync)
            {
                return [.. _items];
            }
        }
    }

    public int CurrentIndex
    {
        get
        {
            lock (_sync)
            {
                return _currentIndex;
            }
        }
    }

    public QueuedMediaItem? CurrentItem
    {
        get
        {
            lock (_sync)
            {
                return _currentIndex >= 0 && _currentIndex < _items.Count ? _items[_currentIndex] : null;
            }
        }
    }

    public bool IsShuffled
    {
        get
        {
            lock (_sync)
            {
                return _isShuffled;
            }
        }
    }

    public MediaRepeatMode RepeatMode
    {
        get
        {
            lock (_sync)
            {
                return _repeatMode;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _items.Count;
            }
        }
    }

    public int UpNextCount
    {
        get
        {
            lock (_sync)
            {
                if (_currentIndex < 0 || _currentIndex >= _items.Count - 1)
                {
                    return 0;
                }

                return _items.Count - 1 - _currentIndex;
            }
        }
    }

    public bool HasNext
    {
        get
        {
            lock (_sync)
            {
                if (_items.Count == 0)
                {
                    return false;
                }

                if (_currentIndex + 1 < _items.Count)
                {
                    return true;
                }

                return _repeatMode == MediaRepeatMode.All && _items.Count > 0;
            }
        }
    }

    public bool HasPrevious
    {
        get
        {
            lock (_sync)
            {
                if (_items.Count == 0)
                {
                    return false;
                }

                if (_currentIndex > 0)
                {
                    return true;
                }

                return _repeatMode == MediaRepeatMode.All && _items.Count > 1;
            }
        }
    }

    public void SetSingleAndPlay(QueuedMediaItem item)
    {
        lock (_sync)
        {
            _items.Clear();
            _items.Add(item);
            _unshuffledBackup = [item];
            _currentIndex = 0;
            _isShuffled = false;
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
    }

    public QueuedMediaItem? PlayAll(IEnumerable<QueuedMediaItem> items, bool shuffle = false, int startIndex = 0)
    {
        QueuedMediaItem? active;
        lock (_sync)
        {
            _items.Clear();
            _items.AddRange(items);
            if (_items.Count == 0)
            {
                _unshuffledBackup = [];
                _currentIndex = -1;
                _isShuffled = false;
                QueueChanged?.Invoke(this, EventArgs.Empty);
                return null;
            }

            _unshuffledBackup = [.. _items];
            var clampedStart = Math.Clamp(startIndex, 0, _items.Count - 1);

            if (shuffle && _items.Count > 1)
            {
                var first = _items[clampedStart];
                var rest = _items.Where((_, idx) => idx != clampedStart).ToList();
                FisherYatesShuffle(rest);
                _items.Clear();
                _items.Add(first);
                _items.AddRange(rest);
                _currentIndex = 0;
                _isShuffled = true;
            }
            else
            {
                _currentIndex = clampedStart;
                _isShuffled = false;
            }

            active = _items[_currentIndex];
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
        return active;
    }

    public void EnqueueNext(QueuedMediaItem item)
    {
        lock (_sync)
        {
            var insertAt = _currentIndex >= 0 && _currentIndex < _items.Count ? _currentIndex + 1 : _items.Count;
            _items.Insert(insertAt, item);
            if (_isShuffled)
            {
                _unshuffledBackup.Add(item);
            }
            else
            {
                _unshuffledBackup = [.. _items];
            }
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
    }

    public void EnqueueLast(QueuedMediaItem item)
    {
        lock (_sync)
        {
            _items.Add(item);
            if (_isShuffled)
            {
                _unshuffledBackup.Add(item);
            }
            else
            {
                _unshuffledBackup = [.. _items];
            }
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
    }

    public void EnqueueRangeLast(IEnumerable<QueuedMediaItem> items)
    {
        var list = items.ToList();
        if (list.Count == 0)
        {
            return;
        }

        lock (_sync)
        {
            _items.AddRange(list);
            if (_isShuffled)
            {
                _unshuffledBackup.AddRange(list);
            }
            else
            {
                _unshuffledBackup = [.. _items];
            }
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
    }

    public QueuedMediaItem? JumpToIndex(int index)
    {
        QueuedMediaItem? target;
        lock (_sync)
        {
            if (index < 0 || index >= _items.Count)
            {
                return null;
            }

            _currentIndex = index;
            target = _items[index];
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
        return target;
    }

    public bool MoveItem(int fromIndex, int toIndex)
    {
        lock (_sync)
        {
            if (fromIndex < 0 || fromIndex >= _items.Count ||
                toIndex < 0 || toIndex >= _items.Count ||
                fromIndex == toIndex)
            {
                return false;
            }

            var moved = _items[fromIndex];
            _items.RemoveAt(fromIndex);
            _items.Insert(toIndex, moved);

            if (_currentIndex == fromIndex)
            {
                _currentIndex = toIndex;
            }
            else if (fromIndex < _currentIndex && toIndex >= _currentIndex)
            {
                _currentIndex--;
            }
            else if (fromIndex > _currentIndex && toIndex <= _currentIndex)
            {
                _currentIndex++;
            }

            if (!_isShuffled)
            {
                _unshuffledBackup = [.. _items];
            }
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool RemoveAt(int index)
    {
        lock (_sync)
        {
            if (index < 0 || index >= _items.Count)
            {
                return false;
            }

            var removed = _items[index];
            _items.RemoveAt(index);

            if (_isShuffled)
            {
                _unshuffledBackup.RemoveAll(x => x.EntryId == removed.EntryId);
            }
            else
            {
                _unshuffledBackup = [.. _items];
            }

            if (_items.Count == 0)
            {
                _currentIndex = -1;
            }
            else if (index < _currentIndex)
            {
                _currentIndex--;
            }
            else if (index == _currentIndex && _currentIndex >= _items.Count)
            {
                _currentIndex = _items.Count - 1;
            }
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void ClearUpNext()
    {
        lock (_sync)
        {
            if (_currentIndex >= 0 && _currentIndex + 1 < _items.Count)
            {
                _items.RemoveRange(_currentIndex + 1, _items.Count - _currentIndex - 1);
            }
            else if (_currentIndex < 0)
            {
                _items.Clear();
            }

            var aliveIds = _items.Select(x => x.EntryId).ToHashSet(StringComparer.Ordinal);
            _unshuffledBackup.RemoveAll(x => !aliveIds.Contains(x.EntryId));
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _items.Clear();
            _unshuffledBackup.Clear();
            _currentIndex = -1;
            _isShuffled = false;
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool ToggleShuffle()
    {
        bool newState;
        lock (_sync)
        {
            if (!_isShuffled)
            {
                _isShuffled = true;
                _unshuffledBackup = [.. _items];
                if (_items.Count > 1)
                {
                    var current = _currentIndex >= 0 && _currentIndex < _items.Count
                        ? _items[_currentIndex]
                        : null;
                    var rest = current is null
                        ? [.. _items]
                        : _items.Where((_, idx) => idx != _currentIndex).ToList();
                    FisherYatesShuffle(rest);
                    _items.Clear();
                    // glue the currently playing track back at slot 0 so shuffling never kills what's playing
                    if (current is not null)
                    {
                        _items.Add(current);
                        _items.AddRange(rest);
                        _currentIndex = 0;
                    }
                    else
                    {
                        _items.AddRange(rest);
                        _currentIndex = -1;
                    }
                }
            }
            else
            {
                _isShuffled = false;
                var currentId = _currentIndex >= 0 && _currentIndex < _items.Count
                    ? _items[_currentIndex].EntryId
                    : null;
                if (_unshuffledBackup.Count > 0)
                {
                    _items.Clear();
                    _items.AddRange(_unshuffledBackup);
                }

                _currentIndex = currentId is null
                    ? (_items.Count > 0 ? 0 : -1)
                    : _items.FindIndex(x => x.EntryId == currentId);
            }

            newState = _isShuffled;
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
        return newState;
    }

    public MediaRepeatMode CycleRepeatMode()
    {
        MediaRepeatMode mode;
        lock (_sync)
        {
            _repeatMode = _repeatMode switch
            {
                MediaRepeatMode.Off => MediaRepeatMode.All,
                MediaRepeatMode.All => MediaRepeatMode.One,
                _ => MediaRepeatMode.Off
            };
            mode = _repeatMode;
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
        return mode;
    }

    public bool TryAdvanceNext(bool userInitiated, out QueuedMediaItem? nextItem)
    {
        nextItem = null;
        lock (_sync)
        {
            if (_items.Count == 0)
            {
                return false;
            }

            if (!userInitiated && _repeatMode == MediaRepeatMode.One &&
                _currentIndex >= 0 && _currentIndex < _items.Count)
            {
                nextItem = _items[_currentIndex];
                return true;
            }

            if (_currentIndex + 1 < _items.Count)
            {
                _currentIndex++;
                nextItem = _items[_currentIndex];
            }
            else if (_repeatMode == MediaRepeatMode.All)
            {
                _currentIndex = 0;
                nextItem = _items[0];
            }
            else
            {
                return false;
            }
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool TryStepPrevious(out QueuedMediaItem? prevItem)
    {
        prevItem = null;
        lock (_sync)
        {
            if (_items.Count == 0)
            {
                return false;
            }

            if (_currentIndex > 0)
            {
                _currentIndex--;
                prevItem = _items[_currentIndex];
            }
            else if (_repeatMode == MediaRepeatMode.All)
            {
                _currentIndex = _items.Count - 1;
                prevItem = _items[_currentIndex];
            }
            else
            {
                return false;
            }
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public QueuedMediaItem? PeekNext()
    {
        lock (_sync)
        {
            if (_items.Count == 0)
            {
                return null;
            }

            if (_repeatMode == MediaRepeatMode.One && _currentIndex >= 0 && _currentIndex < _items.Count)
            {
                return _items[_currentIndex];
            }

            if (_currentIndex + 1 < _items.Count)
            {
                return _items[_currentIndex + 1];
            }

            if (_repeatMode == MediaRepeatMode.All)
            {
                return _items[0];
            }

            return null;
        }
    }

    public (IReadOnlyList<QueuedMediaItem> Items, int CurrentIndex, bool IsShuffled, MediaRepeatMode RepeatMode) ExportSnapshot()
    {
        lock (_sync)
        {
            return ([.. _items], _currentIndex, _isShuffled, _repeatMode);
        }
    }

    public void ImportSnapshot(
        IReadOnlyList<QueuedMediaItem> items,
        int currentIndex,
        bool isShuffled,
        MediaRepeatMode repeatMode)
    {
        lock (_sync)
        {
            _items.Clear();
            _items.AddRange(items);
            _unshuffledBackup = [.. _items];
            _currentIndex = _items.Count == 0 ? -1 : Math.Clamp(currentIndex, 0, _items.Count - 1);
            _isShuffled = isShuffled;
            _repeatMode = repeatMode;
        }

        QueueChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void FisherYatesShuffle(List<QueuedMediaItem> list)
    {
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }
}
