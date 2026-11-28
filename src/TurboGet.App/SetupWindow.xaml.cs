using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using System.Windows;
using TurboGet.Core.Models;

namespace TurboGet.App;

public partial class SetupWindow : Window
{
    private readonly string _targetDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs",
        "TurboGet");

    public SetupWindow()
    {
        InitializeComponent();
        InstallPathText.Text = _targetDir;
        UninstallBtn.Visibility = Directory.Exists(_targetDir) ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        InstallBtn.IsEnabled = false;
        UninstallBtn.IsEnabled = false;

        bool makeShortcuts = ChkShortcuts.IsChecked == true;
        bool copyExtension = ChkExtension.IsChecked == true;
        bool installCert = ChkCert.IsChecked == true;
        bool startWithWin = ChkStartup.IsChecked == true;

        try
        {
            var sourceDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (installCert)
            {
                StatusLabel.Text = "جارٍ تثبيت شهادة التوقيع الرقمي الموثوقة…";
                await Task.Run(() => TryInstallCertificate(sourceDir));
            }

            StatusLabel.Text = "جارٍ إغلاق أي نسخة سابقة قيد التشغيل…";
            await Task.Run(StopRunningInstances);

            // If we are running from a folder other than _targetDir, copy all files cleanly
            if (!string.Equals(sourceDir, _targetDir, StringComparison.OrdinalIgnoreCase))
            {
                var allFiles = Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories)
                    .Where(f => !Path.GetFileName(f).Equals("TurboGet-Setup.exe", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                int total = Math.Max(1, allFiles.Count);
                int done = 0;

                await Task.Run(() =>
                {
                    Directory.CreateDirectory(_targetDir);
                    foreach (var srcFile in allFiles)
                    {
                        var rel = Path.GetRelativePath(sourceDir, srcFile);
                        var dstFile = Path.Combine(_targetDir, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
                        File.Copy(srcFile, dstFile, true);
                        var cur = ++done;
                        var pct = cur * 100.0 / total;
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            SetupProgress.Value = pct;
                            PercentLabel.Text = $"{pct:0}%";
                            StatusLabel.Text = $"جارٍ نسخ ملفات البرنامج… ({cur} / {total})";
                        }));
                    }
                });
            }
            else
            {
                SetupProgress.Value = 100;
                PercentLabel.Text = "100%";
            }

            if (copyExtension)
            {
                StatusLabel.Text = "جارٍ نسخ إضافة المتصفح إلى سطح المكتب…";
                await Task.Run(() => CopyExtensionToDesktop(Path.Combine(_targetDir, "extension")));
            }

            var installedExe = Path.Combine(_targetDir, "TurboGet.exe");
            if (makeShortcuts && File.Exists(installedExe))
            {
                StatusLabel.Text = "جارٍ إنشاء اختصارات سطح المكتب وقائمة ابدأ…";
                await Task.Run(() =>
                {
                    CreateShortcutSafe(installedExe, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "TurboGet.lnk"));
                    CreateShortcutSafe(installedExe, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "TurboGet.lnk"));
                });
            }

            // Configure default settings (16 connections + StartWithWindows)
            var settings = AppSettings.Load();
            settings.Connections = 16;
            settings.StartWithWindows = startWithWin;
            settings.Save();
            App.ApplyStartWithWindows(startWithWin, installedExe);

            SetupProgress.Value = 100;
            PercentLabel.Text = "100%";
            StatusLabel.Text = "✓ اكتمل تثبيت TurboGet بنجاح! جارٍ تشغيل البرنامج…";

            await Task.Delay(700);
            if (File.Exists(installedExe))
            {
                Process.Start(new ProcessStartInfo(installedExe)
                {
                    WorkingDirectory = _targetDir,
                    UseShellExecute = true
                });
            }
            Close();
        }
        catch (Exception ex)
        {
            StatusLabel.Text = "حدث خطأ أثناء التثبيت: " + ex.Message;
            InstallBtn.IsEnabled = true;
            UninstallBtn.IsEnabled = true;
        }
    }

    private async void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("هل تريد إلغاء تثبيت TurboGet وحذف اختصاراته من هذا الجهاز؟",
                "إلغاء تثبيت TurboGet", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        InstallBtn.IsEnabled = false;
        UninstallBtn.IsEnabled = false;
        StatusLabel.Text = "جارٍ إلغاء تثبيت البرنامج…";

        await Task.Run(() =>
        {
            StopRunningInstances();
            App.ApplyStartWithWindows(false);

            var deskLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "TurboGet.lnk");
            var progLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "TurboGet.lnk");
            try { if (File.Exists(deskLnk)) File.Delete(deskLnk); } catch { }
            try { if (File.Exists(progLnk)) File.Delete(progLnk); } catch { }

            var sourceDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(sourceDir, _targetDir, StringComparison.OrdinalIgnoreCase) && Directory.Exists(_targetDir))
            {
                try { Directory.Delete(_targetDir, true); } catch { }
            }
        });

        SetupProgress.Value = 100;
        StatusLabel.Text = "✓ تم إلغاء تثبيت البرنامج بنجاح.";
        UninstallBtn.Visibility = Visibility.Collapsed;
        InstallBtn.IsEnabled = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private static void StopRunningInstances()
    {
        var myPid = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName("TurboGet"))
        {
            try
            {
                if (p.Id == myPid) continue;
                p.Kill();
                p.WaitForExit(3000);
            }
            catch { }
        }
    }

    private static void TryInstallCertificate(string sourceDir)
    {
        var cerPath = Path.Combine(sourceDir, "TurboGet-Certificate.cer");
        if (!File.Exists(cerPath)) return;
        try
        {
            using var cert = new X509Certificate2(File.ReadAllBytes(cerPath));
            foreach (var storeName in new[] { StoreName.TrustedPublisher, StoreName.Root })
            {
                try
                {
                    using var store = new X509Store(storeName, StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadWrite);
                    if (!store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, false).OfType<X509Certificate2>().Any())
                    {
                        store.Add(cert);
                    }
                }
                catch { /* user cancelled cert dialog or policy restricted */ }
            }
        }
        catch { }
    }

    private static void CopyExtensionToDesktop(string extSrc)
    {
        if (!Directory.Exists(extSrc)) return;
        var deskExt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "TurboGet-Extension");
        Directory.CreateDirectory(deskExt);
        foreach (var file in Directory.GetFiles(extSrc, "*", SearchOption.AllDirectories))
        {
            try
            {
                var rel = Path.GetRelativePath(extSrc, file);
                var dst = Path.Combine(deskExt, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(file, dst, true);
            }
            catch { }
        }
    }

    private static void CreateShortcutSafe(string targetExe, string finalLnkPath)
    {
        try
        {
            var tmpLnk = Path.Combine(Path.GetTempPath(), $"TurboGet_{Guid.NewGuid():N}.lnk");
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;
            var shell = Activator.CreateInstance(shellType);
            if (shell == null) return;
            var shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { tmpLnk });
            if (shortcut == null) return;
            var scType = shortcut.GetType();
            scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetExe });
            scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { Path.GetDirectoryName(targetExe)! });
            scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { "TurboGet Download Manager" });
            scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);

            Directory.CreateDirectory(Path.GetDirectoryName(finalLnkPath)!);
            File.Copy(tmpLnk, finalLnkPath, true);
            File.Delete(tmpLnk);
        }
        catch { }
    }
}
