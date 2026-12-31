using System;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using MergeTxt;

internal static class WindowTests
{
    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void WaitFor(Func<bool> completed)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!completed())
        {
            if (watch.ElapsedMilliseconds > 15000) throw new TimeoutException("Window did not recover");
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            Thread.Sleep(1);
        }
    }

    public static void Run(string root, Action<bool, string> check)
    {
        Window view;
        using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
            view = (Window)XamlReader.Load(xaml);
        var cancel = (Button)view.FindName("Cancel");
        check(cancel != null && cancel.Visibility == Visibility.Collapsed, "Idle window hides Cancel");
        string input = Directory.CreateDirectory(Path.Combine(root, "ui")).FullName;
        string output = Path.Combine(root, "ui-output.txt");
        File.WriteAllText(Path.Combine(input, "1.txt"), new string('a', 4 * 1024 * 1024));
        var original = SynchronizationContext.Current;
        string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        try
        {
            Environment.SetEnvironmentVariable("LOCALAPPDATA", root);
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            new Program(view, w => input, d => { d.FileName = output; return true; });
            var choose = (Button)view.FindName("Choose");
            var run = (Button)view.FindName("Run");
            var status = (TextBlock)view.FindName("Status");
            var list = (ListBox)view.FindName("Files");
            var percentage = (TextBlock)view.FindName("Percentage");
            var bar = (ProgressBar)view.FindName("Progress");
            check(percentage != null, "Progress includes a percentage");
            var counts = (TextBlock)view.FindName("Counts");
            check(counts != null, "Progress shows file counts");
            // Observe transitions synchronously, even if the worker completes before the next dispatcher turn.
            bool stopScan = true, stopMerge = false, sawCommit = false, closeScan = false;
            int attempts = 0;
            DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))
                .AddValueChanged(status, (s, e) =>
                {
                    if (status.Text.StartsWith("正在读取文件列表"))
                    {
                        if (closeScan) view.Close();
                        else if (stopScan) Click(cancel);
                    }
                    if (stopMerge && status.Text.StartsWith("正在合并") && attempts < 10)
                    {
                        if (!cancel.IsEnabled || choose.IsEnabled || run.IsEnabled) throw new Exception("Busy buttons");
                        attempts++;
                        Click(cancel);
                        Click(cancel);
                        if (cancel.IsEnabled) throw new Exception("Cancel still enabled");
                    }
                    if (status.Text.StartsWith("正在保存结果"))
                    {
                        sawCommit = !cancel.IsEnabled && percentage.Text != "100%" && bar.Value < 100;
                        Click(cancel);
                    }
                });
            Click(choose);
            stopScan = false;
            WaitFor(() => choose.IsEnabled);
            check(status.Text.Contains("已取消扫描") && !run.IsEnabled, "Cancel initial scan and allow refresh");
            Click((Button)view.FindName("Refresh"));
            WaitFor(() => choose.IsEnabled);
            stopMerge = true;
            for (int i = 1; i <= 10; i++)
            {
                Click(run);
                WaitFor(() => choose.IsEnabled);
                if (percentage.Text == "100%" || bar.Value >= 100) throw new Exception("Early completion");
                check(counts.Text.Contains("0/1") && counts.Text.Contains("剩余 1"), "Cancelled counts " + i);
                check(run.IsEnabled && list.Items.Count == 1 && status.Text.Contains("已取消合并") &&
                    !File.Exists(output) && Directory.GetFiles(root, ".merge-*.tmp").Length == 0,
                    "Cancel preserves preview, removes temp and allows retry " + i);
            }
            stopMerge = false;
            Click(run);
            WaitFor(() => choose.IsEnabled);
            check(counts.Text.Contains("1/1") && counts.Text.Contains("成功 1") && counts.Text.Contains("剩余 0"),
                "Final window counts");
            check(percentage.Text == "100%" && !bar.IsIndeterminate && bar.Value == 100, "Only successful save reaches 100%");
            check(sawCommit && attempts == 10, "Final commit disables and ignores cancel");
            check(run.IsEnabled && File.Exists(output) && status.Text.Contains("成功合并") &&
                cancel.Visibility == Visibility.Collapsed, "Retry saves after ten cancellations");
            bool closed = false;
            view.Closed += (s, e) => closed = true;
            closeScan = true;
            Click(run);
            WaitFor(() => closed);
            check(status.Text.Contains("已取消扫描"), "Close requests cancellation and exits after cleanup");
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(original);
            Environment.SetEnvironmentVariable("LOCALAPPDATA", local);
        }
    }
}
