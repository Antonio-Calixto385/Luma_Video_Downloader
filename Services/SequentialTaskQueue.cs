namespace MP3LocalDownloader.Services;

public sealed class SequentialTaskQueue<T>
{
    private readonly object _gate = new();
    private readonly Queue<QueueEntry> _pending = new();
    private bool _isRunning;

    public int PendingCount
    {
        get
        {
            lock (_gate)
                return _pending.Count;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
                return _isRunning;
        }
    }

    public Task Enqueue(T item, Func<T, Task> processAsync)
    {
        ArgumentNullException.ThrowIfNull(processAsync);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startWorker = false;
        lock (_gate)
        {
            _pending.Enqueue(new QueueEntry(item, processAsync, completion));
            if (!_isRunning)
            {
                _isRunning = true;
                startWorker = true;
            }
        }

        if (startWorker)
            _ = ProcessQueueAsync();

        return completion.Task;
    }

    public IReadOnlyList<T> RemovePending(Predicate<T> shouldRemove)
    {
        ArgumentNullException.ThrowIfNull(shouldRemove);
        var removed = new List<QueueEntry>();
        lock (_gate)
        {
            var retained = new Queue<QueueEntry>();
            while (_pending.Count > 0)
            {
                var entry = _pending.Dequeue();
                if (shouldRemove(entry.Item))
                    removed.Add(entry);
                else
                    retained.Enqueue(entry);
            }

            foreach (var entry in retained)
                _pending.Enqueue(entry);
        }

        foreach (var entry in removed)
            entry.Completion.TrySetCanceled();
        return removed.Select(entry => entry.Item).ToArray();
    }

    public IReadOnlyList<T> ClearPending() => RemovePending(_ => true);

    private async Task ProcessQueueAsync()
    {
        while (true)
        {
            QueueEntry entry;
            lock (_gate)
            {
                if (_pending.Count == 0)
                {
                    _isRunning = false;
                    return;
                }
                entry = _pending.Dequeue();
            }

            try
            {
                await entry.ProcessAsync(entry.Item);
                entry.Completion.TrySetResult(true);
            }
            catch (OperationCanceledException exception)
            {
                entry.Completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                entry.Completion.TrySetException(exception);
            }
        }
    }

    private sealed record QueueEntry(T Item, Func<T, Task> ProcessAsync, TaskCompletionSource<bool> Completion);
}
