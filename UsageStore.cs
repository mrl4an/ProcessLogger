using System.IO;
using Microsoft.Data.Sqlite;

namespace ProcessLogger;

/// <summary>Накопленная нагрузка приложения. Суммы взвешены по времени: «процент × секунды».</summary>
public sealed class Usage
{
    /// <summary>Пороги «высокой» нагрузки. Время сверх каждого копится отдельно, поэтому
    /// порог можно менять и для уже записанной истории.</summary>
    public static readonly int[] CpuThresholds = [3, 5, 10, 25, 50];
    public static readonly int[] GpuThresholds = [10, 25, 50, 75];

    public double Seconds, CpuSum, CpuMax, MemorySum, GpuSum, GpuMax;
    public readonly double[] CpuOver = new double[CpuThresholds.Length];
    public readonly double[] GpuOver = new double[GpuThresholds.Length];

    public void Add(double seconds, double cpu, double memoryMb, double gpu)
    {
        Seconds += seconds;
        CpuSum += cpu * seconds;
        CpuMax = Math.Max(CpuMax, cpu);
        MemorySum += memoryMb * seconds;
        GpuSum += gpu * seconds;
        GpuMax = Math.Max(GpuMax, gpu);
        for (int i = 0; i < CpuOver.Length; i++)
            if (cpu >= CpuThresholds[i]) CpuOver[i] += seconds;
        for (int i = 0; i < GpuOver.Length; i++)
            if (gpu >= GpuThresholds[i]) GpuOver[i] += seconds;
    }
}

/// <summary>Итог по приложению за выбранный период.</summary>
public sealed record AppStats(
    string Name, double Seconds, double CpuAverage, double CpuMax, double CpuHighSeconds,
    double MemoryAverageMb, double GpuAverage, double GpuMax, double GpuHighSeconds)
{
    public string SecondsText => Duration(Seconds);
    public string CpuHighText => HighText(CpuHighSeconds);
    public string GpuHighText => HighText(GpuHighSeconds);

    private string HighText(double high) =>
        high <= 0 ? "—" : $"{Duration(high)} ({Math.Min(100, high / Seconds * 100):N0}%)";

    public static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return t.TotalMinutes < 1 ? $"{t.Seconds} с"
            : t.TotalHours < 1 ? $"{t.Minutes} мин {t.Seconds:00} с"
            : $"{(int)t.TotalHours} ч {t.Minutes:00} мин";
    }
}

/// <summary>История в SQLite: одна строка на приложение за каждые пять минут.</summary>
public sealed class UsageStore : IDisposable
{
    public const int BucketSeconds = 300;
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    private static readonly string[] OverColumns =
        [.. Usage.CpuThresholds.Select(t => $"cpu_over_{t}"), .. Usage.GpuThresholds.Select(t => $"gpu_over_{t}")];

    private readonly SqliteConnection _db;

    public UsageStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "history.db"),
            Pooling = false,
        }.ToString());
        _db.Open();
        Execute($"""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            CREATE TABLE IF NOT EXISTS apps (id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE, name TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS usage (
                bucket INTEGER NOT NULL,
                app INTEGER NOT NULL REFERENCES apps(id),
                seconds REAL NOT NULL,
                cpu_sum REAL NOT NULL, cpu_max REAL NOT NULL,
                memory_sum REAL NOT NULL,
                gpu_sum REAL NOT NULL, gpu_max REAL NOT NULL,
                {string.Join(", ", OverColumns.Select(c => $"{c} REAL NOT NULL"))},
                PRIMARY KEY (bucket, app)) WITHOUT ROWID;
            """);
        Execute($"DELETE FROM usage WHERE bucket < {BucketOf(DateTimeOffset.UtcNow - Retention)}");
    }

    public static long BucketOf(DateTimeOffset time) => time.ToUnixTimeSeconds() / BucketSeconds;

    /// <summary>Прибавляет накопленное к уже записанному за те же пятиминутки.</summary>
    public void Add(IEnumerable<(long Bucket, string Name, Usage Usage)> items)
    {
        using var transaction = _db.BeginTransaction();
        using var app = _db.CreateCommand();
        app.CommandText = "INSERT INTO apps (key, name) VALUES ($key, $name) ON CONFLICT (key) DO NOTHING";
        using var usage = _db.CreateCommand();
        string[] sums = ["seconds", "cpu_sum", "memory_sum", "gpu_sum", .. OverColumns];
        string[] columns = [.. sums, "cpu_max", "gpu_max"];
        usage.CommandText = $"""
            INSERT INTO usage (bucket, app, {string.Join(", ", columns)})
            VALUES ($bucket, (SELECT id FROM apps WHERE key = $key), {string.Join(", ", columns.Select(c => "$" + c))})
            ON CONFLICT (bucket, app) DO UPDATE SET
                {string.Join(", ", sums.Select(c => $"{c} = {c} + excluded.{c}"))},
                cpu_max = max(cpu_max, excluded.cpu_max), gpu_max = max(gpu_max, excluded.gpu_max)
            """;

        foreach (var (bucket, name, u) in items)
        {
            string key = KeyOf(name);
            app.Parameters.Clear();
            app.Parameters.AddWithValue("$key", key);
            app.Parameters.AddWithValue("$name", name);
            app.ExecuteNonQuery();

            double[] values = [u.Seconds, u.CpuSum, u.MemorySum, u.GpuSum, .. u.CpuOver, .. u.GpuOver, u.CpuMax, u.GpuMax];
            usage.Parameters.Clear();
            usage.Parameters.AddWithValue("$bucket", bucket);
            usage.Parameters.AddWithValue("$key", key);
            for (int i = 0; i < columns.Length; i++) usage.Parameters.AddWithValue("$" + columns[i], values[i]);
            usage.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public List<AppStats> Query(DateTimeOffset from, int cpuThreshold, int gpuThreshold)
    {
        using var command = _db.CreateCommand();
        // Пороги — числа из фиксированных списков, поэтому подстановка в имя столбца безопасна.
        command.CommandText = $"""
            SELECT a.name, t.* FROM (
                SELECT app, sum(seconds) AS s, sum(cpu_sum) / sum(seconds), max(cpu_max), sum(cpu_over_{cpuThreshold}),
                       sum(memory_sum) / sum(seconds),
                       sum(gpu_sum) / sum(seconds), max(gpu_max), sum(gpu_over_{gpuThreshold})
                FROM usage WHERE bucket >= $from GROUP BY app) t
            JOIN apps a ON a.id = t.app
            """;
        command.Parameters.AddWithValue("$from", BucketOf(from));
        using var r = command.ExecuteReader();
        var result = new List<AppStats>();
        while (r.Read())
            result.Add(new AppStats(r.GetString(0), r.GetDouble(2), r.GetDouble(3), r.GetDouble(4), r.GetDouble(5),
                r.GetDouble(6), r.GetDouble(7), r.GetDouble(8), r.GetDouble(9)));
        return result;
    }

    public static string KeyOf(string name) => name.ToLowerInvariant();

    public void Dispose() => _db.Dispose();

    private void Execute(string sql)
    {
        using var command = _db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
