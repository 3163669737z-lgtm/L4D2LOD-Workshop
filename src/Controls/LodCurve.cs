using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using LodStudio.Services;
using LodStudio.ViewModels;

namespace LodStudio.Controls
{
    // Interactive LOD step-function retention curve.
    public sealed class LodCurve : Control
    {
        private const double AxisWidth = 36;
        private double SwitchSpan => (ActualWidth - AxisWidth - 8) * 0.88;

        public LodCurve()
        {
            Loaded += (s, e) => ThemeService.ThemeChanged += OnThemeChanged;
            Unloaded += (s, e) => ThemeService.ThemeChanged -= OnThemeChanged;
        }

        private void OnThemeChanged(object sender, EventArgs e) => InvalidateVisual();

        public static readonly DependencyProperty GuideProperty = DependencyProperty.Register(
            nameof(Guide), typeof(string), typeof(LodCurve), new PropertyMetadata(IdleGuide));
        private const string IdleGuide = "悬停查看档位 · 上下拖动调整";
        public string Guide
        {
            get => (string)GetValue(GuideProperty);
            private set => SetValue(GuideProperty, value);
        }

        private int active = -1;
        private double proposed;
        private double origin;
        private double PlotHeight => ActualHeight - 34;
        private LodPlanViewModel Editor => DataContext as LodPlanViewModel;

        private int Hit(Point p)
        {
            var levels = Editor?.Levels;
            if (levels == null || levels.Count == 0 || !Editor.IsValid || Editor.IsLocked || Editor.IsAutomatic ||
                SwitchSpan <= 0 || PlotHeight <= 0) return -1;
            if (p.Y < 0 || p.Y > ActualHeight - 16) return -1;
            int nearest = -1;
            double radius = 16;
            for (int i = 0; i < levels.Count; ++i)
            {
                var center = new Point(AxisWidth + SwitchSpan * levels[i].Distance / levels[levels.Count - 1].Distance,
                    12 + PlotHeight * (1 - levels[i].Ratio));
                // A narrow x target runs the height of the plot. Use y to disambiguate close switches.
                double distance = Math.Abs(center.X - p.X) + Math.Abs(center.Y - p.Y) * 0.1;
                if (distance >= radius) continue;
                nearest = i;
                radius = distance;
            }
            return nearest;
        }

        private void Highlight(int index)
        {
            active = index;
            Cursor = index < 0 ? null : Cursors.SizeNS;
            if (index < 0) Guide = IdleGuide;
            else
            {
                var level = Editor.Levels[index];
                double percent = IsMouseCaptured ? proposed * 100 : level.RatioPercent;
                Guide = $"第 {index + 1} 档  ·  {level.Distance:0.##} HU  ·  {percent:0.#}%";
            }
            InvalidateVisual();
        }

        public void Refresh()
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
            Highlight(-1);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Point point = e.GetPosition(this);
            int index = Hit(point);
            if (index < 0 || !CaptureMouse()) return;
            origin = point.Y;
            proposed = Editor.Levels[index].Ratio;
            Highlight(index);
            e.Handled = true;
        }

        // Preview locally. A click or cancelled drag must not invalidate a scanned plan.
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var point = e.GetPosition(this);
            if (!IsMouseCaptured)
            {
                int hit = Hit(point);
                if (active != hit) Highlight(hit);
                return;
            }
            if (active < 0 || active >= Editor.Levels.Count || PlotHeight <= 0) return;
            var levels = Editor.Levels;
            double current = levels[active].Ratio;
            double min = active + 1 < levels.Count ? Math.Min(current, levels[active + 1].Ratio + 0.01) : 0.001;
            double next = Math.Round(current + (origin - point.Y) / PlotHeight, 2);
            proposed = Math.Abs(origin - point.Y) < 2 ? current :
                Math.Max(min, Math.Min(levels[active].MaxRatio, next));
            Highlight(active);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!IsMouseCaptured) return;
            int index = active;
            ReleaseMouseCapture();
            if (IsEnabled && Editor?.IsLocked == false && index >= 0 && index < Editor.Levels.Count &&
                proposed != Editor.Levels[index].Ratio) Editor.SetRatio(index, proposed);
            e.Handled = true;
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (!IsMouseCaptured) Highlight(-1);
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            Highlight(-1);
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            var levels = (DataContext as LodPlanViewModel)?.Levels;
            if (levels == null || levels.Count == 0 || ActualWidth < 120 || PlotHeight <= 0) return;
            double last = levels[levels.Count - 1].Distance;
            if (!(last > 0) || double.IsInfinity(last)) return;
            var signal = (Brush)FindResource("Brush.Signal");
            var gridBrush = TryFindResource("Brush.SubtleLine") as Brush ?? (Brush)FindResource("Brush.ChartGrid");
            var grid = new Pen(gridBrush, 1)
                { DashStyle = new DashStyle(new[] { 3.0, 4.0 }, 0) };
            var stroke = new Pen(signal, 1.75) { LineJoin = PenLineJoin.Round };
            var face = new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            var boldFace = new Typeface(FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            double left = AxisWidth, right = ActualWidth - 4, bottom = ActualHeight - 22;
            double Y(double ratio) => bottom - (bottom - 12) * ratio;
            FormattedText Label(string text) => new FormattedText(text, CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, face, 10.5, Foreground, dpi);
            foreach (double tick in new[] { 0.0, 0.5, 1.0 })
            {
                dc.DrawLine(grid, new Point(left, Y(tick)), new Point(right, Y(tick)));
                dc.DrawText(Label((tick * 100) + "%"), new Point(0, Y(tick) - 7));
            }
            // Keep the exact discontinuities: the engine switches meshes at these distances.
            var nodes = new Point[levels.Count];
            var trace = new StreamGeometry();
            var area = new StreamGeometry();
            using (var path = trace.Open())
            using (var fill = area.Open())
            {
                var start = new Point(left, Y(1));
                path.BeginFigure(start, false, false);
                fill.BeginFigure(start, true, true);
                void Segment(Point to)
                {
                    path.LineTo(to, true, false);
                    fill.LineTo(to, true, false);
                }

                double x = left, y = start.Y, nextLabel = left;
                for (int i = 0; i < levels.Count; i++)
                {
                    var level = levels[i];
                    double nx = left + SwitchSpan * level.Distance / last;
                    double ny = Y(i == active && IsMouseCaptured ? proposed : level.Ratio);
                    if (!(nx >= x && nx <= right && ny >= 0 && ny <= bottom)) return;
                    nodes[i] = new Point(nx, ny);
                    Segment(new Point(nx, y));
                    Segment(nodes[i]);
                    var text = Label(level.Distance.ToString("0.##"));
                    double labelX = Math.Min(nx - text.Width / 2, right - text.Width);
                    if (labelX >= nextLabel)
                    {
                        dc.DrawText(text, new Point(labelX, bottom + 4));
                        nextLabel = labelX + text.Width + 5;
                    }
                    x = nx;
                    y = ny;
                }
                Segment(new Point(right, y));
                fill.LineTo(new Point(right, bottom), true, false);
                fill.LineTo(new Point(left, bottom), true, false);
            }
            if (signal is SolidColorBrush accent)
            {
                var top = accent.Color;
                top.A = 36;
                var clear = top;
                clear.A = 0;
                dc.DrawGeometry(new LinearGradientBrush(top, clear, 90), null, area);
            }
            dc.DrawGeometry(null, stroke, trace);

            // Hide idle dots; show refined active point + crosshair + crisp L2 tooltip only on hover/drag
            if (active < 0 || active >= nodes.Length) return;
            var node = nodes[active];
            var panelBrush = (Brush)FindResource("Brush.Panel");
            dc.PushOpacity(0.38);
            dc.DrawLine(new Pen(signal, 1) { DashStyle = new DashStyle(new[] { 2.0, 3.0 }, 0) }, new Point(node.X, 6), new Point(node.X, bottom));
            dc.Pop();
            dc.DrawEllipse(panelBrush, new Pen(signal, 2.0), node, 4.5, 4.5);

            var activeLevel = levels[active];
            double pct = IsMouseCaptured ? proposed * 100 : activeLevel.RatioPercent;
            var inkBrush = TryFindResource("Brush.Ink") as Brush ?? Foreground;
            var tipText = new FormattedText(
                $"{activeLevel.Distance:0.##} HU · {pct:0.#}%",
                CultureInfo.CurrentCulture, FlowDirection.LeftToRight, boldFace, 10.5, inkBrush, dpi);
            double padX = 7, padY = 3;
            double boxW = tipText.Width + padX * 2;
            double boxH = tipText.Height + padY * 2;
            double boxX = Math.Max(left + 2, Math.Min(right - boxW - 2, node.X - boxW / 2));
            double boxY = node.Y - boxH - 9;
            if (boxY < 2) boxY = Math.Min(bottom - boxH - 2, node.Y + 9);
            var tipBg = TryFindResource("Brush.GlassElevated") as Brush ?? panelBrush;
            var tipBorder = TryFindResource("Brush.CardBorder") as Brush ?? gridBrush;
            dc.DrawRoundedRectangle(tipBg, new Pen(tipBorder, 1), new Rect(boxX, boxY, boxW, boxH), 6, 6);
            dc.DrawText(tipText, new Point(boxX + padX, boxY + padY));
        }
    }
}
