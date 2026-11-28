using System;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace TurboGet.App;

public partial class BrowserGuideDialog : Window
{
    private readonly string _extPath;

    public BrowserGuideDialog()
    {
        InitializeComponent();
        _extPath = FindExtensionFolder();
        PathBox.Text = _extPath;
    }

    private static string FindExtensionFolder()
    {
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        foreach (var root in new[] { exeDir, AppContext.BaseDirectory })
        {
            var candidate = Path.Combine(root, "extension");
            if (Directory.Exists(candidate)) return candidate;

            var dir = new DirectoryInfo(root);
            for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
            {
                var p = Path.Combine(dir.FullName, "extension");
                if (Directory.Exists(p)) return p;
            }
        }
        return Path.Combine(exeDir, "extension");
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_extPath); } catch { }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Directory.Exists(_extPath))
                Process.Start("explorer.exe", $"/select,\"{_extPath}\"");
        }
        catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
