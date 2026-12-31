using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Win32;

[assembly: AssemblyTitle("TXT 合并助手")]
[assembly: AssemblyProduct("TXT 合并助手")]
[assembly: AssemblyVersion("1.0.1.0")]

namespace MergeTxt
{
    internal sealed class Program
    {
        private readonly Window window;
        private readonly Button choose, run, refresh, reveal, cancel;
        private readonly TextBlock status, sample, counts, percentage;
        private readonly ProgressBar bar;
        private Batch publishing;
        private int operationId;
        private readonly ListBox list;
        private readonly Merger merger;
        private readonly Func<Window, string> pick;
        private readonly Func<SaveFileDialog, bool> save;
        private CancellationTokenSource operation;
        private bool closing, committing;
        private string folder, result;
        private bool busy, hasFiles;

        [STAThread]
        private static void Main()
        {
            try
            {
                var app = new Application();
                using (Stream xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
                {
                    var ui = new Program((Window)XamlReader.Load(xaml));
                    app.Run(ui.window);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.GetBaseException().Message, "TXT 合并助手", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private T Find<T>(string name) where T : FrameworkElement
        {
            return (T)window.FindName(name);
        }

        internal Program(Window view, Func<Window, string> pick = null, Func<SaveFileDialog, bool> save = null)
        {
            window = view;
            this.pick = pick ?? FolderPicker.Show;
            this.save = save ?? (dialog => dialog.ShowDialog(window) == true);
            window.Icon = (ImageSource)window.FindResource("Badge");
            string local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (string.IsNullOrEmpty(local) || !Path.IsPathRooted(local))
                local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string history = Path.Combine(local, "MergeTxt", "outputs");
            merger = new Merger(new OutputHistory(history, SaveProgress));
            choose = Find<Button>("Choose");
            run = Find<Button>("Run");
            refresh = Find<Button>("Refresh");
            reveal = Find<Button>("Reveal");
            status = Find<TextBlock>("Status");
            percentage = Find<TextBlock>("Percentage");
            bar = Find<ProgressBar>("Progress");
            counts = Find<TextBlock>("Counts");
            sample = Find<TextBlock>("Sample");
            list = Find<ListBox>("Files");
            cancel = Find<Button>("Cancel");
            cancel.Click += (s, e) => CancelOperation();
            choose.Click += PickFolder;
            refresh.Click += async (s, e) => await ProcessFolder(false);
            run.Click += async (s, e) => await ProcessFolder(true);
            reveal.Click += RevealOutput;
            list.SelectionChanged += (s, e) => Preview(list.SelectedItem as Entry);
            window.KeyDown += async (s, e) =>
            {
                if (e.Key == Key.F5 && !busy && folder != null) await ProcessFolder(false);
            };
            window.Closing += (s, e) =>
            {
                if (!busy) return;
                e.Cancel = true;
                closing = true;
                CancelOperation();
            };
            window.ContentRendered += (s, e) => choose.Focus();
        }

        private async void PickFolder(object sender, RoutedEventArgs e)
        {
            try
            {
                string selected = pick(window);
                if (selected == null) return;
                if (!string.Equals(folder, selected, StringComparison.OrdinalIgnoreCase))
                {
                    ShowList(new Batch(), false);
                    Find<TextBlock>("EmptyText").Text = "请刷新以读取文件列表";
                }
                folder = selected;
                var box = Find<TextBox>("Folder");
                Find<TextBlock>("Placeholder").Visibility = Visibility.Collapsed;
                box.Text = folder;
                box.CaretIndex = folder.Length;
                box.ScrollToEnd();
                refresh.Visibility = Visibility.Visible;
                await ProcessFolder(false);
            }
            catch (Exception ex) { ShowError(ex); }
        }

        private void RevealOutput(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    "/select,\"" + result + "\"");
            }
            catch (Exception ex) { ShowError(ex); }
        }

        private void ShowError(Exception ex)
        {
            MessageBox.Show(window, ex.GetBaseException().Message, window.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void CancelOperation()
        {
            if (operation == null || committing || operation.IsCancellationRequested) return;
            cancel.IsEnabled = false;
            status.Text = "正在取消…";
            operation.Cancel();
        }

        private void ShowProgress(MergeProgress progress)
        {
            if (!busy || progress.OperationId != operationId) return;
            counts.Text = string.Format("已处理 {0}/{1}     成功 {2}     跳过 {3}     剩余 {4}",
                progress.ProcessedFiles, progress.TotalFiles, progress.SucceededFiles,
                progress.SkippedFiles, progress.RemainingFiles);
            counts.Visibility = Visibility.Visible;
            bar.IsIndeterminate = false;
            bar.Value = Math.Max(bar.Value, progress.Percentage);
            percentage.Text = bar.Value + "%";
            percentage.Visibility = Visibility.Visible;
            if (operation.IsCancellationRequested) return;
            switch (progress.Stage)
            {
                case MergeStage.Reading:
                    if (progress.CurrentFileName != null) status.Text = "正在合并 · " + progress.CurrentFileName;
                    break;
                case MergeStage.Verifying: status.Text = "正在校验结果…"; break;
                case MergeStage.Waiting: status.Text = "正在等待其他程序完成保存…"; break;
                case MergeStage.Saving: status.Text = "正在保存结果…"; break;
            }
        }

        private void SaveProgress(SaveStep step)
        {
            if (publishing == null) return; // During scan and destination selection keep the current status.
            // Synchronous delivery prevents stale progress and orders cancellation before the move.
            window.Dispatcher.Invoke(() =>
            {
                if (operation.IsCancellationRequested) return;
                var stage = MergeStage.Verifying;
                if (step == SaveStep.Waiting) stage = MergeStage.Waiting;
                if (step == SaveStep.Committing)
                {
                    committing = true;
                    cancel.IsEnabled = false;
                    stage = MergeStage.Saving;
                }
                ShowProgress(new MergeProgress(operationId, publishing, null, stage));
            });
        }

        private void SetBusy(bool value)
        {
            busy = value;
            committing = false;
            cancel.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            cancel.IsEnabled = value;
            choose.IsEnabled = refresh.IsEnabled = !value;
            run.IsEnabled = !value && hasFiles;
            if (value)
            {
                bar.Visibility = Visibility.Visible;
                bar.Value = 0;
                bar.IsIndeterminate = true;
                percentage.Visibility = Visibility.Collapsed;
                percentage.Text = "";
            }
            else if (bar.IsIndeterminate) bar.Visibility = Visibility.Collapsed;
        }

        private void Preview(Entry entry)
        {
            if (entry != null && !entry.Failed)
                sample.Text = Merger.Header(entry.Number, entry.Name);
        }

        private void ShowList(Batch batch, bool finished)
        {
            hasFiles = batch.Files.Count > 0;
            Find<TextBlock>("ListTitle").Text = finished ? "合并明细" : "合并顺序";
            Find<TextBlock>("Count").Text = batch.Files.Count.ToString();
            Find<TextBlock>("Scope").Text = batch.Previous == 0 ? "仅当前文件夹" :
                "仅当前文件夹 · 已排除 " + batch.Previous + " 个旧结果";
            Find<Grid>("Empty").Visibility = hasFiles ? Visibility.Collapsed : Visibility.Visible;
            Find<TextBlock>("EmptyText").Text = batch.Previous > 0 ? "除旧结果外，没有找到其他 TXT 文件" : "当前文件夹中没有 TXT 文件";
            list.Visibility = hasFiles ? Visibility.Visible : Visibility.Collapsed;
            // Take a snapshot for the preview. The worker updates the original entries.
            var rows = finished ? batch.Files.OrderByDescending(f => f.Failed).ToList()
                                : batch.Files.Select(f => new Entry(f.PathName, f.Number)).ToList();
            list.ItemsSource = rows;
            if (hasFiles) list.ScrollIntoView(rows[0]);
            sample.Text = Merger.Header(1, "第1章.txt");
            Preview(rows.FirstOrDefault(f => !f.Failed));
        }

        private SaveFileDialog SaveDialog()
        {
            return new SaveFileDialog
            {
                Title = "保存合并后的 TXT 文件",
                InitialDirectory = folder,
                FileName = "合并结果.txt",
                DefaultExt = ".txt",
                Filter = "文本文档 (*.txt)|*.txt",
                AddExtension = true,
                CheckPathExists = true,
                OverwritePrompt = false,
                RestoreDirectory = true
            };
        }

        private bool ConfirmPartialReplacement(Batch batch)
        {
            var dialog = new Window
            {
                Owner = window, Title = "部分文件合并失败", Width = 448,
                SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false, FontFamily = window.FontFamily, FontSize = 14
            };
            var content = new StackPanel { Margin = new Thickness(22) };
            content.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = string.Format("本次共处理 {0} 个文件，成功 {1} 个，跳过 {2} 个。\n\n" +
                    "继续保存将用不完整的合并结果替换以下文件。\n{3}",
                    batch.Files.Count, batch.Written, batch.Skipped, result)
            });
            var actions = new StackPanel { Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
            var keep = new Button { Content = "保留原文件", IsDefault = true, IsCancel = true,
                MinWidth = 112, Height = 36 };
            var replace = new Button { Content = "继续替换", MinWidth = 112, Height = 36,
                Margin = new Thickness(10, 0, 0, 0) };
            replace.Click += (s, e) => dialog.DialogResult = true;
            actions.Children.Add(keep);
            actions.Children.Add(replace);
            content.Children.Add(actions);
            dialog.Content = content;
            dialog.ContentRendered += (s, e) => keep.Focus();
            return dialog.ShowDialog() == true;
        }

        private async Task ProcessFolder(bool write)
        {
            if (busy || folder == null) return;
            operation = new CancellationTokenSource();
            int id = ++operationId;
            counts.Visibility = Visibility.Collapsed;
            SetBusy(true);
            reveal.Visibility = Visibility.Collapsed;
            status.Foreground = (Brush)window.FindResource("Muted");
            status.Text = "正在读取文件列表…";
            var token = operation.Token;
            bool scanned = false;
            Batch batch = null;
            try
            {
                batch = await Task.Run(() => merger.Scan(folder, token, count =>
                    window.Dispatcher.Invoke(() =>
                    {
                        if (!token.IsCancellationRequested && id == operationId)
                            status.Text = "正在扫描 · 已发现 " + count + " 个 TXT 文件";
                    })));
                token.ThrowIfCancellationRequested();
                ShowList(batch, false);
                scanned = true;
                status.Text = hasFiles ? "运行时选择保存位置，输出编码为 UTF-8。" : "可选择其他文件夹，或添加 TXT 文件后刷新。";
                if (!hasFiles || !write) return;

                var dialog = SaveDialog();
                Destination destination;
                while (true)
                {
                    cancel.IsEnabled = false;
                    status.Text = "请选择保存位置。";
                    if (!save(dialog))
                    {
                        status.Text = "已取消保存，未写入结果。";
                        return;
                    }
                    cancel.IsEnabled = true;
                    status.Text = "正在检查保存位置…";
                    string target = dialog.FileName;
                    try { destination = await Task.Run(() => merger.CheckDestination(target, token)); }
                    catch (IOException ex) { token.ThrowIfCancellationRequested(); ShowError(ex); continue; }
                    token.ThrowIfCancellationRequested();
                    cancel.IsEnabled = false;
                    if (!destination.Replace || MessageBox.Show(window, "要替换之前的合并结果吗？\n\n" + target, window.Title,
                        MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                    {
                        result = target;
                        break;
                    }
                }

                cancel.IsEnabled = true;
                ShowProgress(new MergeProgress(id, batch, batch.Files[0].Name));
                using (var pending = await Task.Run(() => merger.Prepare(batch, destination, token,
                    p => window.Dispatcher.Invoke(() => ShowProgress(p)), id, 100)))
                {
                    ShowList(batch, true);
                    token.ThrowIfCancellationRequested();
                    cancel.IsEnabled = false;
                    bool partialApproved = pending.RequiresConfirmation && ConfirmPartialReplacement(batch);
                    if (pending.RequiresConfirmation && !partialApproved)
                    {
                        status.Foreground = Brushes.SaddleBrown;
                        status.Text = "已保留原文件，未保存本次结果。跳过 " + batch.Skipped + " 个文件，问题文件已置顶。";
                        return;
                    }
                    cancel.IsEnabled = true;
                    publishing = batch;
                    ShowProgress(new MergeProgress(id, batch, null, MergeStage.Verifying));
                    await Task.Run(() => pending.Commit(token, partialApproved));
                }
                status.Text = string.Format("成功合并 {0} 个文件，跳过 {1} 个。", batch.Written, batch.Skipped);
                status.Foreground = batch.Skipped > 0 ? Brushes.SaddleBrown : (Brush)window.FindResource("Green");
                if (batch.Written == 0)
                {
                    status.Text = "全部 " + batch.Skipped + " 个文件均已跳过，未写入结果。";
                    return;
                }
                ShowProgress(new MergeProgress(id, batch, null, MergeStage.Completed));
                if (batch.Skipped > 0) status.Text += " 问题文件已置顶。";
                Find<TextBlock>("Result").Text = "打开所在文件夹 · " + Path.GetFileName(result);
                reveal.ToolTip = result;
                reveal.Visibility = Visibility.Visible;
                if (!batch.HistorySaved)
                    MessageBox.Show(window, "合并结果已保存，但未能记录文件信息。下次合并前，请将结果移出源文件夹。",
                        window.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (OperationCanceledException)
            {
                if (counts.Visibility == Visibility.Visible) ShowProgress(new MergeProgress(id, batch, null));
                status.Text = scanned ? "已取消合并，未保存本次结果。" : "已取消扫描，可刷新后重试。";
            }
            catch (Exception ex)
            {
                bool historyError = ex is HistoryException;
                if (!scanned)
                {
                    ShowList(new Batch(), false);
                    Find<TextBlock>("EmptyText").Text = historyError ? "历史记录异常，已停止扫描" : "无法读取文件夹，请重新选择";
                }
                if (counts.Visibility == Visibility.Visible) ShowProgress(new MergeProgress(id, batch, null));
                status.Text = historyError ? "未保存结果。请检查历史记录，恢复后按 F5 刷新。" :
                    "操作未完成，请检查文件路径和访问权限。";
                ShowError(ex);
            }
            finally
            {
                publishing = null;
                operation.Dispose();
                operation = null;
                SetBusy(false);
                if (closing) window.Close();
            }
        }
    }
}
