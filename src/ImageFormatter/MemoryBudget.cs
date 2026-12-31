namespace ImageFormatter;

/// <summary>Divides an amount of memory among jobs. A job that waits holds nothing, so jobs cannot wait for each other.</summary>
internal sealed class MemoryBudget(long total, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _sync = new();
    private readonly LinkedList<Waiter> _waiters = [];
    private Waiter? _first;
    private long? _passedSince;
    private long _used;

    /// <summary>How long smaller jobs may go ahead of the first in the queue, from the moment that one does.</summary>
    internal TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(1);

    internal long Used
    {
        get
        {
            lock (_sync)
            {
                return _used;
            }
        }
    }

    private sealed record Waiter(long Size)
    {
        internal readonly TaskCompletionSource<Share> Turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal sealed class Share(MemoryBudget budget, long size) : IDisposable
    {
        internal long Size { get; set; } = size;

        /// <summary>Changes the share without waiting. False leaves it as it is, because there is no room or another job goes first.</summary>
        internal bool TryResize(long size) => budget.TryResize(this, size);

        public void Dispose() => budget.TryResize(this, 0);
    }

    /// <summary>A job larger than the whole budget gets all of it, so it runs alone.</summary>
    private long Limit(long size) => Math.Clamp(size, 0, total);

    internal async Task<Share> TakeAsync(long size, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        LinkedListNode<Waiter> node;
        lock (_sync)
        {
            size = Limit(size);
            if (Admits(size))
            {
                _used += size;
                return new(this, size);
            }
            node = _waiters.AddLast(new Waiter(size));
            Serve();
        }
        using var departure = token.UnsafeRegister(static (state, token) =>
        {
            var (budget, node) = ((MemoryBudget, LinkedListNode<Waiter>))state!;
            lock (budget._sync)
            {
                if (node.List == null)
                {
                    return;
                }
                budget._waiters.Remove(node);
                node.Value.Turn.SetCanceled(token);
                budget.Serve();
            }
        }, (this, node));
        return await node.Value.Turn.Task.ConfigureAwait(false);
    }

    private bool TryResize(Share share, long size)
    {
        lock (_sync)
        {
            long difference = Limit(size) - share.Size;
            if (difference > 0 && !Admits(difference))
            {
                return false;
            }
            _used += difference;
            share.Size += difference;
            if (difference < 0)
            {
                Serve();
            }
            return true;
        }
    }

    private long Free => total - _used;

    private bool IsPatient => _passedSince is not { } since || _clock.GetElapsedTime(since) < Patience;

    // After each change the first in the queue does not fit in what is free, or the queue is empty.
    private bool Admits(long size)
    {
        if (size == 0 || (size <= Free && _first == null))
        {
            return true;
        }
        if (size > Free || !IsPatient)
        {
            return false;
        }
        _passedSince ??= _clock.GetTimestamp();
        return true;
    }

    private void Serve()
    {
        while (_waiters.First is { } first)
        {
            if (first.Value != _first)
            {
                (_first, _passedSince) = (first.Value, null);
            }
            for (var node = first.Next; node != null && IsPatient;)
            {
                var next = node.Next;
                if (GoesAhead(node.Value.Size, first.Value.Size))
                {
                    _passedSince ??= _clock.GetTimestamp();
                    Admit(node);
                }
                node = next;
            }
            if (first.Value.Size > Free)
            {
                return;
            }
            Admit(first);
        }
        _first = null;
    }

    // When jobs take nearly everything one after the other, a small one that waited for the first to have its turn would wait for all.
    private bool GoesAhead(long size, long first) =>
        size <= Free && (first > Free || (size <= first / 2 && size > Free - first));

    private void Admit(LinkedListNode<Waiter> node)
    {
        _used += node.Value.Size;
        _waiters.Remove(node);
        node.Value.Turn.SetResult(new(this, node.Value.Size));
    }
}
