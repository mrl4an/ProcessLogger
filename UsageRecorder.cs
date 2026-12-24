namespace ProcessLogger;

/// <summary>Постоянно замеряет процессы в фоне и складывает результат в <see cref="UsageStore"/>.</summary>
public sealed class UsageRecorder : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMinutes(1);
    // Больший разрыв означает, что ПК спал: это время нельзя засчитывать как работу.
    private static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(15);

    private readonly UsageStore _store;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _lock = new(); // защищает _pending и _store
    private readonly Dictionary<(long Bucket, string Key), (string Name, Usage Usage)> _pending = [];
    private readonly Task _loop;

    public UsageRecorder(UsageStore store)
    {
        _store = store;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Ошибка, из-за которой запись остановилась.</summary>
    public Exception? Failure { get; private set; }

    public List<AppStats> Query(DateTimeOffset from, int cpuThreshold, int gpuThreshold)
    {
        lock (_lock)
        {
            Flush();
            return _store.Query(from, cpuThreshold, gpuThreshold);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _loop.Wait();
        lock (_lock)
        {
            Flush();
            _store.Dispose();
        }
    }

    private async Task RunAsync()
    {
        try
        {
            using var sampler = new ProcessSampler();
            using var timer = new PeriodicTimer(Interval);
            sampler.Sample(); // точка отсчёта: нагрузка — это разница двух замеров
            var flushedAt = DateTime.UtcNow;
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                var sample = sampler.Sample();
                if (sample.Elapsed > MaxGap) continue;
                lock (_lock)
                {
                    Accumulate(sample);
                    if (DateTime.UtcNow - flushedAt < FlushInterval) continue;
                    Flush();
                    flushedAt = DateTime.UtcNow;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Программа закрывается.
        }
        catch (Exception e)
        {
            Failure = e;
        }
    }

    private void Accumulate(SystemSample sample)
    {
        long bucket = UsageStore.BucketOf(DateTimeOffset.UtcNow);
        foreach (var app in sample.Processes.GroupBy(p => UsageStore.KeyOf(p.Name)))
        {
            if (!_pending.TryGetValue((bucket, app.Key), out var entry))
                _pending[(bucket, app.Key)] = entry = (app.First().Name, new Usage());
            entry.Usage.Add(sample.Elapsed.TotalSeconds,
                Math.Min(100, app.Sum(p => p.Cpu)),
                app.Sum(p => p.MemoryBytes) / 1048576.0,
                GpuLoad(app));
        }
    }

    /// <summary>
    /// Движки GPU работают параллельно, поэтому, как и Диспетчер задач,
    /// берём самый загруженный, а не сумму по всем.
    /// </summary>
    private static double GpuLoad(IEnumerable<ProcessSample> processes) => Math.Min(100, processes
        .SelectMany(p => p.GpuEngines)
        .GroupBy(e => e.Key, e => e.Value)
        .Select(g => g.Sum())
        .DefaultIfEmpty()
        .Max());

    private void Flush()
    {
        if (_pending.Count == 0) return;
        _store.Add(_pending.Select(p => (p.Key.Bucket, p.Value.Name, p.Value.Usage)));
        _pending.Clear();
    }
}
