using System;
using System.IO;
using System.Windows;
using TurboGet.Core.Models;
using Forms = System.Windows.Forms;

namespace TurboGet.App;

public partial class SettingsDialog : Window
{
    public SettingsDialog()
    {
        InitializeComponent();
        var s = App.Current.Settings;
        DirBox.Text = s.DownloadDir;
        CategorizeCheck.IsChecked = s.CategorizeFiles;
        ConnectionsBox.Text = s.Connections.ToString();
        MaxConcurrentBox.Text = s.MaxConcurrent.ToString();
        SpeedLimitBox.Text = s.SpeedLimitKBps.ToString();
        ScheduleCheck.IsChecked = s.ScheduleEnabled;
        SchedStartBox.Text = s.ScheduleStart;
        SchedEndBox.Text = s.ScheduleEnd;
        MinimizeTrayCheck.IsChecked = s.MinimizeToTray;
        StartupCheck.IsChecked = s.StartWithWindows;
        AskCheck.IsChecked = s.AskBeforeDownload;
        ProgressWindowCheck.IsChecked = s.ShowProgressWindow;
        CompletedCheck.IsChecked = s.ShowCompletedDialog;
        PortBox.Text = s.ServerPort.ToString();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog { SelectedPath = DirBox.Text };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
            DirBox.Text = dlg.SelectedPath;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        // Validate before touching the live settings object, so a rejected form changes nothing.
        if (!AppSettings.TryParseClock(SchedStartBox.Text, out var schedStart) ||
            !AppSettings.TryParseClock(SchedEndBox.Text, out var schedEnd))
        {
            MessageBox.Show(this, "صيغة وقت الجدولة غير صحيحة. استخدم الصيغة HH:mm مثل 02:30", "TurboGet",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var s = App.Current.Settings;
        var oldPort = s.ServerPort;

        if (!string.IsNullOrWhiteSpace(DirBox.Text))
        {
            s.DownloadDir = DirBox.Text.Trim();
            try { Directory.CreateDirectory(s.DownloadDir); } catch { }
        }
        s.CategorizeFiles = CategorizeCheck.IsChecked == true;

        if (int.TryParse(ConnectionsBox.Text, out var c)) s.Connections = Math.Clamp(c, 1, 32);
        if (int.TryParse(MaxConcurrentBox.Text, out var m)) s.MaxConcurrent = Math.Clamp(m, 1, 16);
        if (int.TryParse(SpeedLimitBox.Text, out var spd)) s.SpeedLimitKBps = Math.Max(0, spd);

        s.ScheduleEnabled = ScheduleCheck.IsChecked == true;
        s.ScheduleStart = schedStart.ToString(@"hh\:mm");
        s.ScheduleEnd = schedEnd.ToString(@"hh\:mm");

        s.MinimizeToTray = MinimizeTrayCheck.IsChecked == true;
        s.StartWithWindows = StartupCheck.IsChecked == true;
        s.AskBeforeDownload = AskCheck.IsChecked == true;
        s.ShowProgressWindow = ProgressWindowCheck.IsChecked == true;
        s.ShowCompletedDialog = CompletedCheck.IsChecked == true;
        App.ApplyStartWithWindows(s.StartWithWindows);

        if (int.TryParse(PortBox.Text, out var p) && p is >= 1024 and <= 65535)
            s.ServerPort = p;

        try { s.Save(); }
        catch (Exception ex)
        {
            MessageBox.Show(this, "تعذّر حفظ الإعدادات على القرص:\n" + ex.Message, "TurboGet",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        App.Current.Manager.ApplySettings();
        App.Current.Manager.Tick();
        if (s.ServerPort != oldPort) App.Current.StartBridge();

        DialogResult = true;
    }
}
