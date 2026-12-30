// Hand-drawn mixer controls: fader, pan knob and level meter.
using System;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace AppMixer
{
    static class Desk
    {
        public static readonly Color SurfaceColor = Rgb(0x1B1D20);
        public static readonly Brush Surface = Solid(0x1B1D20);
        public static readonly Brush Strip = Solid(0x26292D);
        public static readonly Brush MasterStrip = Solid(0x303439);
        public static readonly Brush Slot = Solid(0x0E0F11);
        public static readonly Brush Tick = Solid(0x5C626A);
        public static readonly Brush Text = Solid(0xECEAE4);
        public static readonly Brush TextQuiet = Solid(0xA9AEB5);
        public static readonly Brush Cap = Solid(0xD5D2CA);
        public static readonly Brush CapEdge = Solid(0xA5A29B);
        public static readonly Brush CapLine = Solid(0x1B1D20);
        public static readonly Brush Unlit = Solid(0x34383D);
        public static readonly Brush Green = Solid(0x58B56B);
        public static readonly Brush Amber = Solid(0xE3B341);
        public static readonly Brush Red = Solid(0xE5534B);
        public static readonly FontFamily Font = new FontFamily("Bahnschrift, Segoe UI");

        public static Color Rgb(int v) { return Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v); }
        public static Brush Solid(int v) { return Solid(Rgb(v)); }
        public static Brush Solid(Color c)
        {
            SolidColorBrush b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }
    }

    /// <summary>Shared input handling. Changed fires only for changes the user makes.</summary>
    abstract class DeskControl : RangeBase
    {
        public event Action<double> Changed;
        DateTime lastEdit = DateTime.MinValue;
        bool syncing;
        double dragStartValue;
        Point dragStart;

        protected double ResetValue;

        protected DeskControl()
        {
            Focusable = true;
            Cursor = Cursors.Hand;
            SnapsToDevicePixels = true;
        }

        /// <summary>Takes a value from Windows, unless the user is mid-gesture.</summary>
        public void Sync(double value)
        {
            if (IsMouseCaptured || (DateTime.UtcNow - lastEdit).TotalMilliseconds < 400) return;
            if (Math.Abs(value - Value) < 0.0005) return;
            syncing = true;
            Value = value;
            syncing = false;
        }

        protected override void OnValueChanged(double oldValue, double newValue)
        {
            base.OnValueChanged(oldValue, newValue);
            InvalidateVisual();
            if (syncing) return;
            lastEdit = DateTime.UtcNow;
            if (Changed != null) Changed(newValue);
        }

        protected abstract double DragValue(double startValue, Vector moved);

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            Focus();
            e.Handled = true;
            if (e.ClickCount == 2) { Value = ResetValue; return; }
            dragStart = e.GetPosition(this);
            dragStartValue = Value;
            CaptureMouse();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!IsMouseCaptured) return;
            Value = Math.Max(Minimum, Math.Min(Maximum, DragValue(dragStartValue, e.GetPosition(this) - dragStart)));
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (IsMouseCaptured) ReleaseMouseCapture();
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            Value += e.Delta / 120.0 * SmallChange; // fast scrolling arrives as one large delta
            e.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            e.Handled = true;
            switch (e.Key)
            {
                case Key.Up: case Key.Right: Value += SmallChange; break;
                case Key.Down: case Key.Left: Value -= SmallChange; break;
                case Key.PageUp: Value += LargeChange; break;
                case Key.PageDown: Value -= LargeChange; break;
                case Key.Home: Value = Minimum; break;
                case Key.End: Value = Maximum; break;
                default: e.Handled = false; break;
            }
        }

        protected override AutomationPeer OnCreateAutomationPeer() { return new DeskPeer(this); }

        class DeskPeer : RangeBaseAutomationPeer
        {
            public DeskPeer(RangeBase owner) : base(owner) { }
            protected override AutomationControlType GetAutomationControlTypeCore() { return AutomationControlType.Slider; }
        }
    }

    /// <summary>Reports every toggle, including ones from screen readers, which skip Click.</summary>
    class DeskToggle : ToggleButton
    {
        public event Action<bool> Toggled;

        protected override void OnToggle()
        {
            base.OnToggle();
            if (Toggled != null) Toggled(IsChecked == true);
        }
    }

    class Fader : DeskControl
    {
        const double CapHeight = 34, CapWidth = 30;

        public Fader()
        {
            Minimum = 0; Maximum = 1; SmallChange = 0.02; LargeChange = 0.1;
            ResetValue = 1;
            Value = 1;
            Width = 46;
        }

        /// <summary>Space above and below the cap's travel; the meter uses the same inset.</summary>
        public static double Inset { get { return CapHeight / 2; } }

        double Travel { get { return Math.Max(1, ActualHeight - CapHeight); } }

        protected override double DragValue(double start, Vector moved) { return start - moved.Y / Travel; }

        protected override void OnRender(DrawingContext dc)
        {
            double mid = Math.Round(ActualWidth / 2);
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            for (int i = 0; i <= 10; i++)
            {
                double y = Math.Round(Inset + Travel * i / 10);
                double half = i % 5 == 0 ? 17 : 11;
                dc.DrawRectangle(Desk.Tick, null, new Rect(mid - half, y, half * 2, 1));
            }
            dc.DrawRoundedRectangle(Desk.Slot, null, new Rect(mid - 3, Inset - 6, 6, Travel + 12), 3, 3);

            double top = Math.Round((1 - Value) * Travel);
            Rect cap = new Rect(mid - CapWidth / 2, top, CapWidth, CapHeight);
            dc.DrawRoundedRectangle(Desk.CapEdge, null, cap, 4, 4);
            dc.DrawRectangle(Desk.Cap, null, new Rect(cap.X, top + 6, CapWidth, CapHeight - 12));
            dc.DrawRectangle(Desk.CapLine, null, new Rect(cap.X, top + CapHeight / 2 - 1, CapWidth, 2));
        }
    }

    class PanKnob : DeskControl
    {
        const double Sweep = 135; // degrees either side of straight up
        Brush accent = Desk.Text;

        public PanKnob()
        {
            Minimum = -1; Maximum = 1; SmallChange = 0.05; LargeChange = 0.25;
            Width = Height = 40;
        }

        public Brush Accent { set { accent = value; InvalidateVisual(); } }

        protected override double DragValue(double start, Vector moved)
        {
            double v = start + (moved.X - moved.Y) / 90;
            return Math.Abs(v) < 0.06 ? 0 : v; // easy to land on centre
        }

        protected override void OnRender(DrawingContext dc)
        {
            Point c = new Point(ActualWidth / 2, ActualHeight / 2);
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            dc.DrawGeometry(null, new Pen(Desk.Slot, 4), Arc(c, 17, -Sweep, Sweep));
            if (IsEnabled && Math.Abs(Value) > 0.005)
                dc.DrawGeometry(null, new Pen(accent, 4), Arc(c, 17, Math.Min(0, Value * Sweep), Math.Max(0, Value * Sweep)));
            dc.DrawEllipse(IsEnabled ? Desk.CapEdge : Desk.Unlit, null, c, 12, 12);
            Pen pointer = new Pen(IsEnabled ? Desk.CapLine : Desk.Tick, 2.5);
            dc.DrawLine(pointer, At(c, 4, Value * Sweep), At(c, 11, Value * Sweep));
        }

        static Point At(Point c, double r, double degrees)
        {
            double a = degrees * Math.PI / 180;
            return new Point(c.X + r * Math.Sin(a), c.Y - r * Math.Cos(a));
        }

        static Geometry Arc(Point c, double r, double from, double to)
        {
            StreamGeometry g = new StreamGeometry();
            using (StreamGeometryContext s = g.Open())
            {
                s.BeginFigure(At(c, r, from), false, false);
                s.ArcTo(At(c, r, to), new Size(r, r), 0, to - from > 180, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            return g;
        }
    }

    /// <summary>Stereo segmented meter, -54 dB to 0 dB, with a falling needle and peak hold.</summary>
    class Meter : FrameworkElement
    {
        const double SegmentPitch = 5, Bar = 6, Gap = 2, FloorDb = -54;
        readonly double[] level = new double[2];
        readonly double[] hold = new double[2];
        readonly int[] holdFrames = new int[2];
        readonly int[] drawn = { -1, -1, -1, -1 };

        public Meter()
        {
            Width = Bar * 2 + Gap;
            Margin = new Thickness(0, Fader.Inset, 0, Fader.Inset);
            IsHitTestVisible = false;
        }

        int Segments { get { return Math.Max(1, (int)(ActualHeight / SegmentPitch)); } }

        public void Push(float left, float right)
        {
            Step(0, left);
            Step(1, right);
            int n = Segments;
            int a = Lit(level[0], n), b = Lit(level[1], n), c = Lit(hold[0], n), d = Lit(hold[1], n);
            if (a == drawn[0] && b == drawn[1] && c == drawn[2] && d == drawn[3]) return;
            drawn[0] = a; drawn[1] = b; drawn[2] = c; drawn[3] = d;
            InvalidateVisual();
        }

        void Step(int i, float peak)
        {
            double db = peak <= 0.0001f ? FloorDb : 20 * Math.Log10(peak);
            double target = Math.Max(0, Math.Min(1, 1 - db / FloorDb));
            level[i] = Math.Max(target, level[i] - 0.03);
            if (level[i] >= hold[i]) { hold[i] = level[i]; holdFrames[i] = 30; }
            else if (holdFrames[i] > 0) holdFrames[i]--;
            else hold[i] = Math.Max(level[i], hold[i] - 0.02);
        }

        static int Lit(double v, int n) { return (int)Math.Round(v * n); }

        protected override void OnRender(DrawingContext dc)
        {
            int n = Segments;
            for (int ch = 0; ch < 2; ch++)
            {
                int lit = Lit(level[ch], n), held = Lit(hold[ch], n);
                for (int s = 0; s < n; s++)
                {
                    double db = FloorDb * (1 - (s + 1.0) / n);
                    bool on = s < lit || (held > 0 && s == held - 1);
                    Brush brush = !on ? Desk.Unlit : db > -3 ? Desk.Red : db > -12 ? Desk.Amber : Desk.Green;
                    dc.DrawRectangle(brush, null, new Rect(ch * (Bar + Gap), ActualHeight - (s + 1) * SegmentPitch + 1, Bar, SegmentPitch - 1));
                }
            }
        }
    }
}
