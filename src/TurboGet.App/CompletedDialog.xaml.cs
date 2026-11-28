using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using TurboGet.Core.Engine;
using TurboGet.Core.Models;

namespace TurboGet.App;

/// <summary>Shown when a download finishes: open it, open it with another program, or show it in its folder.</summary>
public partial class CompletedDialog : Window
{
    private readonly DownloadItem _item;

    public CompletedDialog(DownloadItem item)
    {
        InitializeComponent();
        _item = item;
        TypeIcon.Source = FileIcons.ForFileName(item.FileName);
        var bytes = item.TotalBytes > 0 ? item.TotalBytes : TryLength(item.FullPath);
        SizeText.Text = bytes > 0 ? $"{FileUtil.FormatSize(bytes)}  ({bytes:N0} bytes)" : item.FileName;
        UrlBox.Text = item.Url;
        PathBox.Text = item.FullPath;
        Closed += (_, _) =>
        {
            if (DontShowCheck.IsChecked != true) return;
            var s = App.Current.Settings;
            s.ShowCompletedDialog = false;
            try { s.Save(); } catch { /* applied for this session; saved again on exit */ }
        };
    }

    private static long TryLength(string path)
    {
        try { return new FileInfo(path).Length; } catch { return -1; }
    }

    private bool EnsureExists()
    {
        if (File.Exists(_item.FullPath)) return true;
        ErrorText.Text = "الملف غير موجود: ربما نُقل أو حُذف.";
        ErrorText.Visibility = Visibility.Visible;
        return false;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureExists()) return;
        MainWindow.OpenFile(_item);
        Close();
    }

    private void OpenWith_Click(object sender, RoutedEventArgs e)
    {
        if (!EnsureExists()) return;
        try
        {
            // Windows' own "Open with" chooser.
            Process.Start(new ProcessStartInfo(_item.FullPath) { UseShellExecute = true, Verb = "openas" });
            Close();
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }

    private void Folder_Click(object sender, RoutedEventArgs e)
    {
        MainWindow.ShowInFolder(_item);
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
