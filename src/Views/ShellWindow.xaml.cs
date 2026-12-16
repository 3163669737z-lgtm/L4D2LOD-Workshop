using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LodStudio.Controls;
using LodStudio.Engine;
using LodStudio.Services;
using LodStudio.ViewModels;

namespace LodStudio.Views
{
    /// <summary>
    /// 主窗口：纯粹双面板空间工作台 + 底部全宽指令坞（右上角快捷设置窗口入口）。
    /// </summary>
    public partial class ShellWindow : Window, IShellInteraction
    {
        private ShellViewModel _vm;
        private AppSettings _settings;
        private bool _forceClose;
        private bool _closingRequested;
        private IDisposable _handoff;
        private ScrollViewer _logScroll;
        private bool _logFollowQueued;
        private bool _atelierLoaded;
        private readonly (FrameworkElement Element, double OffsetX, double OffsetY, int DelayMs)[] _entranceSequence;

        private string _lastFolderPickDir;
        private SettingsWindow _settingsWindow;
        private bool _syncingPreset;

        public ShellWindow() : this(true) { }

        internal ShellWindow(bool fitWorkArea)
        {
            Engine.PerfTrace.Mark("shell-ctor-start");
            InitializeComponent();
            _entranceSequence = new (FrameworkElement, double, double, int)[]
            {
                (CaptionBar, 0, -4, 0),
                (QueueCard, -6, 4, 24),
                (LodCard, 6, 4, 48),
                (LogCard, 0, 5, 68),
                (HudCard, 0, 6, 84)
            };
            Engine.PerfTrace.Mark("shell-xaml");
            try
            {
                Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
            }
            catch { }

            _settings = SettingsStore.Load();
            UiMotion.SetPrismAccent(_settings.PrismAccent);
            UiMotion.SetMotionTier(_settings.Animations ? _settings.MotionTier : 0);
            Engine.PerfTrace.Mark("shell-settings");
            _vm = new ShellViewModel(_settings, this);
            Engine.PerfTrace.Mark("shell-vm");
            DataContext = _vm;

            SetupSegments();
            SetupPresets();
            HookLodPlan();
            HookVm();
            ApplyWindowGeometry();
            UpdateThemeIcon();
            ApplyLogExpanded(_settings.LogExpanded, false);
            Engine.PerfTrace.Mark("shell-setup");

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            Closed += OnClosed;
            WindowGlass.Attach(this);
            if (fitWorkArea) WindowWorkArea.Track(this);
            RootBorder.SizeChanged += OnWorkspaceSizeChanged;
            Closing += OnClosing;
            StateChanged += OnStateChanged;
            if (fitWorkArea && WindowState == WindowState.Maximized) OnStateChanged(this, EventArgs.Empty);
            PreviewKeyDown += OnWindowPreviewKeyDown;
            PreviewMouseDown += OnWindowPreviewMouseDownForSearch;

            AttachMicroMotion();
            Dialogs.OpenStateChanged += (s, open) =>
                UiMotion.AnimateBackdropBlur(RootBorder, open ? 5.0 : 0.0, AnimationsEnabled, 150);

            DragEnter += OnDragEnterWindow;
            DragOver += OnDragOverWindow;
            DragLeave += OnDragLeaveWindow;
            Drop += OnDropWindow;

            _handoff = SingleInstance.StartHandoffWatcher(paths =>
            {
                if (paths == null || paths.Length == 0) return;
                Dispatcher.BeginInvoke(new Action(async () => await _vm.AddPathsAsync(paths)));
            });
        }

        // ═══════════════════ 初始化 / 生命周期 ═══════════════════

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            Engine.PerfTrace.Mark("window-loaded");
            if (!_atelierLoaded)
            {
                _atelierLoaded = true;
                ThemeService.ThemeChanged += OnThemeChanged;
                SystemParameters.StaticPropertyChanged += OnMotionPreferenceChanged;
                UiMotion.AmbientSuppressionChanged += OnAmbientSuppressionChanged;
                UiMotion.PlayWindowEntrance(_entranceSequence, AtelierMotionEnabled);
                SyncAtelierMotion();
            }
            try
            {
                EventHandler once = null;
                once = delegate
                {
                    try { CompositionTarget.Rendering -= once; } catch { }
                    Engine.PerfTrace.Mark("first-frame");
                    Engine.PerfTrace.Flush();
                };
                CompositionTarget.Rendering += once;
            }
            catch { }
            FollowLog();
            try { await _vm.RunEnvironmentCheckAsync(false); } catch { }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => StopAtelierMotion();

        private void OnClosed(object sender, EventArgs e) => StopAtelierMotion();

        private void StopAtelierMotion()
        {
            if (!_atelierLoaded) return;
            _atelierLoaded = false;
            ThemeService.ThemeChanged -= OnThemeChanged;
            SystemParameters.StaticPropertyChanged -= OnMotionPreferenceChanged;
            UiMotion.AmbientSuppressionChanged -= OnAmbientSuppressionChanged;
            SyncAtelierMotion();
        }

        private bool AtelierMotionEnabled => AnimationsEnabled && _settings.MotionTier > 0 && !UiMotion.SuppressContinuousAmbient;

        private void AttachMicroMotion()
        {
            Func<bool> microMotionEnabled = () => AtelierMotionEnabled;
            UiMotion.AttachIconMicroMotion(BtnSettings, SettingsIcon, "gear", microMotionEnabled);
            UiMotion.AttachIconMicroMotion(BtnAdvanced, AdvancedIcon, "gear", microMotionEnabled);
            UiMotion.AttachIconMicroMotion(BtnTheme, BtnTheme.Content as Icon, "pulse", microMotionEnabled);
            UiMotion.AttachIconMicroMotion(BtnEnv, EnvIcon, "tilt", microMotionEnabled);
        }

        private void SyncAtelierMotion()
        {
            UiMotion.SetMotionTier(_settings.Animations ? _settings.MotionTier : 0);
            UiMotion.SetPrismAccent(_settings.PrismAccent);
            bool enabled = _atelierLoaded && AtelierMotionEnabled;

            bool hudActive = _atelierLoaded && (_vm.IsRunning || _vm.IsBusy);
            UiMotion.SetDualPulseActive(StatusPulseRing, StatusPulseRing2, hudActive, enabled);

            if (!enabled)
            {
                UiMotion.PlayWindowEntrance(_entranceSequence, false);
                UiMotion.PlayReadoutPop(HudReadoutMain, false);
            }
        }

        private void OnThemeChanged(object sender, EventArgs e)
        {
            UpdateThemeIcon();
            SyncAtelierMotion();
        }

        private void OnMotionPreferenceChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(SystemParameters.ClientAreaAnimation)) return;
            OnAmbientSuppressionChanged(sender, EventArgs.Empty);
        }

        private void OnAmbientSuppressionChanged(object sender, EventArgs e)
        {
            if (Dispatcher.CheckAccess()) SyncAtelierMotion();
            else Dispatcher.BeginInvoke(new Action(SyncAtelierMotion));
        }

        private void HookVm()
        {
            _vm.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(_vm.IsLogExpanded))
                    ApplyLogExpanded(_vm.IsLogExpanded, true);
                if (e.PropertyName == nameof(_vm.IsPlanVisible))
                {
                    if (_vm.IsPlanVisible)
                        UiMotion.PlayViewEnter(PlanOverlay, AnimationsEnabled, 8, 0, 115);
                    else
                        UiMotion.PlayViewEnter(QueuePane, AnimationsEnabled, -8, 0, 115);
                    if (_atelierLoaded) SyncAtelierMotion();
                }
                if (_atelierLoaded && (e.PropertyName == nameof(_vm.IsRunning) || e.PropertyName == nameof(_vm.IsBusy) ||
                    e.PropertyName == nameof(_vm.AutoBudgetHint)))
                    SyncAtelierMotion();
                if (_atelierLoaded && e.PropertyName == nameof(_vm.ReadoutMainText))
                    UiMotion.PlayReadoutPop(HudReadoutMain, AtelierMotionEnabled);
            };
            _vm.Queue.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(_vm.Queue.CountAll) || e.PropertyName == nameof(_vm.Queue.HasItems))
                {
                    UpdateFilterItems();
                }
                if (e.PropertyName == nameof(_vm.Queue.FilterIndex)) SegFilter.SelectedIndex = _vm.Queue.FilterIndex;
                if (_atelierLoaded && e.PropertyName == nameof(_vm.Queue.IsEmpty)) SyncAtelierMotion();
            };
            _vm.Log.Lines.CollectionChanged += (s, e) => FollowLog();
            _vm.Log.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(_vm.Log.Filter)) SegLogFilter.SelectedIndex = _vm.Log.Filter;
            };
        }

        private void ApplyWindowGeometry()
        {
            try
            {
                if (_settings.WinWidth >= MinWidth && _settings.WinHeight >= MinHeight)
                {
                    Width = _settings.WinWidth;
                    Height = _settings.WinHeight;
                }
                if (_settings.WinLeft != int.MinValue && _settings.WinTop != int.MinValue)
                {
                    double l = _settings.WinLeft, t = _settings.WinTop;
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = l;
                    Top = t;
                }
                if (_settings.Maximized) WindowState = WindowState.Maximized;
            }
            catch { }
        }

        private void OnWorkspaceSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.WidthChanged)
            {
                double width = e.NewSize.Width;
                double windowWidth = ActualWidth > 0 ? ActualWidth : width;
                bool compact = windowWidth < 1080;

                // Adapt top titlebar items cleanly for compact widths (down to 960px)
                BrandVersionPill.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                PageStack.Margin = compact ? new Thickness(12, 12, 12, 12) : new Thickness(16, 16, 16, 16);

                double outerPadding = PageStack.Margin.Left + PageStack.Margin.Right;
                double workbenchWidth = Math.Max(480, width - outerPadding);
                double planWidth = Math.Max(340, Math.Min(428, workbenchWidth * 0.345));
                PlanColumn.Width = new GridLength(planWidth);
                CmbPreset.Width = planWidth < 368 ? 124 : 138;
                Toasts.Width = Math.Min(360, planWidth - 8);

                double queueWidth = workbenchWidth - planWidth - 16;
                bool stackSearch = queueWidth < 590;
                Grid.SetRow(SearchBox, stackSearch ? 1 : 0);
                Grid.SetColumn(SearchBox, stackSearch ? 0 : 1);
                Grid.SetColumnSpan(SearchBox, stackSearch ? 2 : 1);
                SearchBox.HorizontalAlignment = stackSearch ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
                SearchBox.Margin = stackSearch ? new Thickness(0, 2, 0, 10) : new Thickness(10, 0, 0, 0);
                SearchBox.Width = stackSearch ? double.NaN : 206;
            }
            if (e.HeightChanged)
            {
                if (_vm.IsLogExpanded) ApplyLogExpanded(true, false);
            }
        }

        private void SaveWindowGeometry()
        {
            try
            {
                _settings.Maximized = WindowState == WindowState.Maximized;
                if (WindowState == WindowState.Normal)
                {
                    _settings.WinWidth = (int)Math.Round(Width);
                    _settings.WinHeight = (int)Math.Round(Height);
                    _settings.WinLeft = (int)Math.Round(Left);
                    _settings.WinTop = (int)Math.Round(Top);
                }
            }
            catch { }
        }

        private async void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_forceClose) return;
            if (_closingRequested || Dialogs.IsOpen)
            {
                e.Cancel = true;
                if (Dialogs.IsOpen && !_closingRequested) Dialogs.Dismiss();
                return;
            }
            if (!_vm.CanEdit)
            {
                e.Cancel = true;
                _closingRequested = true;
                try
                {
                    if (_vm.IsRunning && !_vm.IsStopping &&
                        !await ConfirmAsync("停止并关闭", "当前步骤收尾后关闭窗口，已发布的结果会保留。",
                            "停止并关闭", "继续生成", true, null))
                        return;
                    _vm.ForceCancel();
                    while (!_vm.CanEdit) await Task.Delay(75);
                    CleanupAndSave();
                    _forceClose = true;
                    await Dispatcher.InvokeAsync(Close);
                }
                finally { _closingRequested = false; }
                return;
            }
            CleanupAndSave();
        }

        private void CleanupAndSave()
        {
            try { if (_handoff != null) _handoff.Dispose(); } catch { }
            try
            {
                SaveWindowGeometry();
                _vm.SaveSettings();
            }
            catch { }
        }

        public void ApplyCliPaths(IReadOnlyList<string> paths)
        {
            if (paths == null || paths.Count == 0) return;
            Dispatcher.BeginInvoke(new Action(async () => await _vm.AddPathsAsync(paths)));
        }

        private void OnStateChanged(object sender, EventArgs e)
        {
            try
            {
                if (WindowState == WindowState.Maximized)
                {
                    RootBorder.BorderThickness = new Thickness(0);
                    RootBorder.Margin = new Thickness(0);
                    var icon = BtnMax.Content as Icon;
                    if (icon != null) icon.Kind = IconKind.Restore;
                    BtnMax.ToolTip = "还原";
                }
                else
                {
                    RootBorder.BorderThickness = new Thickness(1);
                    RootBorder.Margin = new Thickness(0);
                    var icon = BtnMax.Content as Icon;
                    if (icon != null) icon.Kind = IconKind.Maximize;
                    BtnMax.ToolTip = "最大化";
                }
            }
            catch { }
        }

        // ═══════════════════ 分段控件 ═══════════════════

        private void SetupSegments()
        {
            UpdateFilterItems();
            SegFilter.SelectedIndexChanged += (s, e) => _vm.Queue.FilterIndex = SegFilter.SelectedIndex;

            SegLogFilter.SetItems(new List<SegOption> { new SegOption("全部"), new SegOption("错误") }, _vm.Log.Filter);
            SegLogFilter.SelectedIndexChanged += (s, e) =>
            {
                _vm.Log.Filter = SegLogFilter.SelectedIndex;
                _vm.Log.AutoFollow = true;
                FollowLog();
            };

            int writeMode = Math.Max(0, Math.Min(1, _vm.LodPlan.WriteMode));
            if (_vm.LodPlan.WriteMode > 1) _vm.LodPlan.WriteMode = writeMode;
            SegWriteMode.SetItems(new List<SegOption>
            {
                new SegOption("原文件"),
                new SegOption("独立文件")
            }, writeMode);
            SegWriteMode.SelectedIndexChanged += (s, e) =>
            {
                if (SegWriteMode.SelectedIndex != _vm.LodPlan.WriteMode)
                    _vm.OnWriteModeChanged(SegWriteMode.SelectedIndex);
            };
        }

        private void UpdateFilterItems()
        {
            SegFilter.SetItems(new List<SegOption>
            {
                new SegOption("全部", _vm.Queue.CountAll),
                new SegOption("未完成", _vm.Queue.CountUnfinished),
                new SegOption("完成", _vm.Queue.CountDone),
                new SegOption("异常", _vm.Queue.CountIssue),
                new SegOption("跳过", _vm.Queue.CountSkipped)
            }, _vm.Queue.FilterIndex);
        }

        // ═══════════════════ 预设下拉 ═══════════════════

        private void SetupPresets()
        {
            CmbPreset.ItemsSource = _vm.LodPlan.PresetNames;
            SyncPresetCombo();
        }

        private void SyncPresetCombo()
        {
            try
            {
                _syncingPreset = true;
                int idx = _vm.LodPlan.SelectedPresetIndex;
                if (idx >= 0 && idx < CmbPreset.Items.Count) CmbPreset.SelectedIndex = idx;
                else CmbPreset.SelectedIndex = -1;
            }
            catch { }
            finally { _syncingPreset = false; }
        }

        private void OnPresetSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingPreset) return;
            int idx = CmbPreset.SelectedIndex;
            if (idx < 0) return;
            _vm.LodPlan.SelectedPresetIndex = idx;
            SyncPresetCombo();
        }

        // ═══════════════════ LOD 方案接线 ═══════════════════

        private void HookLodPlan()
        {
            _vm.LodPlan.PropertyChanged += (s, e) =>
            {
                if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(_vm.LodPlan.SelectedPresetIndex))
                    Dispatcher.BeginInvoke(new Action(SyncPresetCombo));
                if (e.PropertyName == nameof(_vm.LodPlan.WriteMode))
                    SegWriteMode.SelectedIndex = Math.Max(0, Math.Min(1, _vm.LodPlan.WriteMode));
                if (e.PropertyName == nameof(_vm.LodPlan.IsAutomatic))
                {
                    if (_vm.LodPlan.IsAutomatic)
                        UiMotion.PlayViewEnter(AutomaticHint, AnimationsEnabled, 0, 6, 115);
                    else
                        UiMotion.PlayViewEnter(LodTableHost, AnimationsEnabled, 0, 6, 115);
                }
            };
        }

        // ═══════════════════ 日志展开/滚动 ═══════════════════

        private void OnToggleLogClick(object sender, RoutedEventArgs e)
        {
            _vm.IsLogExpanded = !_vm.IsLogExpanded;
        }

        private void ApplyLogExpanded(bool expanded, bool animate)
        {
            double target = expanded ? Math.Min(232, Math.Max(108, (RootBorder.ActualHeight - 190) * 0.34)) : 42;
            double from = LogCard.ActualHeight > 0 ? LogCard.ActualHeight : 42;
            UiMotion.CancelMotion(BtnToggleLog);
            LogCard.BeginAnimation(HeightProperty, null);
            LogCard.Height = target;
            bool useMotion = animate && AtelierMotionEnabled;
            UiMotion.AnimateRotate(LogChevron, expanded ? 180 : 0, useMotion, 120);
            if (!expanded && LogBody.IsKeyboardFocusWithin) BtnToggleLog.Focus();
            if (expanded) LogBody.Visibility = Visibility.Visible;

            if (!useMotion || Math.Abs(from - target) < 1)
            {
                if (!expanded) LogBody.Visibility = Visibility.Collapsed;
                FollowLog();
                return;
            }

            var anim = UiMotion.WithRefreshFrameRate(new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(125))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
            UiMotion.TrackAnimation(BtnToggleLog, anim, settle =>
            {
                LogCard.BeginAnimation(HeightProperty, null);
                if (settle && !_vm.IsLogExpanded) LogBody.Visibility = Visibility.Collapsed;
            });
            LogCard.BeginAnimation(HeightProperty, anim);
            if (expanded)
                UiMotion.PlayViewEnter(LogBody, AnimationsEnabled, 0, 5, 105);
            FollowLog();
        }

        private void FollowLog()
        {
            if (_logFollowQueued || !_vm.IsLogExpanded) return;
            _logFollowQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _logFollowQueued = false;
                if (!_vm.IsLogExpanded) return;
                if (_logScroll == null)
                {
                    _logScroll = FindChild<ScrollViewer>(LogList);
                    if (_logScroll != null) _logScroll.ScrollChanged += OnLogScrollChanged;
                }
                if (_vm.Log.AutoFollow && LogList.Items.Count > 0)
                    _logScroll?.ScrollToEnd();
            }));
        }

        private void OnLogScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            bool atEnd = _logScroll.VerticalOffset >= _logScroll.ScrollableHeight - 0.5;
            if (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0)
            {
                if (_vm.Log.AutoFollow && !atEnd) FollowLog();
                return;
            }
            if (e.VerticalChange != 0 && (atEnd || !_logFollowQueued)) _vm.Log.AutoFollow = atEnd;
        }

        private void OnResumeFollowClick(object sender, RoutedEventArgs e)
        {
            _vm.Log.AutoFollow = true;
            FollowLog();
            LogList.Focus();
        }

        private void OnCopyLogClick(object sender, RoutedEventArgs e) { _vm.Commands.CopyLog.Execute(null); }
        private void OnClearLogClick(object sender, RoutedEventArgs e) { _vm.Log.Clear(); }

        private void OnOpenErrorLogClick(object sender, RoutedEventArgs e)
        {
            SegLogFilter.SelectedIndex = 1;
            _vm.IsLogExpanded = true;
            _vm.Log.AutoFollow = true;
            FollowLog();
            LogList.Focus();
        }

        private async void OnLogKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || !(LogList.SelectedItem is LogLineVm line)) return;
            e.Handled = true;
            await ShowInfoAsync("运行日志 · " + line.TimeText, "", line.Text);
        }

        // ═══════════════════ 队列交互 ═══════════════════

        private void OnQueueSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            _vm.Queue.Selected = QueueList.SelectedItems.Cast<TaskItemVm>().ToList();
        }

        private async void OnQueueDoubleClick(object sender, MouseButtonEventArgs e)
        {
            var item = FindAncestorTaskItem(e.OriginalSource as DependencyObject);
            if (item != null) await _vm.ShowTaskDetailsAsync(item);
        }

        private TaskItemVm FindAncestorTaskItem(DependencyObject d)
        {
            return d == null ? null : (ItemsControl.ContainerFromElement(QueueList, d) as ListBoxItem)?.DataContext as TaskItemVm;
        }

        private void OnQueueRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var item = FindAncestorTaskItem(e.OriginalSource as DependencyObject);
            if (item != null && !QueueList.SelectedItems.Contains(item)) QueueList.SelectedItem = item;
            ShowQueueMenu(PlacementMode.MousePoint);
            e.Handled = true;
        }

        private void OnQueueKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Apps || (e.Key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift))
            {
                ShowQueueMenu(PlacementMode.Bottom);
                e.Handled = true;
            }
            else if (e.Key == Key.Delete) { _vm.RemoveSelected(); if (_vm.Queue.IsEmpty) FocusQueue(); e.Handled = true; }
            else if (e.Key == Key.Enter && !(e.Source is Button) && QueueList.SelectedItem is TaskItemVm item)
            {
                _ = _vm.ShowTaskDetailsAsync(item);
                e.Handled = true;
            }
            else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
            {
                QueueList.SelectAll();
                e.Handled = true;
            }
            else if (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.Control) { _vm.MoveSelected(-1); e.Handled = true; }
            else if (e.Key == Key.Down && Keyboard.Modifiers == ModifierKeys.Control) { _vm.MoveSelected(1); e.Handled = true; }
        }

        private void OnRevealTaskClick(object sender, RoutedEventArgs e)
        {
            var t = (sender as FrameworkElement)?.Tag as TaskItemVm;
            if (t != null) RevealInExplorer(t.Path);
            e.Handled = true;
        }

        private void OnRemoveTaskClick(object sender, RoutedEventArgs e)
        {
            var t = (sender as FrameworkElement)?.Tag as TaskItemVm;
            if (t == null) return;
            _vm.RemoveTask(t);
            FocusQueue();
            e.Handled = true;
        }

        private void ShowQueueMenu(PlacementMode placement)
        {
            var menu = NewMenu();
            AddImportMenuItems(menu);
            menu.Items.Add(new Separator { Style = (Style)FindResource("Menu.Separator") });
            var sel = QueueList.SelectedItem as TaskItemVm;
            menu.Items.Add(NewMenuItem("查看详情", IconKind.Info, "Enter", async (s, e) => await _vm.ShowTaskDetailsAsync(sel), sel != null));
            menu.Items.Add(NewMenuItem("在资源管理器中显示", IconKind.ExternalLink, null, (s, e) => RevealInExplorer(sel?.Path), sel != null));
            bool hasSelection = _vm.CanEdit && sel != null;
            menu.Items.Add(NewMenuItem("上移", IconKind.ArrowUp, "Ctrl+↑", (s, e) => _vm.MoveSelected(-1), hasSelection));
            menu.Items.Add(NewMenuItem("下移", IconKind.ArrowDown, "Ctrl+↓", (s, e) => _vm.MoveSelected(1), hasSelection));
            menu.Items.Add(NewMenuItem("移除选中项", IconKind.Trash, "Delete", (s, e) => _vm.RemoveSelected(), hasSelection));
            menu.Items.Add(new Separator { Style = (Style)FindResource("Menu.Separator") });
            menu.Items.Add(NewMenuItem("清空队列…", IconKind.Trash, null, async (s, e) =>
            {
                await _vm.ClearQueueAsync();
                if (_vm.Queue.IsEmpty) FocusQueue();
            }, _vm.CanEdit && _vm.Queue.HasItems));
            menu.PlacementTarget = QueueList;
            menu.Placement = placement;
            menu.IsOpen = true;
        }

        // ═══════════════════ 导入 / 计划 / LOD 面板 ═══════════════════

        private void AddImportMenuItems(ContextMenu menu)
        {
            menu.Items.Add(NewMenuItem("导入文件夹…", IconKind.Folder, "Ctrl+Shift+O", OnImportFolderClick, _vm.CanEdit));
            menu.Items.Add(NewMenuItem("导入文件…", IconKind.File, "Ctrl+O", OnImportFilesClick, _vm.CanEdit));
        }

        private void OnImportFolderClick(object sender, RoutedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() => _vm.Commands.AddFolder.Execute(null)), DispatcherPriority.Input);
        }

        private void OnImportFilesClick(object sender, RoutedEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() => _vm.Commands.AddFiles.Execute(null)), DispatcherPriority.Input);
        }

        private void OnClearSearchClick(object sender, RoutedEventArgs e)
        {
            ClearSearch();
            FocusSearch();
        }

        private void ClearSearch()
        {
            TxtSearch.Clear();
            _vm.Queue.SearchText = "";
        }

        private void OnResetFilterClick(object sender, RoutedEventArgs e)
        {
            SegFilter.SelectedIndex = 0;
            ClearSearch();
            FocusQueue();
        }

        private async void OnPreviewClick(object sender, RoutedEventArgs e)
        {
            await _vm.PreviewPlanAsync();
            if (FocusWasOnOperation()) (BtnClosePlan.IsVisible ? BtnClosePlan : BtnPreview).Focus();
        }

        private async void OnStartClick(object sender, RoutedEventArgs e) => await StartFromShellAsync();

        private async Task StartFromShellAsync()
        {
            if (!_vm.CanStart) return;
            await _vm.StartRunAsync();
            if (!FocusWasOnOperation()) return;
            if (BtnStart.IsEnabled) BtnStart.Focus();
            else if (BtnClosePlan.IsVisible) BtnClosePlan.Focus();
            else FocusQueue();
        }

        private bool FocusWasOnOperation()
        {
            if (!IsActive || Dialogs.IsOpen) return false;
            var focus = Keyboard.FocusedElement as UIElement;
            return focus == null || ReferenceEquals(focus, this) || !focus.IsVisible || !focus.IsEnabled ||
                   ReferenceEquals(focus, BtnStop);
        }

        private void OnStopClick(object sender, RoutedEventArgs e) { _vm.Commands.Stop.Execute(null); }
        private void OnOpenReportClick(object sender, RoutedEventArgs e) { _vm.Commands.OpenReport.Execute(null); }
        private void OnOpenFolderClick(object sender, RoutedEventArgs e) { _vm.Commands.OpenFolder.Execute(null); }
        private void OnRestorePresetClick(object sender, RoutedEventArgs e) { _vm.Commands.RestorePreset.Execute(null); }
        private void OnAddLevelClick(object sender, RoutedEventArgs e) { _vm.Commands.AddLevel.Execute(null); }
        private void OnSettingsClick(object sender, RoutedEventArgs e) => OpenSettings(-1);
        private void OnAdvancedClick(object sender, RoutedEventArgs e) => OpenSettings(2);
        private void OnEnvClick(object sender, RoutedEventArgs e) => OpenSettings(4);

        private void OnLevelNumberGotFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            var box = sender as TextBox;
            if (box != null) box.SelectAll();
        }

        private void OnLevelNumberLostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            NormalizeLevelText(sender as TextBox);
        }

        private void OnLevelNumberKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                if (_vm.LodPlan.IsValid) NormalizeLevelText(sender as TextBox);
                e.Handled = true;
            }
        }

        private void NormalizeLevelText(TextBox box)
        {
            if (box == null) return;
            var level = box.Tag as LodLevelVm;
            if (level == null) return;
            try { _vm.LodPlan.NormalizeLevelText(level.Number - 1); } catch { }
        }

        private void OnClosePlanClick(object sender, RoutedEventArgs e)
        {
            _vm.ClosePlan();
            if (BtnPreview.IsEnabled) BtnPreview.Focus();
            else FocusQueue();
        }

        private async void OnPlanDetailsClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is PlanQcRowVm row) await ShowPlanDetailsAsync(row);
        }

        private async void OnPlanListKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || e.Source is Button || !(PlanList.SelectedItem is PlanQcRowVm row)) return;
            e.Handled = true;
            await ShowPlanDetailsAsync(row);
        }

        private Task ShowPlanDetailsAsync(PlanQcRowVm row) =>
            ShowInfoAsync(row.ActionText + " · " + row.QcName, row.QcPath, row.Detail);

        private void OnRemoveLevelClick(object sender, RoutedEventArgs e)
        {
            var lv = (sender as FrameworkElement)?.Tag as LodLevelVm;
            if (lv == null) return;
            _vm.RemoveLevel(lv.Number - 1);
            FocusLodLevel(Math.Min(lv.Number - 1, _vm.LodPlan.Count - 1));
        }

        // ═══════════════════ 标题栏 / 精简全局菜单 / 主题 ═══════════════════

        private void OnMinClick(object sender, RoutedEventArgs e) { WindowState = WindowState.Minimized; }

        private void OnMaxClick(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void OnCloseClick(object sender, RoutedEventArgs e) { Close(); }

        private void OnThemeClick(object sender, RoutedEventArgs e)
        {
            UiMotion.PlayThemeVeil(ThemeVeil, AtelierMotionEnabled);
            _vm.ToggleTheme();
        }

        private void UpdateThemeIcon()
        {
            try
            {
                bool dark = ThemeService.Current == ThemeKind.Dark;
                (BtnTheme.Content as Icon).Kind = dark ? IconKind.Sun : IconKind.Moon;
            }
            catch { }
        }

        private void OnQueueListPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            try
            {
                ListBoxItem item = ItemsControl.ContainerFromElement(QueueList, e.OriginalSource as DependencyObject) as ListBoxItem;
                if (item == null) QueueList.UnselectAll();
            }
            catch { }
        }

        private void OnWindowPreviewMouseDownForSearch(object sender, MouseButtonEventArgs e)
        {
            try
            {
                DependencyObject src = e.OriginalSource as DependencyObject;
                if (Dialogs.IsOpen) return;
                var focusedBox = Keyboard.FocusedElement as TextBox;
                if (TxtSearch.IsKeyboardFocusWithin && IsWithin(SearchBox, src)) return;
                if (focusedBox == null) return;
                DependencyObject boundary = FindAncestorBorder(focusedBox) ?? (DependencyObject)focusedBox;
                if (boundary != null && IsWithin(boundary, src)) return;
                Keyboard.ClearFocus();
            }
            catch { }
        }

        private static DependencyObject FindAncestorBorder(DependencyObject node)
        {
            while (node != null)
            {
                if (node is Border) return node;
                DependencyObject parent = null;
                try { parent = VisualTreeHelper.GetParent(node); } catch { }
                if (parent == null) { try { parent = LogicalTreeHelper.GetParent(node); } catch { } }
                node = parent;
            }
            return null;
        }

        private static bool IsWithin(DependencyObject ancestor, DependencyObject node)
        {
            while (node != null)
            {
                if (ReferenceEquals(node, ancestor)) return true;
                DependencyObject parent = null;
                try { parent = VisualTreeHelper.GetParent(node); } catch { }
                if (parent == null) { try { parent = LogicalTreeHelper.GetParent(node); } catch { } }
                node = parent;
            }
            return false;
        }

        private ContextMenu NewMenu() => new ContextMenu { Style = (Style)FindResource("Menu.Base") };

        private MenuItem NewMenuItem(string header, IconKind icon, string shortcut, RoutedEventHandler onClick, bool enabled = true)
        {
            var item = new MenuItem
            {
                Header = header,
                IsEnabled = enabled,
                Style = (Style)FindResource("Menu.Item"),
                InputGestureText = shortcut,
                Icon = new Icon { Kind = icon, Size = 15 }
            };
            if (onClick != null) item.Click += onClick;
            return item;
        }

        // ═══════════════════ 拖放 ═══════════════════

        private void SetDropOverlayVisible(bool show)
        {
            if (show)
            {
                if (DropOverlay.Visibility != Visibility.Visible)
                {
                    DropOverlay.Visibility = Visibility.Visible;
                    UiMotion.AnimateBackdropBlur(RootBorder, 6.0, AnimationsEnabled, 150);
                    UiMotion.PlayViewEnter(DropCard, AnimationsEnabled, 0, 6, 110);
                }
            }
            else if (DropOverlay.Visibility == Visibility.Visible)
            {
                DropOverlay.Visibility = Visibility.Collapsed;
                if (!Dialogs.IsOpen)
                    UiMotion.AnimateBackdropBlur(RootBorder, 0.0, AnimationsEnabled, 150);
            }
        }

        private void OnDragEnterWindow(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            if (!_vm.CanEdit || Dialogs.IsOpen) { e.Effects = DragDropEffects.None; e.Handled = true; return; }
            SetDropOverlayVisible(true);
            try
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                DropHint.Text = files != null && files.Length > 1
                    ? "这次拖入了 " + files.Length + " 项，支持工程文件夹、QC 和模型文件"
                    : "支持求生之路 2 工程文件夹、QC、GLB、SMD 与 DMX 模型";
            }
            catch { }
            e.Handled = true;
        }

        private void OnDragOverWindow(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) { SetDropOverlayVisible(false); return; }
            bool canDrop = _vm.CanEdit && !Dialogs.IsOpen;
            e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
            SetDropOverlayVisible(canDrop);
            e.Handled = true;
        }

        private void OnDragLeaveWindow(object sender, DragEventArgs e) => SetDropOverlayVisible(false);

        private async void OnDropWindow(object sender, DragEventArgs e)
        {
            SetDropOverlayVisible(false);
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Handled = true;
            if (!_vm.CanEdit || Dialogs.IsOpen) return;
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths != null && paths.Length > 0) await _vm.AddPathsAsync(paths);
        }

        // ═══════════════════ 快捷键 ═══════════════════

        private async void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Dialogs.IsOpen)
            {
                if (!Dialogs.IsKeyboardFocusWithin)
                {
                    if (e.Key == Key.Escape) Dialogs.Dismiss();
                    else Dialogs.FocusDialog();
                    e.Handled = true;
                }
                return;
            }
            if (CmbPreset.IsDropDownOpen) return;

            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

            if (e.Key == Key.F5) { e.Handled = true; await StartFromShellAsync(); return; }
            if (e.Key == Key.F1) { e.Handled = true; await _vm.ShowShortcutHelpAsync(); return; }
            if (e.Key == Key.Escape)
            {
                if (!_vm.CanEdit) { e.Handled = true; await _vm.StopAsync(); return; }
                if (Keyboard.FocusedElement is TextBox number && number.Tag is LodLevelVm && !_vm.LodPlan.IsValid)
                {
                    NormalizeLevelText(number);
                    e.Handled = true;
                    return;
                }
                if (_vm.IsPlanVisible) { OnClosePlanClick(null, null); e.Handled = true; return; }
                if (TxtSearch.IsKeyboardFocusWithin) { ClearSearch(); FocusQueue(); e.Handled = true; return; }
                if (_vm.Queue.IsFiltered) { OnResetFilterClick(null, null); e.Handled = true; return; }
                return;
            }
            if (ctrl && e.Key == Key.O)
            {
                if (shift) OnImportFolderClick(null, null);
                else OnImportFilesClick(null, null);
                e.Handled = true; return;
            }
            if (ctrl && e.Key == Key.F) { FocusSearch(); e.Handled = true; return; }
            if (ctrl && e.Key == Key.L)
            {
                _vm.IsLogExpanded = !_vm.IsLogExpanded;
                e.Handled = true;
                return;
            }
            if (ctrl && e.Key == Key.OemComma) { OpenSettings(-1); e.Handled = true; return; }
            if (e.Key == Key.Enter && TxtSearch.IsKeyboardFocusWithin)
            {
                TxtSearch.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                if (QueueList.Items.Count > 0)
                {
                    if (QueueList.SelectedIndex < 0) QueueList.SelectedIndex = 0;
                    QueueList.ScrollIntoView(QueueList.SelectedItem);
                    QueueList.UpdateLayout();
                    var selected = QueueList.ItemContainerGenerator.ContainerFromItem(QueueList.SelectedItem) as ListBoxItem;
                    if (selected != null) selected.Focus();
                    else QueueList.Focus();
                }
                e.Handled = true;
            }
        }

        public void FocusSearch()
        {
            if (_vm.IsPlanVisible) _vm.ClosePlan();
            if (!TxtSearch.IsVisible) { if (!_vm.IsPlanVisible) FocusQueue(); return; }
            TxtSearch.Focus();
            TxtSearch.SelectAll();
        }

        private void FocusQueue()
        {
            if (QueueList.IsVisible) QueueList.Focus();
            else if (BtnEmptyImportFolder.IsVisible) BtnEmptyImportFolder.Focus();
        }

        public void FocusLodLevel(int levelIndex)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                var container = LevelList.ItemContainerGenerator.ContainerFromIndex(levelIndex) as DependencyObject;
                var tb = FindChild<TextBox>(container);
                if (tb?.IsVisible != true || !tb.IsEnabled || Dialogs.IsOpen) return;
                tb.BringIntoView();
                tb.Focus();
                tb.SelectAll();
            }));
        }

        // ═══════════════════ IShellInteraction ═══════════════════

        public Task<bool> ConfirmAsync(string title, string message, string okText, string cancelText, bool danger, string detail)
        {
            return Dialogs.ConfirmAsync(new DialogOptions
            {
                Title = title,
                Message = message,
                OkText = okText,
                CancelText = cancelText,
                Danger = danger,
                Detail = detail
            });
        }

        public Task ShowInfoAsync(string title, string message, string detail) =>
            Dialogs.ShowInfoAsync(new DialogOptions { Title = title, Message = message, Detail = detail });

        public void ShowToast(string title, string subtitle, ToastTone tone) => Toasts.Show(title, subtitle, tone);

        public Task<IReadOnlyList<string>> PickFilesAsync()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Multiselect = true,
                CheckFileExists = true,
                Title = "选择要导入的 QC 或模型文件（可多选）",
                Filter = "支持的文件 (*.qc;*.glb;*.smd;*.dmx)|*.qc;*.glb;*.smd;*.dmx|QC 脚本 (*.qc)|*.qc|模型 (*.glb;*.smd;*.dmx)|*.glb;*.smd;*.dmx|所有文件 (*.*)|*.*"
            };
            var result = new List<string>();
            if (dlg.ShowDialog(this) == true && dlg.FileNames != null) result.AddRange(dlg.FileNames);
            return Task.FromResult<IReadOnlyList<string>>(result);
        }

        public Task<string> PickFolderAsync()
        {
            string result = ModernFolderPicker.Pick(this, "选择工程文件夹", _lastFolderPickDir);
            if (!string.IsNullOrEmpty(result)) _lastFolderPickDir = result;
            return Task.FromResult(result);
        }

        public Task<string> PickFileAsync(string title, string filter, string initialDir)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
            if (!string.IsNullOrEmpty(initialDir)) { try { dlg.InitialDirectory = initialDir; } catch { } }
            return Task.FromResult(dlg.ShowDialog(this) == true ? dlg.FileName : null);
        }

        public void RevealInExplorer(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return;
                if (Directory.Exists(path)) Process.Start("explorer.exe", "\"" + path + "\"");
                else if (File.Exists(path)) Process.Start("explorer.exe", "/select,\"" + path + "\"");
                else Process.Start("explorer.exe", "\"" + Path.GetDirectoryName(path) + "\"");
            }
            catch (Exception ex) { ShowToast("打开失败", ex.Message, ToastTone.Err); }
        }

        public void OpenFile(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) { ShowToast("文件不存在", path, ToastTone.Err); return; }
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            catch (Exception ex) { ShowToast("打开失败", ex.Message, ToastTone.Err); }
        }

        public void OpenSettings(int page)
        {
            if (Dialogs.IsOpen) return;
            try
            {
                if (_settingsWindow == null)
                {
                    _settingsWindow = new SettingsWindow(_vm.Settings, _vm) { Owner = this };
                    _settingsWindow.SettingsApplied += delegate { SyncAtelierMotion(); };
                    _settingsWindow.Closed += delegate { _settingsWindow = null; };
                    _settingsWindow.Show();
                }
                else
                {
                    if (_settingsWindow.WindowState == WindowState.Minimized) _settingsWindow.WindowState = WindowState.Normal;
                    _settingsWindow.Activate();
                }
                if (page >= 0) _settingsWindow.SelectPage(page);
            }
            catch (Exception ex)
            {
                ShowToast("打开设置失败", ex.Message, ToastTone.Err);
            }
        }

        public void FlashWindow()
        {
            try
            {
                if (IsActive) return;
                var fi = new FLASHWINFO
                {
                    hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle,
                    dwFlags = 0x00000002 | 0x00000004,
                    uCount = 3,
                    dwTimeout = 0
                };
                FlashWindowEx(ref fi);
            }
            catch { }
        }

        public bool AnimationsEnabled
        {
            get { try { return _settings != null && _settings.Animations && SystemParameters.ClientAreaAnimation; } catch { return true; } }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FLASHWINFO
        {
            public IntPtr hwnd;
            public uint dwFlags;
            public uint uCount;
            public uint dwTimeout;
        }

        [DllImport("user32.dll")]
        private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

        private static T FindChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null) return null;
            int n = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                var hit = child as T;
                if (hit != null) return hit;
                var deeper = FindChild<T>(child);
                if (deeper != null) return deeper;
            }
            return null;
        }
    }
}
