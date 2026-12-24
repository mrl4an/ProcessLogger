using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Threading;

namespace ProcessLogger;

public partial class MainWindow : Window
{
    private sealed record PeriodOption(string Label, Func<DateTimeOffset> From);

    private static readonly TimeSpan MinRefresh = TimeSpan.FromSeconds(5);

    private readonly UsageRecorder _recorder;
    private readonly ObservableCollection<AppRow> _rows = [];
    private readonly Dictionary<string, AppRow> _rowsByName = [];
    private readonly ListCollectionView _view;
    private readonly DispatcherTimer _timer = new() { Interval = MinRefresh };
    private bool _loading, _reloadAgain;

    public MainWindow(UsageRecorder recorder)
    {
        _recorder = recorder;
        _view = new ListCollectionView(_rows);
        InitializeComponent();
        // Без этого WPF форматирует числа по-американски независимо от настроек Windows.
        Language = XmlLanguage.GetLanguage(CultureInfo.CurrentCulture.IetfLanguageTag);

        _view.Filter = MatchesFilter;
        Grid.ItemsSource = _view;
        SortBy(CpuAverageColumn, ListSortDirection.Descending);

        CpuThreshold.ItemsSource = Usage.CpuThresholds;
        CpuThreshold.SelectedItem = 5;
        GpuThreshold.ItemsSource = Usage.GpuThresholds;
        GpuThreshold.SelectedItem = 25;
        Period.ItemsSource = new PeriodOption[]
        {
            new("Последний час", () => DateTimeOffset.Now.AddHours(-1)),
            new("Сегодня", () => new DateTimeOffset(DateTime.Today)),
            new("7 дней", () => DateTimeOffset.Now.AddDays(-7)),
            new("30 дней", () => DateTimeOffset.Now.AddDays(-30)),
        };
        Period.SelectedIndex = 1;

        _timer.Tick += (_, _) => Reload();
        // Скрытому окну обновляться незачем: запись идёт отдельно от него.
        IsVisibleChanged += (_, _) => UpdateTimer();
        StateChanged += (_, _) => UpdateTimer();
    }

    private void UpdateTimer()
    {
        _timer.IsEnabled = IsVisible && WindowState != WindowState.Minimized;
        if (_timer.IsEnabled) Reload();
    }

    private async void Reload()
    {
        if (Period.SelectedItem is not PeriodOption period
            || CpuThreshold.SelectedItem is not int cpu
            || GpuThreshold.SelectedItem is not int gpu) return;
        if (_loading)
        {
            _reloadAgain = true;
            return;
        }

        _loading = true;
        try
        {
            do
            {
                _reloadAgain = false;
                (period, cpu, gpu) = ((PeriodOption)Period.SelectedItem, (int)CpuThreshold.SelectedItem, (int)GpuThreshold.SelectedItem);
                var from = period.From();
                var watch = Stopwatch.StartNew();
                Show(await Task.Run(() => _recorder.Query(from, cpu, gpu)));
                // Длинная история читается дольше — обновляем реже, чтобы не грузить ПК.
                _timer.Interval = TimeSpan.FromTicks(Math.Max(MinRefresh.Ticks, watch.Elapsed.Ticks * 50));
            } while (_reloadAgain);
        }
        catch (Exception e)
        {
            Summary.Text = $"Не удалось прочитать историю: {e.Message}";
        }
        finally
        {
            _loading = false;
        }
    }

    private void Show(List<AppStats> stats)
    {
        // Строки переиспользуем, чтобы при обновлении не сбрасывалось выделение.
        var names = stats.Select(s => s.Name).ToHashSet();
        foreach (var gone in _rowsByName.Keys.Where(n => !names.Contains(n)).ToList())
        {
            _rowsByName.Remove(gone, out var row);
            _rows.Remove(row!);
        }
        foreach (var s in stats)
        {
            if (_rowsByName.TryGetValue(s.Name, out var row)) row.Stats = s;
            else _rows.Add(_rowsByName[s.Name] = new AppRow(s));
        }
        _view.Refresh();
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        if (_recorder.Failure is { } failure)
        {
            Summary.Text = $"Запись остановлена: {failure.Message}";
            return;
        }
        if (_rows.Count == 0) return;
        // Процесс System работает всегда, поэтому самое долгое время — это время наблюдения.
        Summary.Text = $"Записано за период: {AppStats.Duration(_rows.Max(r => r.Stats.Seconds))}   ·   " +
                       $"Показано приложений: {_view.Count} из {_rows.Count}";
    }

    private bool MatchesFilter(object item)
    {
        var stats = ((AppRow)item).Stats;
        return stats.Name.Contains(Search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)
            && (OnlyHigh.IsChecked != true || stats.CpuHighSeconds > 0 || stats.GpuHighSeconds > 0);
    }

    private void Query_Changed(object sender, SelectionChangedEventArgs e) => Reload();

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        _view.Refresh();
        UpdateSummary();
    }

    private void Grid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        // Числа при первом клике интереснее видеть от больших к меньшим, имена — по алфавиту.
        var first = e.Column.SortMemberPath == nameof(AppStats.Name)
            ? ListSortDirection.Ascending
            : ListSortDirection.Descending;
        var opposite = first == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
        SortBy(e.Column, e.Column.SortDirection == first ? opposite : first);
    }

    private void SortBy(DataGridColumn column, ListSortDirection direction)
    {
        _view.CustomSort = new StatsComparer(column.SortMemberPath, direction);
        foreach (var c in Grid.Columns) c.SortDirection = null;
        column.SortDirection = direction;
    }

    private sealed class StatsComparer(string property, ListSortDirection direction) : IComparer
    {
        private readonly Func<AppStats, IComparable> _value = property switch
        {
            nameof(AppStats.Seconds) => s => s.Seconds,
            nameof(AppStats.CpuAverage) => s => s.CpuAverage,
            nameof(AppStats.CpuMax) => s => s.CpuMax,
            nameof(AppStats.CpuHighSeconds) => s => s.CpuHighSeconds,
            nameof(AppStats.MemoryAverageMb) => s => s.MemoryAverageMb,
            nameof(AppStats.GpuAverage) => s => s.GpuAverage,
            nameof(AppStats.GpuHighSeconds) => s => s.GpuHighSeconds,
            _ => s => s.Name,
        };

        public int Compare(object? x, object? y)
        {
            var (a, b) = (((AppRow)x!).Stats, ((AppRow)y!).Stats);
            int order = _value(a).CompareTo(_value(b));
            if (direction == ListSortDirection.Descending) order = -order;
            // При равных значениях порядок постоянный, иначе строки прыгали бы.
            return order != 0 ? order : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        }
    }
}

public sealed class AppRow(AppStats stats) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public AppStats Stats
    {
        get;
        set
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Stats)));
        }
    } = stats;
}
