using System.IO;
using System.Windows;
using Forms = System.Windows.Forms;

namespace ProcessLogger;

/// <summary>
/// Живёт в трее и пишет историю, даже когда окно закрыто.
/// Параметр запуска «--data папка» задаёт другое место для базы.
/// </summary>
public partial class App : Application
{
    private EventWaitHandle? _showRequest;
    private UsageRecorder? _recorder;
    private Forms.NotifyIcon? _tray;
    private MainWindow? _window;
    private bool _exiting, _trayHintShown;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Две копии записывали бы нагрузку дважды, поэтому вторая лишь открывает окно первой.
        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ProcessLogger.Show", out bool isFirst);
        if (!isFirst)
        {
            _showRequest.Set();
            Shutdown();
            return;
        }

        string data = e.Args is ["--data", var path]
            ? path
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ProcessLogger");
        try
        {
            _recorder = new UsageRecorder(new UsageStore(data));
        }
        catch (Exception error)
        {
            MessageBox.Show($"Не удалось открыть историю в папке {data}:\n{error.Message}", "ProcessLogger",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => ShowWindow());
        menu.Items.Add("Выход", null, (_, _) =>
        {
            _exiting = true;
            Shutdown();
        });
        _tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "ProcessLogger — идёт запись",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowWindow();

        _window = new MainWindow(_recorder);
        _window.Closing += (_, args) =>
        {
            if (_exiting) return;
            args.Cancel = true;
            _window.Hide();
            if (_trayHintShown) return;
            _trayHintShown = true;
            _tray.ShowBalloonTip(5000, "ProcessLogger", "Запись продолжается. Выйти можно через значок в трее.",
                Forms.ToolTipIcon.Info);
        };
        ThreadPool.RegisterWaitForSingleObject(_showRequest,
            (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);
        ShowWindow();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _exiting = true;
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _recorder?.Dispose(); // дописывает накопленное с последней записи
        _showRequest?.Dispose();
        base.OnExit(e);
    }

    private void ShowWindow()
    {
        if (_window == null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }
}
