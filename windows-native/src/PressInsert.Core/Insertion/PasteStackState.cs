using PressInsert.Core.Contracts;

namespace PressInsert.Core.Insertion;

/// <summary>
/// Thread-safe unbounded FIFO Paste Stack state machine with explicit <see cref="PasteStackPhase.Empty"/>,
/// <see cref="PasteStackPhase.Armed"/>, and <see cref="PasteStackPhase.Exhausted"/> phases.
/// Preserves per-entry <see cref="TriggerMode"/> and stops strictly on exhaustion without looping.
/// </summary>
public sealed class PasteStackState
{
    private readonly Lock _sync = new();
    private readonly List<PasteStackEntry> _entries = [];
    private int _nextIndex;
    private PasteStackPhase _phase = PasteStackPhase.Empty;

    public event EventHandler<PasteStackSnapshot>? StateChanged;

    public PasteStackSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            return CreateSnapshotLocked();
        }
    }

    public PasteStackSnapshot Load(IEnumerable<PasteStackEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        PasteStackSnapshot snapshot;
        lock (_sync)
        {
            _entries.Clear();
            foreach (var entry in entries)
            {
                if (entry is not null)
                {
                    _entries.Add(entry);
                }
            }

            _nextIndex = 0;
            _phase = _entries.Count > 0 ? PasteStackPhase.Armed : PasteStackPhase.Empty;
            snapshot = CreateSnapshotLocked();
        }

        StateChanged?.Invoke(this, snapshot);
        return snapshot;
    }

    public PasteStackSnapshot LoadContents(IEnumerable<ContentRecord> contents, TriggerMode mode = TriggerMode.Standard)
    {
        ArgumentNullException.ThrowIfNull(contents);
        return Load(contents.Where(c => c is not null).Select(c => new PasteStackEntry(c.Id, c, mode)));
    }

    public PasteStackSnapshot Enqueue(ContentRecord content, TriggerMode mode = TriggerMode.Standard)
    {
        ArgumentNullException.ThrowIfNull(content);
        return EnqueueRange([new PasteStackEntry(content.Id, content, mode)]);
    }

    public PasteStackSnapshot EnqueueRange(IEnumerable<PasteStackEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        PasteStackSnapshot snapshot;
        lock (_sync)
        {
            var added = 0;
            foreach (var entry in entries)
            {
                if (entry is not null)
                {
                    _entries.Add(entry);
                    added++;
                }
            }

            if (added > 0 && _nextIndex < _entries.Count)
            {
                _phase = PasteStackPhase.Armed;
            }
            else if (_entries.Count == 0)
            {
                _phase = PasteStackPhase.Empty;
            }

            snapshot = CreateSnapshotLocked();
        }

        StateChanged?.Invoke(this, snapshot);
        return snapshot;
    }

    public bool TryPeekNext(out PasteStackEntry entry)
    {
        lock (_sync)
        {
            if (_phase != PasteStackPhase.Armed || _nextIndex < 0 || _nextIndex >= _entries.Count)
            {
                entry = null!;
                return false;
            }

            entry = _entries[_nextIndex];
            return true;
        }
    }

    /// <summary>
    /// Pops the next queued entry in strict FIFO order.
    /// Transitions to <see cref="PasteStackPhase.Exhausted"/> once the final item is consumed
    /// and never wraps around or loops.
    /// </summary>
    public bool TryPopNext(out PasteStackEntry entry, out PasteStackSnapshot snapshot)
    {
        bool popped;
        lock (_sync)
        {
            if (_phase != PasteStackPhase.Armed || _nextIndex < 0 || _nextIndex >= _entries.Count)
            {
                entry = null!;
                snapshot = CreateSnapshotLocked();
                popped = false;
            }
            else
            {
                entry = _entries[_nextIndex];
                _nextIndex++;
                if (_nextIndex >= _entries.Count)
                {
                    _nextIndex = _entries.Count;
                    _phase = PasteStackPhase.Exhausted;
                }

                snapshot = CreateSnapshotLocked();
                popped = true;
            }
        }

        if (popped)
        {
            StateChanged?.Invoke(this, snapshot);
        }

        return popped;
    }

    public bool TryPopNext(out PasteStackEntry entry) => TryPopNext(out entry, out _);

    public PasteStackSnapshot Reset()
    {
        PasteStackSnapshot snapshot;
        lock (_sync)
        {
            _nextIndex = 0;
            _phase = _entries.Count > 0 ? PasteStackPhase.Armed : PasteStackPhase.Empty;
            snapshot = CreateSnapshotLocked();
        }

        StateChanged?.Invoke(this, snapshot);
        return snapshot;
    }

    public PasteStackSnapshot RemoveAt(int index)
    {
        PasteStackSnapshot snapshot;
        var changed = false;
        lock (_sync)
        {
            if (index >= 0 && index < _entries.Count)
            {
                _entries.RemoveAt(index);
                if (index < _nextIndex)
                {
                    _nextIndex--;
                }

                if (_entries.Count == 0)
                {
                    _nextIndex = 0;
                    _phase = PasteStackPhase.Empty;
                }
                else if (_nextIndex >= _entries.Count)
                {
                    _nextIndex = _entries.Count;
                    _phase = PasteStackPhase.Exhausted;
                }
                else
                {
                    _phase = PasteStackPhase.Armed;
                }

                changed = true;
            }

            snapshot = CreateSnapshotLocked();
        }

        if (changed)
        {
            StateChanged?.Invoke(this, snapshot);
        }

        return snapshot;
    }

    public PasteStackSnapshot Clear()
    {
        PasteStackSnapshot snapshot;
        lock (_sync)
        {
            _entries.Clear();
            _nextIndex = 0;
            _phase = PasteStackPhase.Empty;
            snapshot = CreateSnapshotLocked();
        }

        StateChanged?.Invoke(this, snapshot);
        return snapshot;
    }

    private PasteStackSnapshot CreateSnapshotLocked()
    {
        var total = _entries.Count;
        var pasted = Math.Clamp(_nextIndex, 0, total);
        var remaining = Math.Max(0, total - pasted);
        return new PasteStackSnapshot(
            _phase,
            _entries.ToArray(),
            pasted,
            total,
            remaining,
            pasted);
    }
}
