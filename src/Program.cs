// Window, settings and startup.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.Versioning;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

[assembly: AssemblyTitle("App Mixer")]
[assembly: AssemblyProduct("App Mixer")]
[assembly: AssemblyVersion("1.0.2.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace AppMixer
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool first;
            using (Mutex mutex = new Mutex(true, "AppMixer.SingleInstance", out first))
            {
                if (!first)
                {
                    IntPtr other = Native.FindWindow(null, MixerWindow.WindowTitle);
                    if (other != IntPtr.Zero)
                    {
                        if (Native.IsIconic(other)) Native.ShowWindow(other, 9);
                        Native.SetForegroundWindow(other);
                    }
                    return;
                }
                new Application().Run(new MixerWindow());
            }
        }
    }

    /// <summary>Plain key=value file kept beside the exe, so the whole tool is one movable folder.</summary>
    class Settings
    {
        readonly string file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "mixer-settings.txt");
        public readonly Dictionary<string, float> Pans = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<string> Listeners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public bool OnTop;
        public bool ShowQuiet;
        public double? Left, Top, Height;

        public Settings()
        {
            string[] lines;
            try { lines = File.ReadAllLines(file); }
            catch (Exception) { return; }
            foreach (string line in lines)
            {
                int eq = line.LastIndexOf('=');
                if (eq < 1) continue;
                string name = line.Substring(0, eq);
                double value;
                if (!double.TryParse(line.Substring(eq + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out value)) continue;
                if (name == "ontop") OnTop = value != 0;
                else if (name == "showquiet") ShowQuiet = value != 0;
                else if (name == "left") Left = value;
                else if (name == "top") Top = value;
                else if (name == "height") Height = value;
                else if (name.StartsWith("listens|")) Listeners.Add(name.Substring(8));
                else if (name.StartsWith("pan|")) Pans[name.Substring(4)] = (float)Math.Max(-1, Math.Min(1, value));
            }
        }

        public void Save()
        {
            List<string> lines = new List<string>();
            Add(lines, "ontop", OnTop ? 1 : 0);
            Add(lines, "showquiet", ShowQuiet ? 1 : 0);
            if (Left.HasValue) Add(lines, "left", Left.Value);
            if (Top.HasValue) Add(lines, "top", Top.Value);
            if (Height.HasValue) Add(lines, "height", Height.Value);
            foreach (KeyValuePair<string, float> p in Pans) Add(lines, "pan|" + p.Key, p.Value);
            foreach (string key in Listeners) Add(lines, "listens|" + key, 1);
            try { File.WriteAllLines(file, lines.ToArray()); }
            catch (Exception) { } // read-only folder: the mixer still works, it just forgets
        }

        static void Add(List<string> lines, string name, double value)
        {
            lines.Add(name + "=" + value.ToString("0.###", CultureInfo.InvariantCulture));
        }
    }

    class MixerWindow : Window
    {
        public const string WindowTitle = "App Mixer";

        readonly Settings settings = new Settings();
        readonly AudioEngine engine;
        readonly StackPanel strips = new StackPanel();
        readonly Border masterHolder = new Border();
        readonly TextBlock empty = new TextBlock();
        readonly DeskToggle quiet = new DeskToggle();
        readonly DeskToggle onTop = new DeskToggle();
        readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Render);
        readonly DispatcherTimer saveTimer = new DispatcherTimer();
        readonly Dictionary<string, ChannelStrip> byKey = new Dictionary<string, ChannelStrip>();
        readonly Style muteStyle, footerStyle, focusStyle;
        ChannelStrip master;
        MixerState shown;

        public MixerWindow()
        {
            Title = WindowTitle;
            Background = Desk.Surface;
            FontFamily = Desk.Font;
            Foreground = Desk.Text;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            ResourceDictionary theme;
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Theme.xaml"))
                theme = (ResourceDictionary)XamlReader.Load(s);
            Resources.MergedDictionaries.Add(theme);
            muteStyle = (Style)theme["MuteButton"];
            footerStyle = (Style)theme["FooterToggle"];
            focusStyle = (Style)theme["DeskFocus"];

            engine = new AudioEngine(settings.Pans, settings.Listeners);
            Content = BuildLayout();

            SizeToContent = SizeToContent.Width;
            MinWidth = 290;
            MinHeight = 420;
            Height = Math.Max(MinHeight, settings.Height ?? 560);
            MaxWidth = SystemParameters.WorkArea.Width;
            if (settings.Left.HasValue && settings.Top.HasValue && OnScreen(settings.Left.Value, settings.Top.Value))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = settings.Left.Value;
                Top = settings.Top.Value;
            }
            else WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Topmost = settings.OnTop;

            timer.Interval = TimeSpan.FromMilliseconds(33);
            timer.Tick += delegate { Refresh(); };
            timer.Start();
            saveTimer.Interval = TimeSpan.FromSeconds(1);
            saveTimer.Tick += delegate { saveTimer.Stop(); settings.Save(); };
            StateChanged += delegate { engine.Background = WindowState == WindowState.Minimized; };
            Closing += delegate
            {
                timer.Stop();
                saveTimer.Stop();
                Rect r = RestoreBounds;
                if (!r.IsEmpty) { settings.Left = r.Left; settings.Top = r.Top; settings.Height = r.Height; }
                settings.Save();
                engine.Dispose();
            };
        }

        UIElement BuildLayout()
        {
            DockPanel root = new DockPanel();
            root.Margin = new Thickness(10, 10, 10, 8);

            DockPanel footer = new DockPanel();
            footer.Margin = new Thickness(0, 8, 0, 0);
            DockPanel.SetDock(footer, Dock.Bottom);
            onTop.Style = quiet.Style = footerStyle;
            onTop.FocusVisualStyle = quiet.FocusVisualStyle = focusStyle;
            onTop.Content = "Keep on top";
            onTop.IsChecked = settings.OnTop;
            onTop.Toggled += delegate(bool on) { Topmost = settings.OnTop = on; SaveSoon(); };
            quiet.IsChecked = settings.ShowQuiet;
            quiet.Toggled += delegate(bool on) { settings.ShowQuiet = on; shown = null; SaveSoon(); };
            DockPanel.SetDock(onTop, Dock.Right);
            footer.Children.Add(onTop);
            quiet.HorizontalAlignment = HorizontalAlignment.Left;
            footer.Children.Add(quiet);
            root.Children.Add(footer);

            DockPanel.SetDock(masterHolder, Dock.Right);
            masterHolder.Margin = new Thickness(8, 0, 0, 0);
            root.Children.Add(masterHolder);

            strips.Orientation = Orientation.Horizontal;
            ScrollViewer scroller = new ScrollViewer();
            scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            scroller.Focusable = false;
            scroller.Content = strips;

            empty.Text = "Nothing is playing.\nStart a game, some music or a call and it will get its own channel here.";
            empty.Foreground = Desk.TextQuiet;
            empty.FontSize = 14;
            empty.LineHeight = 20;
            empty.TextWrapping = TextWrapping.Wrap;
            empty.Width = 190;
            empty.VerticalAlignment = VerticalAlignment.Center;

            Grid desk = new Grid();
            desk.Children.Add(empty);
            desk.Children.Add(scroller);
            root.Children.Add(desk);
            return root;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1, caption = 0x201D1B; // BGR of the surface colour
            Native.DwmSetWindowAttribute(hwnd, 20, ref dark, 4);
            Native.DwmSetWindowAttribute(hwnd, 35, ref caption, 4);
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo info)
        {
            base.OnRenderSizeChanged(info);
            // Growing for a new channel must not push the master off the right edge of the screen.
            if (!info.WidthChanged || SizeToContent != SizeToContent.Width || WindowState != WindowState.Normal) return;
            System.Windows.Forms.Screen screen = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
            PresentationSource source = PresentationSource.FromVisual(this);
            if (source == null) return;
            double scale = source.CompositionTarget.TransformToDevice.M11;
            double right = screen.WorkingArea.Right / scale, left = screen.WorkingArea.Left / scale;
            if (Left < right && Left + ActualWidth > right) Left = Math.Max(left, right - ActualWidth);
        }

        static bool OnScreen(double left, double top)
        {
            return left >= SystemParameters.VirtualScreenLeft - 20
                && top >= SystemParameters.VirtualScreenTop - 20
                && left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 120
                && top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 120;
        }

        void SaveSoon() { saveTimer.Stop(); saveTimer.Start(); }

        void Refresh()
        {
            MixerState state = engine.State;
            if (state == shown) return;
            shown = state;

            if (state.Master == null) { masterHolder.Child = null; master = null; }
            else if (master == null) masterHolder.Child = master = NewStrip(state.Master);
            else master.Update(state.Master);

            // Channels must not come, go or shift under the mouse while it is holding a control.
            bool busy = Mouse.Captured != null;
            HashSet<string> visible = new HashSet<string>();
            int hidden = 0, position = 0;
            foreach (ChannelState c in state.Channels)
            {
                if (c.Proven ? settings.Listeners.Remove(c.Key) : c.Listening && settings.Listeners.Add(c.Key)) SaveSoon();
                ChannelStrip strip;
                bool present = byKey.TryGetValue(c.Key, out strip);
                if (c.Quiet)
                {
                    bool inUse = present && (busy || strip.IsMouseOver);
                    if (!inUse) hidden++;
                    if (!inUse && !settings.ShowQuiet) continue;
                }
                if (!present && busy) continue;
                visible.Add(c.Key);
                if (present) strip.Update(c);
                else
                {
                    strip = NewStrip(c);
                    byKey[c.Key] = strip;
                    strips.Children.Insert(Math.Min(position, strips.Children.Count), strip);
                }
                position++;

                float saved;
                bool known = settings.Pans.TryGetValue(c.Key, out saved);
                if (known ? Math.Abs(saved - c.Pan) > 0.001f : Math.Abs(c.Pan) > 0.005f)
                {
                    settings.Pans[c.Key] = c.Pan;
                    SaveSoon();
                }
            }

            foreach (string key in new List<string>(byKey.Keys))
            {
                if (busy || visible.Contains(key)) continue;
                strips.Children.Remove(byKey[key]);
                byKey.Remove(key);
            }

            empty.Visibility = byKey.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            string text = "Show silent apps (" + hidden + ")";
            if (!text.Equals(quiet.Content)) quiet.Content = text;
        }

        ChannelStrip NewStrip(ChannelState state) { return new ChannelStrip(state, engine, muteStyle, focusStyle); }
    }
}
