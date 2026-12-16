using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using LodStudio.Engine;
using LodStudio.Services;
using Microsoft.Win32;

namespace LodStudio.Views
{
    public partial class WorkshopWindow : Window
    {
        private readonly ObservableCollection<InputRow> inputs = new ObservableCollection<InputRow>();
        private BatchPlan plan;
        private BatchOutcome outcome;
        private CancellationTokenSource active;
        private IDisposable handoff;
        private readonly List<string> pending = new List<string>();
        private bool closing;

        public WorkshopWindow()
        {
            InitializeComponent();
            Inputs.ItemsSource = inputs;
            RefreshControls();
        }

        internal void WatchForImports()
        {
            handoff = SingleInstance.StartHandoffWatcher(paths =>
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (active == null) ApplyCliPaths(paths);
                    else pending.AddRange(paths);
                })));
        }

        internal void ApplyCliPaths(IEnumerable<string> paths)
        {
            int rejected = 0;
            int added = 0;
            foreach (string path in paths)
            {
                var task = TaskRef.FromPath(path);
                if (task == null) { rejected++; continue; }
                if (inputs.Any(i => FileUtil.Normalize(i.Path).Equals(FileUtil.Normalize(task.Path), StringComparison.OrdinalIgnoreCase))) continue;
                inputs.Add(new InputRow(task));
                added++;
            }
            if (added > 0) ResetPlan();
            if (rejected > 0) Status.Text = rejected + " 项路径不存在或格式不受支持";
            RefreshControls();
        }

        private void PickFiles(object sender, RoutedEventArgs e)
        {
            var picker = new OpenFileDialog
            {
                Multiselect = true,
                Filter = "支持的文件|*.qc;*.glb;*.smd;*.dmx|Source 工程|*.qc|模型文件|*.glb;*.smd;*.dmx"
            };
            if (picker.ShowDialog(this) == true) ApplyCliPaths(picker.FileNames);
        }

        private void PickFolder(object sender, RoutedEventArgs e)
        {
            string path = ModernFolderPicker.Pick(this, "选择模型工程文件夹", null);
            if (path != null) ApplyCliPaths(new[] { path });
        }

        private void CheckDrop(object sender, DragEventArgs e)
        {
            e.Effects = active == null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void ImportDrop(object sender, DragEventArgs e)
        {
            if (active == null && e.Data.GetData(DataFormats.FileDrop) is string[] paths) ApplyCliPaths(paths);
            e.Handled = true;
        }

        private void RemoveInput(object sender, RoutedEventArgs e)
        {
            if (Inputs.SelectedItem is InputRow row) inputs.Remove(row);
            ResetPlan();
            RefreshControls();
        }

        private void ResetPlan()
        {
            plan = null;
            outcome = null;
            Results.ItemsSource = null;
            TableTitle.Text = "LOD 计划";
            ScanSummary.Text = "";
            TableHint.Text = "导入后点击「扫描预览」查看自动计划。";
            TableHint.Visibility = Visibility.Visible;
            Status.Text = inputs.Count == 0 ? "等待导入" : "等待扫描";
            ProgressBar.Value = 0;
        }

        private void InputSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (RemoveButton != null) RemoveButton.IsEnabled = active == null && Inputs.SelectedItem != null;
        }

        private void ResultSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (Details != null)
                Details.Text = (Results.SelectedItem as ResultRow)?.Detail ?? "选择计划或结果中的一项以查看各级信息。";
        }

        private void RefreshControls()
        {
            bool idle = active == null;
            FileButton.IsEnabled = FolderButton.IsEnabled = Inputs.IsEnabled = idle;
            RemoveButton.IsEnabled = idle && Inputs.SelectedItem != null;
            ScanButton.IsEnabled = idle && inputs.Count > 0;
            RunButton.IsEnabled = idle && outcome == null && plan?.HasWork == true;
            StopButton.Visibility = idle ? Visibility.Collapsed : Visibility.Visible;
            StopButton.IsEnabled = !idle && !active.IsCancellationRequested;
            ReportButton.IsEnabled = idle && File.Exists(outcome?.ReportPath);
            LogButton.IsEnabled = idle && File.Exists(outcome?.LogPath);
            DropHint.Visibility = inputs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            QueueCount.Text = inputs.Count + " 项";
            ProgressBar.IsIndeterminate = !idle;
        }

        private static BatchRunOptions Options(string root) => new BatchRunOptions
        {
            Automatic = true,
            ProjectRoot = root,
            ReportDir = Path.Combine(AppInfo.TempRoot, "reports", DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" +
                Guid.NewGuid().ToString("N").Substring(0, 8))
        };

        private async void Scan(object sender, RoutedEventArgs e) => await ScanAsync();

        internal async Task ScanAsync()
        {
            if (inputs.Count == 0 || active != null) return;
            ResetPlan();
            var tasks = inputs.Select(i => i.Task).ToList();
            string root = tasks[0].Kind == TaskKind.Folder ? tasks[0].Path : Path.GetDirectoryName(tasks[0].Path);
            try
            {
                StartWork("正在扫描工程…");
                var token = active.Token;
                var scanned = await Task.Run(() => BatchPlanner.Build(tasks, root, Options(root), new Observer(this), token));
                if (token.IsCancellationRequested) { Status.Text = "已停止扫描"; return; }
                plan = scanned;
                ShowResults();
                Status.Text = plan.HasWork ? "计划已就绪" : "没有可生成的项目";
            }
            catch (Exception ex) { Status.Text = "扫描失败 · " + ex.Message; }
            finally { FinishWork(); }
        }

        private async void Generate(object sender, RoutedEventArgs e) => await GenerateAsync();

        internal async Task GenerateAsync()
        {
            var current = plan;
            if (active != null || current?.HasWork != true) return;
            try
            {
                StartWork("正在生成 LOD…");
                var token = active.Token;
                outcome = await Task.Run(() => BatchRunner.Run(current, Options(current.RootDir), new Observer(this), token));
                ShowResults();
                Status.Text = outcome.Cancelled ? "已停止" : !outcome.Ok ? "运行结束 · 部分项目需要检查" :
                    "已完成 · " + outcome.Stats.PublishedLods + " 个 LOD 网格";
                ProgressBar.Value = outcome.Ok ? 100 : 0;
            }
            catch (Exception ex) { Status.Text = "生成失败 · " + ex.Message; }
            finally { FinishWork(); }
        }

        internal bool CanGenerate => RunButton.IsEnabled;
        internal BatchOutcome LastOutcome => outcome;

        private void ShowResults()
        {
            var outcomes = outcome?.QcOutcomes.ToDictionary(q => q.QcPath, StringComparer.OrdinalIgnoreCase);
            var rows = new List<ResultRow>();
            foreach (var qc in plan.QcPlans)
            {
                QcOutcome result = null;
                outcomes?.TryGetValue(qc.QcPath, out result);
                rows.Add(new ResultRow(qc, result));
            }
            foreach (var task in plan.Tasks.Where(t => t.Error != null))
                rows.Add(new ResultRow(task.Task.Path, task.Error));
            Results.ItemsSource = rows;
            Results.SelectedIndex = rows.Count > 0 ? 0 : -1;
            TableHint.Visibility = rows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            TableHint.Text = "没有找到可展示的项目。";
            TableTitle.Text = outcome == null ? "LOD 计划" : "生成结果";
            ScanSummary.Text = outcome == null
                ? plan.ProcessCount + " 待生成 · " + plan.SkipCount + " 跳过 · " + rows.Count(r => r.State == "错误") + " 错误"
                : outcome.Stats.InjectedQcCount + " 个 QC · " + outcome.GeneratedModels + " 个独立模型";
        }

        private void StartWork(string message)
        {
            active = new CancellationTokenSource();
            Status.Text = message;
            ProgressBar.Value = 0;
            RefreshControls();
        }

        private void Stop(object sender, RoutedEventArgs e)
        {
            active?.Cancel();
            StopButton.IsEnabled = false;
            Status.Text = "正在停止…";
        }

        private void FinishWork()
        {
            active?.Dispose();
            active = null;
            if (closing) { Close(); return; }
            if (pending.Count > 0)
            {
                var paths = pending.ToArray();
                pending.Clear();
                ApplyCliPaths(paths);
            }
            RefreshControls();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (active != null)
            {
                e.Cancel = true;
                closing = true;
                Stop(this, null);
            }
            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            handoff?.Dispose();
            base.OnClosed(e);
        }

        private void OpenReport(object sender, RoutedEventArgs e) => OpenFile(outcome?.ReportPath);
        private void OpenLog(object sender, RoutedEventArgs e) => OpenFile(outcome?.LogPath);

        private void OpenFile(string path)
        {
            if (!File.Exists(path)) return;
            try { Process.Start(new ProcessStartInfo("notepad.exe") { Arguments = "\"" + path + "\"", UseShellExecute = false }); }
            catch (Exception ex) { Status.Text = "无法打开文件 · " + ex.Message; }
        }

        private sealed class Observer : IBatchObserver
        {
            private readonly WorkshopWindow window;
            private int previousPercent = -1;
            internal Observer(WorkshopWindow window) { this.window = window; }
            public void Log(LogLevel level, string text) { }
            public void Stage(BatchStage stage, string text)
            {
                if (string.IsNullOrEmpty(text)) return;
                Post(() =>
                {
                    window.Status.Text = text.Trim('─', ' ');
                    window.ProgressBar.IsIndeterminate = true;
                });
            }
            public void Progress(int done, int total, TimeSpan elapsed)
            {
                if (total <= 0) return;
                int percent = (int)(done * 100L / total);
                if (Interlocked.Exchange(ref previousPercent, percent) == percent) return;
                Post(() =>
                {
                    window.ProgressBar.IsIndeterminate = false;
                    window.ProgressBar.Value = percent;
                    window.Status.Text = "减面 · " + done + " / " + total;
                });
            }
            private void Post(Action ui) => window.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (window.active != null && !window.active.IsCancellationRequested) ui();
            }));
        }

        private sealed class InputRow
        {
            internal TaskRef Task { get; }
            public string Path => Task.Path;
            public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\', '/'));
            public string Type => Task.Kind == TaskKind.Folder ? "工程目录" : Task.Kind.ToString().ToUpperInvariant();
            internal InputRow(TaskRef task) { Task = task; }
        }

        private sealed class ResultRow
        {
            public string Path { get; }
            public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\', '/'));
            public string SourceCount { get; }
            public string LevelCount { get; }
            public string State { get; }
            public string Detail { get; }

            internal ResultRow(string path, string error)
            {
                Path = path;
                State = "错误";
                Detail = path + "\n" + error;
            }

            internal ResultRow(BatchQcPlan qc, QcOutcome result)
            {
                Path = qc.QcPath;
                SourceCount = qc.SourceTriangles > 0 ? qc.SourceTriangles.ToString("N0") : "—";
                LevelCount = result == null ? (qc.Levels?.Count ?? 0).ToString() :
                    (result.Errors.Count == 0 && !result.Skipped ? result.Levels.Count(l => l.SkipReason == null).ToString() : "0");
                State = qc.Action == BatchQcAction.Error || result?.Errors.Count > 0 ? "错误" :
                    result?.Injected == true ? "已写入 QC" : result?.Generated == true ? "已生成" :
                    qc.Action == BatchQcAction.Skip || result?.Skipped == true ? "已跳过" : result == null ? "待生成" : "未处理";
                var lines = new List<string> { Path };
                string reason = result?.Errors.FirstOrDefault() ?? result?.SkipReason ?? qc.Reason;
                if (!string.IsNullOrEmpty(reason)) lines.Add(reason);
                if (!string.IsNullOrEmpty(result?.LodBlockFile)) lines.Add("QC 写入 · " + result.LodBlockFile);
                if (result != null)
                {
                    int accepted = 0;
                    foreach (var level in result.Levels)
                    {
                        lines.Add(level.SkipReason != null ? $"候选 {level.Candidate} · {level.Triangles:N0} 面 · {level.SkipReason}" :
                            $"LOD {++accepted} · {level.Triangles:N0} 面 · 目标 {level.TargetRatio:P0} · 估算 {level.EstimatedDistanceHu:N1} HU" +
                            (qc.IsStandalone ? "" : $" · Source 阈值 {level.SwitchPoint:0.###}"));
                    }
                }
                else if (qc.Levels?.Count > 0)
                {
                    lines.Add("目标保留比例 · " + string.Join("  →  ", qc.Levels.Levels.Select(l => l.Ratio.ToString("P0"))));
                    lines.Add("最终层级和切换阈值在减面后确定。");
                }
                foreach (var model in qc.Models.Where(m => m.SkipReason != null))
                    lines.Add(model.BaseName + " · " + model.SkipReason);
                Detail = string.Join("\n", lines);
            }
        }
    }
}
