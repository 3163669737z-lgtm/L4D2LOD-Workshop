using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using LodStudio.Services;

namespace LodStudio.Controls
{
    /// <summary>
    /// 现代化保留比例滑条：圆角胶囊轨道 + 渐变能量填充 + 发光圆钮；
    /// 可拖动改比例（0.1% 步进），键盘 ←→ ±0.5%、Shift ±5%。
    /// </summary>
    public sealed class RatioBar : FrameworkElement
    {
        private const double HandleInset = 7.0;
        private readonly Action<double> _onBloomFrame;
        private double _ratio = 1.0;
        private double _activeLevel;
        private bool _hover;
        private bool _dragging;

        private double ActiveTarget => _hover || _dragging || IsKeyboardFocused ? 1 : 0;
        private bool CanAnimate => IsLoaded && IsVisible && SystemParameters.ClientAreaAnimation &&
                                   UiMotion.ActiveMotionTier > 0 && !UiMotion.SuppressContinuousAmbient;

        public event EventHandler<double> RatioChanged;
        public event EventHandler DragCompleted;

        public static readonly DependencyProperty RatioProperty = DependencyProperty.Register(
            "Ratio", typeof(double), typeof(RatioBar),
            new FrameworkPropertyMetadata(1.0,
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender,
                OnRatioPropertyChanged));

        public double Ratio
        {
            get { return (double)GetValue(RatioProperty); }
            set { SetValue(RatioProperty, Math.Max(0.001, Math.Min(Maximum, value))); }
        }

        /// <summary>允许拖到的最大比例（由上一级比例决定：本级不能超过上一级）。</summary>
        public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
            "Maximum", typeof(double), typeof(RatioBar), new PropertyMetadata(1.0, OnMaximumChanged));

        public double Maximum
        {
            get { return (double)GetValue(MaximumProperty); }
            set { SetValue(MaximumProperty, Math.Max(0.001, Math.Min(1.0, value))); }
        }

        private static void OnMaximumChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var bar = d as RatioBar;
            if (bar == null) return;
            double max = (double)e.NewValue;
            if (max < 0.001) max = 0.001;
            if (max > 1.0) max = 1.0;
            if (bar._ratio > max) bar.SetCurrentValue(RatioProperty, max);
        }

        private static void OnRatioPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var bar = d as RatioBar;
            if (bar == null) return;
            bar._ratio = (double)e.NewValue;
            bar.InvalidateVisual();
        }

        public RatioBar()
        {
            SnapsToDevicePixels = true;
            Height = 22;
            Focusable = true;
            FocusVisualStyle = null;
            Cursor = Cursors.Hand;
            ToolTip = "拖动改比例（键盘 ←→ 0.5%，Shift ±5%）";

            _onBloomFrame = OnBloomTick;
            IsKeyboardFocusedChanged += delegate { UpdateBloom(); };
            Loaded += delegate { UiMotion.AmbientSuppressionChanged += OnMotionChanged; };
            Unloaded += delegate
            {
                UiMotion.AmbientSuppressionChanged -= OnMotionChanged;
                RenderFrameHub.Unsubscribe(_onBloomFrame);
                _hover = false;
                _activeLevel = ActiveTarget;
            };
            IsVisibleChanged += delegate { UpdateBloom(); };
        }

        private void OnMotionChanged(object sender, EventArgs e)
        {
            if (Dispatcher.CheckAccess()) UpdateBloom();
            else Dispatcher.BeginInvoke(new Action(UpdateBloom));
        }

        private void UpdateBloom()
        {
            if (CanAnimate && _activeLevel != ActiveTarget)
                RenderFrameHub.Subscribe(_onBloomFrame);
            else
            {
                RenderFrameHub.Unsubscribe(_onBloomFrame);
                _activeLevel = ActiveTarget;
            }
            InvalidateVisual();
        }

        private void OnBloomTick(double dt)
        {
            double target = ActiveTarget;
            double step = dt / 0.115;
            double remaining = target - _activeLevel;
            _activeLevel = Math.Abs(remaining) <= step ? target : _activeLevel + Math.Sign(remaining) * step;
            UpdateBloom();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 12 || h < 8) return;

            var track = TryFindResource("Brush.Panel") as Brush ?? Brushes.LightGray;
            var subtleLine = TryFindResource("Brush.CardBorder") as Brush ?? Brushes.Gray;
            var neutralFill = TryFindResource("Brush.InkSoft") as Brush ?? Brushes.Gray;
            var signalSolid = TryFindResource("Brush.Signal") as Brush ?? Brushes.Orange;
            var panel = TryFindResource("Brush.Panel") as Brush ?? Brushes.White;

            double level = CanAnimate ? _activeLevel : ActiveTarget;
            double bloom = level * level * (3 - 2 * level);
            double trackH = 4 + bloom * 0.6;
            double y = (h - trackH) / 2.0;
            double knobR = 4.6 + bloom * 0.8;
            double usable = Math.Max(1, w - HandleInset * 2);

            // Clean track
            dc.DrawRoundedRectangle(track, new Pen(subtleLine, 0.8), new Rect(0, y, w, trackH), trackH / 2, trackH / 2);

            // 90/8/2 discipline: calm monochrome at rest, accent only on hover/drag/focus
            double cx = HandleInset + usable * _ratio;
            double fillW = Math.Min(w, Math.Max(trackH, cx));
            var fillRect = new Rect(0, y, fillW, trackH);
            dc.PushOpacity(0.55);
            dc.DrawRoundedRectangle(neutralFill, null, fillRect, trackH / 2, trackH / 2);
            dc.Pop();
            if (bloom > 0.01)
            {
                dc.PushOpacity(bloom);
                dc.DrawRoundedRectangle(signalSolid, null, fillRect, trackH / 2, trackH / 2);
                dc.Pop();
            }

            // Crisp tactile circular thumb
            var center = new Point(cx, h / 2.0);
            dc.DrawEllipse(panel, new Pen(neutralFill, 1.5), center, knobR, knobR);
            dc.DrawEllipse(neutralFill, null, center, 1.3, 1.3);
            if (bloom > 0.01)
            {
                dc.PushOpacity(bloom);
                dc.DrawEllipse(panel, new Pen(signalSolid, 1.8), center, knobR, knobR);
                dc.DrawEllipse(signalSolid, null, center, 2.1, 2.1);
                dc.Pop();
            }
        }

        protected override void OnMouseEnter(MouseEventArgs e)
        {
            _hover = true; UpdateBloom(); base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            _hover = false; UpdateBloom(); base.OnMouseLeave(e);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            Focus();
            _dragging = CaptureMouse();
            UpdateBloom();
            SetFromX(e.GetPosition(this).X);
            e.Handled = true;
            base.OnMouseLeftButtonDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragging)
            {
                SetFromX(e.GetPosition(this).X);
                e.Handled = true;
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (_dragging)
            {
                _dragging = false;
                try { ReleaseMouseCapture(); } catch { }
                UpdateBloom();
                DragCompleted?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
            }
            base.OnMouseLeftButtonUp(e);
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            if (_dragging)
            {
                _dragging = false;
                UpdateBloom();
                DragCompleted?.Invoke(this, EventArgs.Empty);
            }
            base.OnLostMouseCapture(e);
        }

        private void SetFromX(double x)
        {
            double usable = Math.Max(1, ActualWidth - HandleInset * 2);
            double r = Math.Max(0.001, Math.Min(Maximum, (x - HandleInset) / usable));
            r = Math.Round(r * 1000.0) / 1000.0;
            r = Math.Min(Maximum, Math.Max(0.001, r));
            if (Math.Abs(r - _ratio) < 1e-9) return;
            SetCurrentValue(RatioProperty, r);
            var h = RatioChanged;
            if (h != null) h(this, r);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            double step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 0.05 : 0.005;
            double next = _ratio;
            if (e.Key == Key.Left) next -= step;
            else if (e.Key == Key.Right) next += step;
            else { base.OnKeyDown(e); return; }
            next = Math.Max(0.001, Math.Min(Maximum, Math.Round(next * 1000.0) / 1000.0));
            if (Math.Abs(next - _ratio) > 1e-9)
            {
                SetCurrentValue(RatioProperty, next);
                var h = RatioChanged;
                if (h != null) h(this, next);
                DragCompleted?.Invoke(this, EventArgs.Empty);
            }
            e.Handled = true;
        }
    }
}
