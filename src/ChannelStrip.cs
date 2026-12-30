// One vertical channel: label, pan, fader with meter, level readout, mute.
using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace AppMixer
{
    class ChannelStrip : Border
    {
        public const double StripWidth = 104;

        readonly string key;
        readonly AudioEngine engine;
        readonly Fader fader = new Fader();
        readonly PanKnob pan = new PanKnob();
        readonly Meter meter = new Meter();
        readonly DeskToggle mute = new DeskToggle();
        readonly TextBlock level = Label(17, Desk.Text);
        readonly TextBlock panText = Label(11.5, Desk.TextQuiet);
        readonly TextBlock device = Label(11, Desk.TextQuiet);
        readonly Border scribble = new Border();
        DateTime lastMuteEdit = DateTime.MinValue;

        public ChannelStrip(ChannelState state, AudioEngine engine, Style muteStyle, Style focusStyle)
        {
            this.engine = engine;
            key = state.Key;
            bool master = key == null;
            string name = state.Name;

            Width = StripWidth;
            CornerRadius = new CornerRadius(6);
            Background = master ? Desk.MasterStrip : Desk.Strip;
            Margin = new Thickness(0, 0, 6, 0);
            ToolTipService.SetInitialShowDelay(this, 600);

            Grid grid = new Grid();
            for (int i = 0; i < 5; i++)
            {
                RowDefinition row = new RowDefinition();
                row.Height = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
                grid.RowDefinitions.Add(row);
            }
            Child = grid;

            // Scribble strip: the app's icon and name on a band of the app's own colour.
            BitmapSource icon = master ? null : IconLoader.Load(state.ExePath);
            Color tint = master ? Desk.Rgb(0xD5D2CA) : IconLoader.Tint(icon, name);
            Brush ink = Desk.Solid(IconLoader.Luminance(tint) > 0.36 ? Desk.SurfaceColor : Colors.White);
            scribble.Background = Desk.Solid(tint);
            scribble.CornerRadius = new CornerRadius(6, 6, 0, 0);
            scribble.Height = 78;
            StackPanel label = new StackPanel();
            label.VerticalAlignment = VerticalAlignment.Center;
            label.Margin = new Thickness(6, 0, 6, 0);
            if (icon != null)
            {
                Image image = new Image();
                image.Source = icon;
                image.Width = image.Height = 26;
                image.Margin = new Thickness(0, 0, 0, 4);
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                label.Children.Add(image);
            }
            TextBlock title = Label(13, ink);
            title.Text = name;
            title.TextWrapping = TextWrapping.Wrap;
            title.TextTrimming = TextTrimming.CharacterEllipsis;
            title.LineHeight = 15;
            title.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            title.MaxHeight = icon != null ? 30 : 45;
            label.Children.Add(title);
            scribble.Child = label;
            scribble.ToolTip = name;
            Put(grid, scribble, 0);

            StackPanel panArea = new StackPanel();
            panArea.Height = 74;
            panArea.Margin = new Thickness(0, 10, 0, 4);
            if (master)
            {
                device.TextWrapping = TextWrapping.Wrap;
                device.MaxHeight = 60;
                device.Margin = new Thickness(8, 4, 8, 0);
                panArea.Children.Add(device);
            }
            else
            {
                pan.Accent = Desk.Solid(IconLoader.Readable(tint));
                pan.FocusVisualStyle = focusStyle;
                pan.HorizontalAlignment = HorizontalAlignment.Center;
                pan.Changed += delegate(double v) { engine.SetPan(key, (float)v); ShowPan(); };
                AutomationProperties.SetName(pan, name + " pan");
                panArea.Children.Add(pan);
                panArea.Children.Add(panText);
                device.TextTrimming = TextTrimming.CharacterEllipsis;
                device.Margin = new Thickness(6, 1, 6, 0);
                panArea.Children.Add(device);
            }
            Put(grid, panArea, 1);

            StackPanel lane = new StackPanel();
            lane.Orientation = Orientation.Horizontal;
            lane.HorizontalAlignment = HorizontalAlignment.Center;
            fader.FocusVisualStyle = focusStyle;
            fader.Changed += delegate(double v) { engine.SetVolume(key, (float)v); ShowLevel(); };
            AutomationProperties.SetName(fader, name + " volume");
            lane.Children.Add(fader);
            meter.Margin = new Thickness(8, meter.Margin.Top, 0, meter.Margin.Bottom);
            lane.Children.Add(meter);
            Put(grid, lane, 2);

            level.Margin = new Thickness(0, 6, 0, 8);
            Put(grid, level, 3);

            mute.Style = muteStyle;
            mute.Content = "Mute";
            mute.FocusVisualStyle = focusStyle;
            mute.Margin = new Thickness(10, 0, 10, 10);
            AutomationProperties.SetName(mute, name + " mute");
            mute.Toggled += delegate(bool on)
            {
                lastMuteEdit = DateTime.UtcNow;
                engine.SetMute(key, on);
            };
            Put(grid, mute, 4);

            fader.Sync(state.Volume);
            pan.Sync(state.Pan);
            ShowLevel();
            ShowPan();
            Update(state);

            if (SystemParameters.ClientAreaAnimation)
                BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        }

        public string Key { get { return key; } }

        public void Update(ChannelState s)
        {
            fader.Sync(s.Volume);
            pan.Sync(s.Pan);
            ShowLevel();
            ShowPan();
            if (pan.IsEnabled != s.CanPan) { pan.IsEnabled = s.CanPan; pan.InvalidateVisual(); }
            if ((DateTime.UtcNow - lastMuteEdit).TotalMilliseconds > 400 && mute.IsChecked != s.Muted) mute.IsChecked = s.Muted;
            string where = s.Listening ? "Listening only" : s.Device ?? "";
            if (device.Text != where) { device.Text = where; device.ToolTip = s.Listening ? "Captures the output but makes no sound of its own" : where.Length > 0 ? "Playing on " + where : null; }
            scribble.Opacity = s.Active ? 1 : 0.55;
            meter.Push(s.PeakLeft, s.PeakRight);
        }

        void ShowLevel()
        {
            string text = Math.Round(fader.Value * 100).ToString("0");
            if (level.Text != text) level.Text = text;
        }

        void ShowPan()
        {
            int amount = (int)Math.Round(Math.Abs(pan.Value) * 100);
            string text = amount == 0 ? "C" : (pan.Value < 0 ? "L " : "R ") + amount;
            if (panText.Text != text) panText.Text = text;
        }

        static void Put(Grid grid, UIElement child, int row)
        {
            Grid.SetRow(child, row);
            grid.Children.Add(child);
        }

        static TextBlock Label(double size, Brush brush)
        {
            TextBlock t = new TextBlock();
            t.FontSize = size;
            t.Foreground = brush;
            t.TextAlignment = TextAlignment.Center;
            return t;
        }
    }

    static class IconLoader
    {
        public static BitmapSource Load(string path)
        {
            if (path == null) return null;
            IntPtr[] icons = new IntPtr[1];
            try
            {
                if (Native.PrivateExtractIconsW(path, 0, 64, 64, icons, new int[1], 1, 0) < 1 || icons[0] == IntPtr.Zero) return null;
                BitmapSource image = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
                return image;
            }
            catch (Exception) { return null; }
            finally { if (icons[0] != IntPtr.Zero) Native.DestroyIcon(icons[0]); }
        }

        /// <summary>The icon's dominant hue, darkened to sit behind it. Grey icons get slate.</summary>
        public static Color Tint(BitmapSource icon, string name)
        {
            Color slate = Desk.Rgb(0x4A525C);
            if (icon == null) return slate;
            FormatConvertedBitmap bgra = new FormatConvertedBitmap(icon, PixelFormats.Bgra32, null, 0);
            int stride = bgra.PixelWidth * 4;
            byte[] px = new byte[stride * bgra.PixelHeight];
            bgra.CopyPixels(px, stride, 0);

            double[] weight = new double[24];
            double total = 0;
            int opaque = 0;
            for (int i = 0; i < px.Length; i += 4)
            {
                if (px[i + 3] < 128) continue;
                opaque++;
                double h, s, v;
                ToHsv(px[i + 2], px[i + 1], px[i], out h, out s, out v);
                double w = s * v;
                if (w < 0.15) continue;
                weight[(int)(h / 15) % 24] += w;
                total += w;
            }
            if (opaque == 0 || total / opaque < 0.08) return slate;
            int best = 0;
            for (int i = 1; i < 24; i++) if (weight[i] > weight[best]) best = i;
            return FromHsv(best * 15 + 7.5, 0.62, 0.52);
        }

        /// <summary>A lighter version of a tint, for thin marks on the dark strip.</summary>
        public static Color Readable(Color c)
        {
            double h, s, v;
            ToHsv(c.R, c.G, c.B, out h, out s, out v);
            return FromHsv(h, s * 0.75, 0.92);
        }

        public static double Luminance(Color c)
        {
            return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
        }

        static double Linear(byte b)
        {
            double v = b / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }

        static void ToHsv(byte r, byte g, byte b, out double h, out double s, out double v)
        {
            double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
            v = max / 255;
            s = max == 0 ? 0 : d / max;
            h = d == 0 ? 0 : max == r ? 60 * (((g - b) / d + 6) % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        }

        static Color FromHsv(double h, double s, double v)
        {
            double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
            double r = h < 60 || h >= 300 ? c : h < 120 || h >= 240 ? x : 0;
            double g = h >= 60 && h < 180 ? c : h < 240 ? x : 0;
            double b = h >= 180 && h < 300 ? c : h >= 120 ? x : 0;
            return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
        }
    }
}
