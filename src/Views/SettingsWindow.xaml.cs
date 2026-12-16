using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LodStudio.Controls;
using LodStudio.Engine;
using LodStudio.Services;
using LodStudio.ViewModels;
using LodStudio.Views.Settings;

namespace LodStudio.Views
{
    /// <summary>左导航的一项（图标 + 12.5 号文字，44 高）。</summary>
    public sealed class NavEntry
    {
        public IconKind Icon { get; private set; }
        public string Title { get; private set; }

        public NavEntry(IconKind icon, string title)
        {
            Icon = icon;
            Title = title;
        }
    }

    /// <summary>
    /// 设置窗口（非模态，由主窗口以 Owner 方式打开）：
    /// 自绘标题栏（48）+ 左导航 208 + 右侧滚动内容（页边 24、最大宽 620）+ 底栏 56。
    ///
    /// 数据流：任何控件改动 → 写 <see cref="Settings"/> 字段 → SettingsStore.Save + shell.OnSettingsChanged()
    /// → 标题栏右侧「已保存」脉冲（900ms，尊重动效开关）。窗口本身不持久化任何新字段，
    /// 上次页签只存在进程内的静态字段里。
    /// </summary>
    public partial class SettingsWindow : Window
    {
        /// <summary>上次打开的页签：只在本次进程内有效（不写进 settings.ini）。</summary>
        private static int _lastPageIndex;

        private readonly AppSettings _settings;
        private readonly ShellViewModel _shell;
        private readonly List<SettingsPageBase> _pages = new List<SettingsPageBase>();
        private readonly DispatcherTimer _savedTimer;

        private SettingsPageEngine _pageEngine;
        private SettingsPageGeneral _pageGeneral;
        private SettingsPageAdvanced _pageAdvanced;
        private SettingsPageAppearance _pageAppearance;
        private SettingsPageDiagnostics _pageDiagnostics;


        public SettingsWindow(AppSettings settings, ShellViewModel shell)
            : this(settings, shell, constrainMaximized: true) { }

        internal SettingsWindow(AppSettings settings, ShellViewModel shell, bool constrainMaximized)
        {
            InitializeComponent();

            _settings = settings ?? (shell != null ? shell.Settings : new AppSettings());
            _shell = shell;
            WindowGlass.Attach(this);
            if (_shell != null) WindowWorkArea.Track(this, constrainMaximized);

            try { Icon = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute)); }
            catch { }

            _savedTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(900)
            };
            _savedTimer.Tick += OnSavedTimerTick;

            BuildNav();
            BuildPages();

            NavList.SelectionChanged += OnNavSelectionChanged;
            KeyDown += OnWindowKeyDown;
            Loaded += OnWindowLoaded;
            Closed += OnWindowClosed;
            StateChanged += OnWindowStateChanged;
            ThemeService.ThemeChanged += OnThemeChanged;

            int page = Math.Max(0, Math.Min(_pages.Count - 1, _lastPageIndex));
            NavList.SelectedIndex = page;
            ShowPage(page);
        }

        // ─────────────────────────── 公开状态 / 协作 ───────────────────────────

        public AppSettings Settings { get { return _settings; } }
        public ShellViewModel Shell { get { return _shell; } }
        public event EventHandler SettingsApplied;

        /// <summary>切到指定页（0 引擎 / 1 常规 / 2 LOD 高级 / 3 外观 / 4 诊断）。</summary>
        public void SelectPage(int page)
        {
            if (_pages.Count == 0) return;
            int index = Math.Max(0, Math.Min(_pages.Count - 1, page));
            if (NavList.SelectedIndex != index) NavList.SelectedIndex = index;
            else ShowPage(index);
        }

        /// <summary>当前页内容的总高（DIP）——预览脚本用来核对"能不能一屏放下"。</summary>
        public double PageContentHeight
        {
            get { try { return PageHost.DesiredSize.Height; } catch { return 0; } }
        }

        /// <summary>内容区可视高度（DIP）。</summary>
        public double PageViewportHeight
        {
            get { try { return PageScroll.ViewportHeight; } catch { return 0; } }
        }

        /// <summary>把当前页滚到指定偏移（设置页较长时用）。</summary>
        public void ScrollPageTo(double offset)
        {
            try
            {
                PageScroll.ScrollToVerticalOffset(offset);
                PageScroll.UpdateLayout();
                UiCapture.DoEvents(1);
            }
            catch { }
        }

        /// <summary>把当前页滚到底。仅测试/预览脚本使用。</summary>
        public void ScrollPageToEnd()
        {
            try
            {
                PageScroll.ScrollToEnd();
                PageScroll.UpdateLayout();
                UiCapture.DoEvents(1);
            }
            catch { }
        }

        /// <summary>运行诊断页的诊断（预览脚本用；主窗口自己的诊断走 shell.RunDiagnosticsAsync）。</summary>
        public Task RunDiagnosticsAsync()
        {
            if (_pageDiagnostics == null) return Task.Delay(0);
            return _pageDiagnostics.RunDiagnosticsAsync();
        }

        /// <summary>统一保存路径：写盘 + 通知主窗口 + 闪「已保存」。</summary>
        internal void Apply(bool warn)
        {
            if (_settings == null) return;
            try { SettingsStore.Save(_settings); } catch { }
            try { if (_shell != null) _shell.OnSettingsChanged(); } catch { }
            try { SettingsApplied?.Invoke(this, EventArgs.Empty); } catch { }
            FlashSaved(warn);
        }

        // ─────────────────────────── 初始化 ───────────────────────────

        private void BuildNav()
        {
            NavList.ItemsSource = new List<NavEntry>
            {
                new NavEntry(IconKind.Gauge, "引擎与编译"),
                new NavEntry(IconKind.Settings, "常规与备份"),
                new NavEntry(IconKind.Layers, "减面与策略"),
                new NavEntry(IconKind.Sun, "外观与动效"),
                new NavEntry(IconKind.Shield, "环境诊断")
            };
        }

        private void BuildPages()
        {
            _pageEngine = new SettingsPageEngine();
            _pageGeneral = new SettingsPageGeneral();
            _pageAdvanced = new SettingsPageAdvanced();
            _pageAppearance = new SettingsPageAppearance();
            _pageDiagnostics = new SettingsPageDiagnostics();

            _pages.Add(_pageEngine);
            _pages.Add(_pageGeneral);
            _pages.Add(_pageAdvanced);
            _pages.Add(_pageAppearance);
            _pages.Add(_pageDiagnostics);

            foreach (var page in _pages)
            {
                page.Visibility = Visibility.Collapsed;
                PageHost.Children.Add(page);
                page.Attach(this);
            }
        }

        private void ShowPage(int index)
        {
            if (index < 0 || index >= _pages.Count) return;
            bool switching = IsLoaded && index != _lastPageIndex;
            double offsetY = index >= _lastPageIndex ? 6 : -6;
            for (int i = 0; i < _pages.Count; i++)
                _pages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
            try { PageScroll.ScrollToTop(); } catch { }
            _pages[index].OnPageShown();
            UpdateNavIndicator(index, switching);
            if (switching)
                UiMotion.PlayViewEnter(_pages[index], AnimationsEnabled, 0, offsetY, 110);
            _lastPageIndex = index;
        }

        private void UpdateNavIndicator(int index, bool animate)
        {
            if (NavIndicator == null || index < 0) return;
            double targetY = index * 44.0 + 14.0;
            try
            {
                var item = NavList.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement;
                if (item != null && item.ActualHeight > 0 && NavList.ActualHeight > 0)
                {
                    Point p = item.TranslatePoint(new Point(0, (item.ActualHeight - NavIndicator.Height) / 2.0), NavList);
                    if (!double.IsNaN(p.Y) && !double.IsInfinity(p.Y)) targetY = p.Y;
                }
            }
            catch { }
            UiMotion.GlideNavIndicator(NavIndicator, targetY, NavIndicator.Height, animate && AnimationsEnabled);
        }

        /// <summary>主题变化（含主窗口的菜单/快捷键切换）后，所有页同步一次控件状态与色块数值。</summary>
        private void OnThemeChanged(object sender, EventArgs e)
        {
            for (int i = 0; i < _pages.Count; i++)
            {
                try { _pages[i].SyncFromSettings(); } catch { }
            }
        }

        private void OnNavSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (NavList.SelectedIndex < 0) return;
            ShowPage(NavList.SelectedIndex);
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            UpdateNavIndicator(Math.Max(0, NavList.SelectedIndex), false);
            UiMotion.PlayViewEnter(RootBorder, AnimationsEnabled, 0, 6, 110);
            // 键盘优先：打开即可用 ↑↓ 切页
            try { NavList.Focus(); } catch { }
        }

        private void OnWindowClosed(object sender, EventArgs e)
        {
            try { ThemeService.ThemeChanged -= OnThemeChanged; } catch { }
            try { _savedTimer.Stop(); } catch { }
        }

        private void OnWindowStateChanged(object sender, EventArgs e)
        {
            try
            {
                if (WindowState == WindowState.Maximized)
                {
                    RootBorder.BorderThickness = new Thickness(0);
                    RootBorder.Margin = new Thickness(0);
                }
                else
                {
                    RootBorder.BorderThickness = new Thickness(1);
                    RootBorder.Margin = new Thickness(0);
                }
            }
            catch { }
        }

        // ─────────────────────────── 键盘 / 按钮 ───────────────────────────

        private void OnWindowKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Handled || e.Key != Key.Escape) return;
            // 下拉框展开时 Esc 已被下拉框自己处理（不会走到这里）；这里只关窗口
            e.Handled = true;
            Close();
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnOpenSettingsFolderClick(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_shell != null) _shell.OpenSettingsFolder();
                else Process.Start("explorer.exe", "\"" + AppInfo.SettingsDir + "\"");
            }
            catch (Exception ex)
            {
                if (_shell != null) _shell.Toast("打开设置文件夹失败", ex.Message, ToastTone.Err);
            }
        }

        // ─────────────────────────── 「已保存」脉冲 ───────────────────────────

        internal bool AnimationsEnabled
        {
            get { try { return _settings != null && _settings.Animations && SystemParameters.ClientAreaAnimation; } catch { return true; } }
        }

        /// <summary>标题栏右侧闪一下「已保存」：900ms，warn=true 用 Warn 色（关备份/开覆盖等需要留意的改动）。</summary>
        internal void FlashSaved(bool warn)
        {
            _savedTimer.Stop();
            SavedText.Text = warn ? "已保存 · 注意" : "已保存";
            SavedPill.SetResourceReference(Border.BackgroundProperty, warn ? "Brush.WarnSoft" : "Brush.OkSoft");
            SavedText.SetResourceReference(TextBlock.ForegroundProperty, warn ? "Brush.Warn" : "Brush.Ok");
            SavedIcon.Kind = warn ? IconKind.Warning : IconKind.Check;
            SavedIcon.SetResourceReference(LodStudio.Controls.Icon.IconBrushProperty, warn ? "Brush.Warn" : "Brush.Ok");

            SavedPill.Opacity = 1;
            if (AnimationsEnabled && !UiMotion.SuppressContinuousAmbient)
            {
                SavedPill.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(90)) { FillBehavior = FillBehavior.Stop });
                var pop = new DoubleAnimation(0.92, 1, TimeSpan.FromMilliseconds(160))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                };
                SavedScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
                SavedScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
            }
            else
            {
                SavedPill.BeginAnimation(OpacityProperty, null);
                SavedScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                SavedScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            }
            _savedTimer.Start();
        }

        private void OnSavedTimerTick(object sender, EventArgs e)
        {
            _savedTimer.Stop();
            SavedPill.Opacity = 0;
            if (AnimationsEnabled && !UiMotion.SuppressContinuousAmbient)
                SavedPill.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140)) { FillBehavior = FillBehavior.Stop });
        }

        // ─────────────────────────── 数字输入框（各页共用） ───────────────────────────

        /// <summary>
        /// 给数字框挂上"只能输数字、上下键增减（Shift ×10）、失焦/回车提交并按范围夹紧"的行为。
        /// 非法输入在失焦时回退到当前值，并把边框闪成 Err 色。
        /// </summary>
        internal void AttachNumberBox(TextBox box, int min, int max, Func<int> get, Action<int> set, bool warn)
        {
            if (box == null || get == null || set == null) return;
            bool updating = false;
            Action commit = null;
            commit = delegate
            {
                if (updating) return;
                updating = true;
                try
                {
                    string raw = (box.Text ?? "").Trim();
                    int parsed;
                    bool ok = int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed);
                    int value = ok ? parsed : get();
                    int clamped = Math.Max(min, Math.Min(max, value));
                    bool invalid = !ok || clamped != value;
                    box.Text = clamped.ToString(CultureInfo.InvariantCulture);
                    if (invalid) box.SetResourceReference(Control.BorderBrushProperty, "Brush.Err");
                    else box.ClearValue(Control.BorderBrushProperty);
                    if (clamped != get())
                    {
                        set(clamped);
                        Apply(warn);
                    }
                }
                finally { updating = false; }
            };

            box.PreviewTextInput += delegate(object sender, TextCompositionEventArgs e)
            {
                foreach (char c in e.Text)
                {
                    if (!char.IsDigit(c)) { e.Handled = true; return; }
                }
            };
            box.PreviewKeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Up || e.Key == Key.Down)
                {
                    int current;
                    if (!int.TryParse((box.Text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out current))
                        current = get();
                    int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10 : 1;
                    int next = e.Key == Key.Up ? current + step : current - step;
                    next = Math.Max(min, Math.Min(max, next));
                    box.Text = next.ToString(CultureInfo.InvariantCulture);
                    commit();
                    e.Handled = true;
                }
                else if (e.Key == Key.Enter)
                {
                    commit();
                    e.Handled = true;
                }
            };
            box.LostFocus += delegate { commit(); };
            box.GotKeyboardFocus += delegate { box.SelectAll(); };
        }
    }
}
