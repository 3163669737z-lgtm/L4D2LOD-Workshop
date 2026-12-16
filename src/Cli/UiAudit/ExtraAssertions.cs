using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LodStudio.Controls;
using LodStudio.Engine;
using LodStudio.Services;

namespace LodStudio.Cli.UiAudit
{
    /// <summary>
    /// 附加断言（docs/02 §8 与 00 方案 §5.6 的可机检条目）：
    ///  - Toast 与 HUD / 日志矩形不相交；
    ///  - 危险对话框默认焦点在「取消」、Enter 不触发确认、Esc 关闭且 Task 完成；
    ///  - 日志计数文本与行数一致；
    ///  - LOD 上限与产品一致，紧凑窗口能局部滚到最后一档；
    ///  - 搜索框有文字时清除按钮可见、无文字时隐藏；
    ///  - HUD 按钮随运行状态切换（扫描预览/开始生成 ↔ 停止）；
    ///  - 空状态 / 无匹配 / 计划视图三种画面各自出现。
    /// </summary>
    internal static class ExtraAssertions
    {
        public static void Run(ShellAuditSession s, AuditReport report)
        {
            report.Section("5. 附加断言");
            s.SetTheme(ThemeKind.Light);
            RestStateInvariants(s, report);
            HudButtons(s, report);
            ToastClearance(s, report);
            DialogFocusAndKeys(s, report);
            DialogButtonsVisible(s, report);
            LogCountText(s, report);
            LogBodyText(s, report);
            LongLogMessage(s, report);
            QueueRowText(s, report);
            MaxLevelScroll(s, report);
            SearchClearButton(s, report);
            StateSwitches(s, report);
            PlanViewContent(s, report);
            s.ResetToRestState();
        }

        // ══════════════════════ 静息状态自检 ══════════════════════

        /// <summary>每次截图前都会 ResetToRestState；这里断言它真的把状态清干净了（防止状态串味到下一张截图）。</summary>
        private static void RestStateInvariants(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            int queue = s.Vm.Queue.Items.Count;
            int logs = s.Vm.Log.Lines.Count;
            int levels = s.Vm.LodPlan.Levels.Count;
            bool dialogOpen = s.Dialogs != null && s.Dialogs.IsOpen;
            bool ok = queue == 0 && logs == 0 && !s.Vm.IsPlanVisible && !s.Vm.IsRunning &&
                      !s.Vm.ProgressVisible && levels == 4 && !dialogOpen;
            report.Check("静息状态可复现（空队列 / 空日志 / 4 级默认预设 / 无浮层）", ok,
                "队列 " + queue + " 项，日志 " + logs + " 行，LOD " + levels + " 级，计划视图=" +
                s.Vm.IsPlanVisible + "，运行中=" + s.Vm.IsRunning + "，进度条=" + s.Vm.ProgressVisible +
                "，对话框=" + dialogOpen);
        }

        // ══════════════════════ HUD 按钮 ══════════════════════

        private static void HudButtons(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            s.AddMixedTasks();
            UiPump.For(120);
            var preview = s.Named("BtnPreview");
            var start = s.Named("BtnStart");
            var stop = s.Named("BtnStop");
            bool idle = preview != null && preview.IsVisible && start != null && start.IsVisible &&
                        (stop == null || !stop.IsVisible);
            string idleState = Visible(preview) + "/" + Visible(start) + "/" + Visible(stop);

            s.Vm.TestSetRunning(true);
            UiPump.For(160);
            bool running = stop != null && stop.IsVisible && (start == null || !start.IsVisible);
            string runState = Visible(preview) + "/" + Visible(start) + "/" + Visible(stop);
            s.Vm.TestSetRunning(false);
            UiPump.For(120);

            report.Check("HUD 按钮：未运行=扫描预览+开始生成，运行中=停止（互斥）", idle && running,
                "未运行[预览/开始/停止=" + idleState + "]  运行中[" + runState + "]");
        }

        private static string Visible(FrameworkElement fe)
        {
            return fe == null ? "无" : (fe.IsVisible ? "可见" : "隐藏");
        }

        // ══════════════════════ Toast 与 HUD / 日志 ══════════════════════

        private static void ToastClearance(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            s.AddMixedTasks();
            s.Win.TestShowToast("完成 · 6 项", "写入 6 个 QC · 用时 2 分 14 秒", ToastTone.Ok);
            UiPump.For(340);

            var toasts = s.Toasts;
            var hud = s.HudPanel();
            var log = s.Named("LogCard");
            Rect tr = s.RectOf(toasts);
            Rect hr = s.RectOf(hud);
            Rect lr = s.RectOf(log);
            double aHud = UiTree.IntersectArea(tr, hr);
            double aLog = UiTree.IntersectArea(tr, lr);
            bool above = !tr.IsEmpty && !hr.IsEmpty && tr.Bottom <= hr.Top + 0.5;

            report.Info("Toast 宿主 " + UiTree.RectText(tr) + " / HUD " + UiTree.RectText(hr) +
                        " / 日志 " + UiTree.RectText(lr));
            report.Check("Toast 与 HUD 矩形不相交（且在 HUD 上方）", aHud <= 0.5 && above,
                "相交面积 " + aHud.ToString("0.#", CultureInfo.InvariantCulture) + "px²，Toast 底边 " +
                (tr.IsEmpty ? "?" : tr.Bottom.ToString("0.#", CultureInfo.InvariantCulture)) + " ≤ HUD 顶边 " +
                (hr.IsEmpty ? "?" : hr.Top.ToString("0.#", CultureInfo.InvariantCulture)));
            report.Check("Toast 与日志矩形不相交", aLog <= 0.5,
                "相交面积 " + aLog.ToString("0.#", CultureInfo.InvariantCulture) + "px²");

            int shown = s.ToastCount;
            var toastWatch = System.Diagnostics.Stopwatch.StartNew();
            bool autoGone = s.WaitToastGone(9000);          // hold 4000（离屏软件渲染下 DispatcherTimer 实际约 1.7×，留足余量）
            toastWatch.Stop();
            report.Check("Toast 自动退场（约 4 秒后清空，不残留到后续界面）",
                shown > 0 && autoGone && !s.ToastForceCleared,
                "显示后 " + shown + " 条，实测 " + toastWatch.ElapsedMilliseconds + "ms 后 " + s.ToastCount +
                " 条（设计停留 4000ms），强制清理=" + s.ToastForceCleared);
        }

        // ══════════════════════ 对话框焦点 / Enter / Esc ══════════════════════

        private static void DialogFocusAndKeys(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            s.AddMixedTasks();
            UiPump.For(100);

            DialogHost host = s.Dialogs;
            Task<bool> task = s.OpenConfirmDanger("移除选中的 3 项任务？",
                "只会从列表里移除，不会删除任何文件；再次导入即可恢复。",
                "8人自动编译\n武器包\n道具包");
            bool opened = host != null && host.IsOpen;
            string focus = host != null ? host.DebugFocusText : "(无 DialogHost)";
            bool focusOk = opened && focus.IndexOf("取消", StringComparison.Ordinal) >= 0;
            report.Check("危险对话框默认焦点在「取消」", focusOk, "焦点=" + focus + "，IsOpen=" + opened);

            // Enter 不应触发危险确认（防误删）
            var target = Keyboard.FocusedElement as UIElement ?? (UIElement)host;
            s.RaiseKey(target, Key.Enter);
            UiPump.For(240);
            bool stillOpen = host != null && host.IsOpen;
            report.Check("危险确认对话框不响应 Enter（IsOpen 仍为 true）", stillOpen, "IsOpen=" + stillOpen);

            // Esc 关闭：模拟真实按键（PreviewKeyDown 从窗口隧道到对话框）
            target = Keyboard.FocusedElement as UIElement ?? (UIElement)host;
            s.RaiseKey(target, Key.Escape);
            bool closed = UiPump.Until(delegate { return host == null || !host.IsOpen; }, 1800);
            bool taskDone = UiPump.WaitTask(task, 900);
            report.Check("Esc 关闭对话框（IsOpen → false 且 Task 完成）", closed && taskDone,
                "IsOpen=" + (host == null ? "?" : host.IsOpen.ToString()) + "，Task 完成=" + taskDone);

            s.CloseDialogs();
        }

        // ══════════════════════ 对话框按钮可见性 ══════════════════════

        /// <summary>三种对话框的主/次按钮必须真的渲染出来（面板高度被 MaxHeight 夹住时会整排按钮消失）。</summary>
        private static void DialogButtonsVisible(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            s.AddMixedTasks();
            UiPump.For(80);

            s.OpenInfo("运行环境诊断", "减面后端：内置 meshoptimizer\n编译器 nekomdl：未设置（可选）\n权限：普通权限",
                "配置文件：%APPDATA%\\L4D2LOD远景工坊\\settings.ini\n临时目录：%TEMP%\\L4D2LOD远景工坊\n日志：12 条 · 0 错误");
            bool infoOk = ButtonShown(s, "确定");
            string infoPanel = PanelSize(s);
            s.CloseDialogs();

            s.OpenConfirmDanger("移除选中的 3 项任务？", "只会从列表里移除，不会删除任何文件；再次导入即可恢复。",
                "8人自动编译\n武器包\n道具包");
            bool confirmOk = ButtonShown(s, "取消") && ButtonShown(s, "删除");
            string confirmPanel = PanelSize(s);
            s.CloseDialogs();

            s.OpenPrompt("输入名称", "名称", "测试名称");
            bool promptOk = ButtonShown(s, "取消") && ButtonShown(s, "确定");
            string promptPanel = PanelSize(s);
            s.CloseDialogs();

            report.Check("三种对话框的按钮在可视范围内（取消/确定/删除）", infoOk && confirmOk && promptOk,
                "info=" + infoOk + "(" + infoPanel + ")，confirm=" + confirmOk + "(" + confirmPanel +
                ")，prompt=" + promptOk + "(" + promptPanel + ")");
        }

        private static bool ButtonShown(ShellAuditSession s, string content)
        {
            var host = s.Dialogs;
            if (host == null) return false;
            var buttons = new List<Button>();
            UiTree.CollectAll<Button>(host, buttons);
            foreach (Button b in buttons)
            {
                if (string.Equals(b.Content as string, content, StringComparison.Ordinal))
                {
                    Rect r = s.RectOf(b);
                    return b.IsVisible && r.Width > 20 && r.Height > 20;
                }
            }
            return false;
        }

        private static string PanelSize(ShellAuditSession s)
        {
            try
            {
                var host = s.Dialogs;
                if (host == null) return "?";
                var field = host.GetType().GetField("_panel",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                var panel = field != null ? field.GetValue(host) as FrameworkElement : null;
                return panel == null ? "?" : panel.ActualWidth.ToString("0.#") + "×" + panel.ActualHeight.ToString("0.#");
            }
            catch { return "?"; }
        }

        // ══════════════════════ 日志计数 ══════════════════════

        private static void LogCountText(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            s.AddMixedTasks();
            s.Win.TestSetLogExpanded(true);
            s.Vm.TestFillLogs(22, true);
            UiPump.For(260);

            string text = s.Vm.Log.CountText;
            int lines = s.Vm.Log.Lines.Count;
            int declared = LeadingInt(text);
            report.Check("日志计数文本非空且与行数一致", !string.IsNullOrEmpty(text) && declared == lines,
                "CountText=\"" + text + "\"  行数=" + lines);
        }

        private static int LeadingInt(string text)
        {
            if (string.IsNullOrEmpty(text)) return -1;
            int i = 0;
            while (i < text.Length && char.IsDigit(text[i])) i++;
            if (i == 0) return -1;
            int v;
            return int.TryParse(text.Substring(0, i), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : -1;
        }

        /// <summary>日志正文必须真的渲染出来（WPF 绑定只能绑属性；绑到字段会静默失败成空白）。</summary>
        private static void LogBodyText(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            s.AddMixedTasks();
            s.Win.TestSetLogExpanded(true);
            s.Vm.TestFillLogs(22, true);
            UiPump.For(300);

            var logList = s.Named("LogList");
            var texts = new List<TextBlock>();
            if (logList != null) UiTree.CollectAll<TextBlock>(logList, texts);
            int body = 0;
            string sample = "";
            foreach (TextBlock t in texts)
            {
                if (t == null || t.Visibility != Visibility.Visible || !t.IsVisible) continue;
                if (string.IsNullOrEmpty(t.Text) || t.Text.Length <= 8 || t.ActualWidth <= 4) continue;
                body++;
                if (sample.Length == 0) sample = t.Text;
            }
            int lines = s.Vm.Log.Lines.Count;
            report.Check("日志正文在界面上可见（LogLineVm.Text 绑定生效）", body >= 3,
                "渲染出正文的文本块 " + body + " 个 / 日志 " + lines + " 行" +
                (sample.Length > 0 ? "，示例=\"" + Clip(sample) + "\"" : "，正文文本块为空（绑定失败）"));
        }

        private static void LongLogMessage(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            s.Win.TestSetLogExpanded(true);
            string message = @"读取模型失败 E:\项目\模型\" + new string('A', 2200) + ".glb\n详细错误信息：无法读取模型。";
            var list = (ListBox)s.Named("LogList");
            foreach (var size in new[] { (W: 1320.0, H: 860.0), (W: 960.0, H: 550.0) })
            {
                s.SetSize(size.W, size.H);
                s.Vm.Log.Clear();
                s.Vm.Log.AutoFollow = true;
                s.Vm.Log.Append(LogLevel.Info, "开始校验");
                s.Vm.Log.Append(LogLevel.Error, message);
                UiPump.For(300);

                var scroll = UiTree.Find<ScrollViewer>(list);
                var viewport = UiTree.Find<ScrollContentPresenter>(scroll);
                var row = list.ItemContainerGenerator.ContainerFromIndex(1) as ListBoxItem;
                var texts = new List<TextBlock>();
                UiTree.CollectAll(row, texts);
                var body = texts.Find(t => t.Text == message);
                var bodyBounds = UiTree.Slot(body, scroll);
                var viewportBounds = UiTree.Slot(viewport, scroll);
                bool wraps = !bodyBounds.IsEmpty && !viewportBounds.IsEmpty &&
                    bodyBounds.Left >= viewportBounds.Left - 1 && bodyBounds.Right <= viewportBounds.Right + 1 &&
                    bodyBounds.Height > viewportBounds.Height && body.TextTrimming == TextTrimming.None;
                bool followsTail = scroll != null && scroll.ScrollableHeight > 1 &&
                    scroll.VerticalOffset >= scroll.ScrollableHeight - 1 && !bodyBounds.IsEmpty &&
                    bodyBounds.Bottom <= viewportBounds.Bottom + 1;
                report.Check("长日志换行且末尾可见 · " + size.W + "×" + size.H,
                    wraps && followsTail, "正文=" + UiTree.RectText(bodyBounds) + "，视口=" + UiTree.RectText(viewportBounds) +
                    "，滚动位置=" + Num(scroll?.VerticalOffset ?? -1) + "，跟随=" + s.Vm.Log.AutoFollow);

                if (scroll == null) continue;
                scroll.ScrollToVerticalOffset(scroll.ScrollableHeight / 2);
                UiPump.Frames(3);
                report.Check("视口可滚动查看单条长日志 · " + size.W + "×" + size.H,
                    scroll.VerticalOffset > 1 && scroll.VerticalOffset < scroll.ScrollableHeight - 1 && !s.Vm.Log.AutoFollow,
                    "滚动位置=" + Num(scroll.VerticalOffset) + "，范围=" + Num(scroll.ScrollableHeight));
            }
        }

        /// <summary>队列行的名称/类型文本必须真的渲染出来（同样的绑定失败会静默成空白）。</summary>
        private static void QueueRowText(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            s.AddMixedTasks();
            UiPump.For(220);

            var queueList = s.Named("QueueList");
            var texts = new List<TextBlock>();
            if (queueList != null) UiTree.CollectAll<TextBlock>(queueList, texts);
            bool foundName = false, foundPath = false, foundKind = false;
            foreach (TextBlock t in texts)
            {
                if (t == null || t.Visibility != Visibility.Visible || string.IsNullOrEmpty(t.Text)) continue;
                if (t.Text.IndexOf("actor.qc", StringComparison.Ordinal) >= 0) foundName = true;
                if (t.Text.IndexOf("E:\\L4D2", StringComparison.Ordinal) >= 0) foundPath = true;
                if (t.Text == "工程" || t.Text == "QC") foundKind = true;
            }
            report.Check("队列行文本可见（名称 / 路径 / 类型绑定生效）", foundName && foundPath && foundKind,
                "名称=" + foundName + "，路径=" + foundPath + "，类型=" + foundKind);
        }

        // ══════════════════════ 计划视图内容与键盘入口 ══════════════════════
        private static void PlanViewContent(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            s.AddMixedTasks();
            s.Vm.TestSetPlanPreview(6, 12, 24);
            UiPump.For(360);

            var overlay = s.Named("PlanOverlay");
            int rows = s.Vm.PlanPreview != null ? s.Vm.PlanPreview.Rows.Count : -1;
            bool overlayVisible = overlay != null && overlay.IsVisible;
            report.Check("计划视图出现且计划行已装载", overlayVisible && rows == 6,
                "PlanOverlay 可见=" + overlayVisible + "，Rows=" + rows);

            int nonEmpty = 0;
            string sample = "";
            if (overlay != null)
            {
                var texts = new List<TextBlock>();
                UiTree.CollectAll<TextBlock>(overlay, texts);
                foreach (TextBlock t in texts)
                {
                    if (t == null || !t.IsVisible || string.IsNullOrEmpty(t.Text)) continue;
                    nonEmpty++;
                    if (sample.Length == 0 && t.Text.Length > 2) sample = t.Text;
                }
            }
            report.Check("计划行文本可见（PlanQcRowVm 绑定生效）", nonEmpty >= 12,
                "非空文本块 " + nonEmpty + " 个（6 行 × 至少 2 列）" +
                (sample.Length > 0 ? "，示例=\"" + Clip(sample) + "\"" : "，计划行全空白（绑定失败）"));

            report.Check("计划与队列互斥，键盘可返回队列",
                s.Named("QueuePane")?.IsVisible == false && s.Named("BtnClosePlan")?.IsEnabled == true,
                "预览期间隐藏队列工具和列表");
        }

        private static string Clip(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= 24 ? s : s.Substring(0, 24) + "…";
        }

        // ══════════════════════ LOD 表格滚动 ══════════════════════

        private static void MaxLevelScroll(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            s.AddMixedTasks();
            s.Vm.LodPlan.LoadFrom(WidgetPreviewRunner.MaxLevelPlan(), PresetLibrary.CustomName);
            UiPump.For(260);

            int levelCount = s.Vm.LodPlan.Levels.Count;
            report.Check("LOD 档位达到上限",
                levelCount == LodPlan.MaxLevels && !s.Vm.LodPlan.CanAddLevel, "级别数=" + levelCount + "，CanAddLevel=" + s.Vm.LodPlan.CanAddLevel);

            foreach (var size in new[] { (W: 1320.0, H: 860.0), (W: 1120.0, H: 720.0), (W: 960.0, H: 550.0) })
            {
                s.SetSize(size.W, size.H);
                UiPump.For(300);
                var items = (ItemsControl)s.Named("LevelList");
                var scroll = (ScrollViewer)s.Named("LodEditor");
                int rows = items.Items.Count;
                var lastRow = items.ItemContainerGenerator.ContainerFromIndex(rows - 1) as FrameworkElement;
                double rowHeight = lastRow != null ? lastRow.ActualHeight : -1;
                bool needsScroll = size.H < 720;
                if (needsScroll)
                {
                    scroll.ScrollToEnd();
                    UiPump.Frames(3);
                }
                Rect viewport = s.RectOf(scroll);
                Rect last = s.RectOf(lastRow);
                Rect output = s.RectOf(s.Named("SegWriteMode"));
                Rect action = s.RectOf(s.Named("BtnStart"));
                report.Check("LOD 档位区 · " + size.W + "×" + size.H,
                    rows == LodPlan.MaxLevels && Math.Abs(rowHeight - 40) <= 1 &&
                    (scroll.ScrollableHeight > 0.5) == needsScroll && !last.IsEmpty && last.Bottom <= viewport.Bottom + 1 &&
                    !output.IsEmpty && output.Top >= viewport.Bottom - 1 && !action.IsEmpty && action.Bottom < size.H,
                    "最后一行高=" + Num(rowHeight) + "，滚动范围=" + Num(scroll.ScrollableHeight));
            }
        }

        private static string Num(double v)
        {
            return v < 0 ? "?" : v.ToString("0.#", CultureInfo.InvariantCulture);
        }

        // ══════════════════════ 搜索清空按钮 ══════════════════════

        private static void SearchClearButton(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            s.AddMixedTasks();
            UiPump.For(120);
            var clear = s.Named("BtnClearSearch");
            bool hiddenEmpty = clear != null && !clear.IsVisible;

            s.Vm.TestSetSearch("zzz");
            UiPump.For(220);
            bool visibleWithText = clear != null && clear.IsVisible;

            s.Vm.TestSetSearch("");
            UiPump.For(220);
            bool hiddenAgain = clear != null && !clear.IsVisible;

            report.Check("搜索框清除按钮：无文字隐藏 / 有文字可见 / 清空后隐藏",
                hiddenEmpty && visibleWithText && hiddenAgain,
                "无文字=" + (clear == null ? "未找到" : (hiddenEmpty ? "隐藏" : "可见")) +
                "，有文字=" + (visibleWithText ? "可见" : "隐藏") +
                "，清空后=" + (hiddenAgain ? "隐藏" : "可见"));
        }

        // ══════════════════════ 三种空画面 ══════════════════════

        private static void StateSwitches(ShellAuditSession s, AuditReport report)
        {
            s.ResetToRestState();
            var empty = s.Named("EmptyState");
            var noMatch = s.Named("NoMatchState");
            var plan = s.Named("PlanOverlay");
            bool r1 = empty != null && empty.IsVisible && (noMatch == null || !noMatch.IsVisible) &&
                      (plan == null || !plan.IsVisible);

            s.AddMixedTasks();
            s.Vm.TestSetSearch("zzz");
            UiPump.For(220);
            bool r2 = noMatch != null && noMatch.IsVisible && (empty == null || !empty.IsVisible);

            s.ResetToRestState();
            s.AddMixedTasks();
            s.Vm.TestSetPlanPreview(2, 4, 8);
            UiPump.For(220);
            bool r3 = plan != null && plan.IsVisible;

            report.Check("三种画面各自出现：空队列 / 无匹配 / 计划视图", r1 && r2 && r3,
                "空状态=" + r1 + "，无匹配=" + r2 + "，计划视图=" + r3);
        }
    }
}
