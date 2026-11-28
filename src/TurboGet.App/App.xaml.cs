using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using TurboGet.Core.Engine;
using TurboGet.Core.Models;
using Forms = System.Windows.Forms;

namespace TurboGet.App;

public partial class App : Application
{
    private const string MutexName = "TurboGet.SingleInstance.{6C2B1F0E-3B7A-4C1B-9A0D-5E2D8B7A1C44}";
    private const string ShowEventName = "TurboGet.ShowWindow.{6C2B1F0E-3B7A-4C1B-9A0D-5E2D8B7A1C44}";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private Forms.NotifyIcon? _tray;
    private string? _lastCompletedPath;
    private bool _exiting;
    private string? _unavailableDownloadDir;
    private string? _fallbackDownloadDir;
    private readonly Dictionary<Guid, ProgressWindow> _progressWindows = new();
    private readonly Dictionary<string, DownloadInfoDialog> _infoDialogs = new();

    public static new App Current => (App)Application.Current;

    public AppSettings Settings { get; private set; } = null!;
    public DownloadManager Manager { get; private set; } = null!;
    public BrowserBridge? Bridge { get; private set; }
    public bool BridgeRunning { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) => args.SetObserved();

        var procName = Path.GetFileName(Environment.ProcessPath ?? "");
        if (e.Args.Contains("--setup", StringComparer.OrdinalIgnoreCase) ||
            procName.Equals("TurboGet-Setup.exe", StringComparison.OrdinalIgnoreCase))
        {
            var setup = new SetupWindow();
            MainWindow = setup;
            // ShutdownMode is OnExplicitShutdown (the main app lives in the tray), so without this
            // the setup process would stay alive with no window after the installer closes.
            setup.Closed += (_, _) => Shutdown();
            setup.Show();
            return;
        }

        _mutex = new Mutex(true, MutexName, out var isFirst);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        if (!isFirst)
        {
            // Another instance is already running: ask it to show its window and quit.
            try { _showEvent.Set(); } catch { }
            Shutdown();
            return;
        }

        var listener = new Thread(() =>
        {
            while (_showEvent.WaitOne()) Dispatcher.BeginInvoke(new Action(ShowMainWindow));
        }) { IsBackground = true };
        listener.Start();

        Settings = AppSettings.Load();
        try { Directory.CreateDirectory(Settings.DownloadDir); }
        catch
        {
            // Saved folder is on a missing USB/network drive: fall back for this session instead of failing to start.
            _unavailableDownloadDir = Settings.DownloadDir;
            Settings.DownloadDir = _fallbackDownloadDir = new AppSettings().DownloadDir;
            try { Directory.CreateDirectory(Settings.DownloadDir); } catch { }
        }
        Manager = new DownloadManager(Settings);
        Manager.ItemAdded += OnItemAdded;
        Manager.ItemCompleted += OnItemCompleted;
        Manager.ItemFailed += OnItemFailed;

        StartBridge();
        CreateTray();

        var window = new MainWindow();
        MainWindow = window;
        if (e.Args.Contains("--minimized") && Settings.MinimizeToTray) { /* stay in the tray */ }
        else window.Show();
    }

    public void StartBridge()
    {
        Bridge?.Dispose();
        Bridge = new BrowserBridge(Manager, Settings.ServerPort);
        Bridge.PromptRequested += req => Dispatcher.BeginInvoke(new Action(() =>
        {
            ShowMainWindow();
            if (MainWindow is MainWindow mw) mw.ShowAddDialog(req);
        }));
        Bridge.ConfirmRequested += req => Dispatcher.BeginInvoke(new Action(() => ShowInfoDialog(req)));
        BridgeRunning = Bridge.TryStart();
    }

    // ------------------------------------------------------------------ tray

    private void CreateTray()
    {
        Icon icon;
        var res = GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
        icon = res != null ? new Icon(res.Stream) : SystemIcons.Application;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("فتح TurboGet", null, (_, _) => ShowMainWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("استئناف الكل", null, (_, _) => Manager.StartAll());
        menu.Items.Add("إيقاف الكل مؤقتاً", null, (_, _) => Manager.PauseAll());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("خروج", null, (_, _) => ExitApp());
        menu.RightToLeft = Forms.RightToLeft.Yes;

        _tray = new Forms.NotifyIcon { Icon = icon, Text = "TurboGet", Visible = true, ContextMenuStrip = menu };
        _tray.DoubleClick += (_, _) => ShowMainWindow();
        _tray.BalloonTipClicked += (_, _) =>
        {
            if (_lastCompletedPath != null && File.Exists(_lastCompletedPath))
                Process.Start("explorer.exe", $"/select,\"{_lastCompletedPath}\"");
        };
    }

    // ------------------------------------------------------------------ download windows

    /// <summary>File-info window for a download handed over by the browser; one per link.</summary>
    public void ShowInfoDialog(AddRequest req)
    {
        if (_exiting) return;
        var key = DownloadInfoDialog.KeyFor(req);
        if (_infoDialogs.TryGetValue(key, out var open))
        {
            // The browser sent the same link again while its window is still open.
            open.Activate();
            return;
        }
        var dlg = new DownloadInfoDialog(req);
        _infoDialogs[key] = dlg;
        dlg.Closed += (_, _) => _infoDialogs.Remove(key);
        dlg.Show();
    }

    /// <summary>Opens (or brings forward) the progress window of a download.</summary>
    public void ShowProgress(DownloadItem item, bool force = false)
    {
        if (_exiting || (!force && !Settings.ShowProgressWindow)) return;
        if (_progressWindows.TryGetValue(item.Id, out var open))
        {
            open.Show();
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var win = new ProgressWindow(item);
        _progressWindows[item.Id] = win;
        win.Closed += (_, _) => _progressWindows.Remove(item.Id);
        win.Show();
    }

    // Manager events arrive on worker / bridge threads: marshal everything that touches UI or the tray icon.
    private void OnItemAdded(DownloadItem item) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (Settings.ShowProgressWindow && item.Status == DownloadStatus.Queued
            && (item.ScheduledAt == null || item.ScheduledAt <= DateTime.Now))
        {
            ShowProgress(item); // the progress window replaces popping up the main window
            return;
        }
        ShowMainWindow();
        Balloon(2500, "أُضيف تحميل جديد", item.FileName, Forms.ToolTipIcon.Info);
    }));

    private void OnItemCompleted(DownloadItem item) => Dispatcher.BeginInvoke(new Action(() =>
    {
        _lastCompletedPath = item.FullPath;
        if (item.OpenFileWhenDone) TurboGet.App.MainWindow.OpenFile(item);
        if (item.OpenFolderWhenDone) TurboGet.App.MainWindow.ShowInFolder(item);
        if (Settings.ShowCompletedDialog && !_exiting)
        {
            new CompletedDialog(item).Show();
            return;
        }
        Balloon(4000, "اكتمل التحميل", item.FileName, Forms.ToolTipIcon.Info);
    }));

    private void OnItemFailed(DownloadItem item) => Dispatcher.BeginInvoke(new Action(() =>
        Balloon(4000, "فشل التحميل", $"{item.FileName}\n{item.Error}", Forms.ToolTipIcon.Warning)));

    private void Balloon(int ms, string title, string? text, Forms.ToolTipIcon icon)
    {
        if (_tray == null || _exiting) return;
        // ShowBalloonTip throws on empty text.
        try { _tray.ShowBalloonTip(ms, title, string.IsNullOrWhiteSpace(text) ? "TurboGet" : text, icon); }
        catch { }
    }

    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        // Keep the app (and running downloads) alive; report instead of crashing.
        e.Handled = true;
        try
        {
            MessageBox.Show("حدث خطأ غير متوقع:\n" + e.Exception.Message, "TurboGet",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { }
    }

    public void ShowMainWindow()
    {
        if (MainWindow == null) return;
        MainWindow.Show();
        if (MainWindow.WindowState == WindowState.Minimized) MainWindow.WindowState = WindowState.Normal;
        MainWindow.Activate();
        MainWindow.Topmost = true; // bring to front, then release
        MainWindow.Topmost = false;
    }

    public void ExitApp()
    {
        Cleanup();
        Shutdown();
    }

    // Windows logoff/shutdown ends the app without going through ExitApp, so clean up here too:
    // final save of download progress, stop workers, release the port and remove the tray icon.
    protected override void OnExit(ExitEventArgs e)
    {
        Cleanup();
        base.OnExit(e);
    }

    private void Cleanup()
    {
        if (_exiting) return;
        _exiting = true;
        try { _tray?.Dispose(); } catch { }
        try { Bridge?.Dispose(); } catch { }
        try { Manager?.Dispose(); } catch { }
        // Don't persist the session-only fallback folder over the user's real choice.
        if (Settings != null && _unavailableDownloadDir != null && Settings.DownloadDir == _fallbackDownloadDir)
            Settings.DownloadDir = _unavailableDownloadDir;
        try { Settings?.Save(); } catch { }
    }

    public bool IsExiting => _exiting;

    // ------------------------------------------------------------------ startup with Windows

    public static void ApplyStartWithWindows(bool enable, string? customExePath = null)
    {
        try
        {
            var startupDir = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (string.IsNullOrEmpty(startupDir)) return;
            var lnkPath = Path.Combine(startupDir, "TurboGet.lnk");
            if (!enable)
            {
                if (File.Exists(lnkPath)) File.Delete(lnkPath);
                return;
            }

            var exe = customExePath ?? Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "TurboGet.exe");
            var tmpLnk = Path.Combine(Path.GetTempPath(), "TurboGet_startup.lnk");
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            var shell = Activator.CreateInstance(shellType);
            if (shell == null) return;
            var shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { tmpLnk });
            if (shortcut == null) return;
            var scType = shortcut.GetType();
            scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { exe });
            scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { "--minimized" });
            scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory });
            scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            File.Copy(tmpLnk, lnkPath, true);
            File.Delete(tmpLnk);
        }
        catch { /* ignore if blocked */ }
    }
}
