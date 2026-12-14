using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace GammaRamp
{
    internal sealed class Editor
    {
        readonly Window window;
        readonly Settings data;
        readonly Action<string,bool> notify;
        readonly DispatcherTimer paint;
        readonly Slider[] sliders = new Slider[5];
        readonly TextBox[] inputs = new TextBox[5];
        readonly Button[] channels = new Button[4];
        readonly TextBlock[] captions = new TextBlock[5];
        readonly string[] names = { "All channels", "Red", "Green", "Blue" };
        readonly string[] inks = { "#72E6C1", "#FF8689", "#67DEA6", "#7AB4FF" };
        readonly string[] units = { "%", "%", "", "%", "°" };
        bool updating, original;
        int channel = -1, sequence, pointerGesture, keyboardGesture;
        public event Action<Named,int> Edited;
        public event Action Switching;
        public event Action Configured;
        Tune initial;
        public Tune Value = new Tune();
        public Display Display => Monitors.SelectedItem as Display;
        public Named Selected => Profiles.SelectedItem as Named;
        public string ProfileName => Selected?.Name ?? (Profiles.SelectedIndex == 1 ? Active?.Profile.Name : null) ?? "Custom";
        public Named Current() => new Named { Name = ProfileName, Values = Value.Copy() };
        public bool Dragging => pointerGesture != 0 && Mouse.LeftButton == MouseButtonState.Pressed;
        public bool Previewing;
        public ComboBox Profiles => Find<ComboBox>("Profiles");
        public ComboBox Monitors => Find<ComboBox>("Monitors");
        public T Find<T>(string name) where T : class => (T)window.FindName(name);
        static Brush Ink(string hex) => (Brush)new BrushConverter().ConvertFromString(hex);

        public Editor(Window owner, Settings settings, Action<string,bool> report)
        {
            window = owner; data = settings; notify = report;
            Find<Image>("Logo").Source = Preview.Logo(80);
            window.Icon = Preview.Logo(64);
            paint = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(24) };
            paint.Tick += (s,e) => Paint();

            for (int i = 0; i < 4; i++)
            {
                int selected = i;
                var b = channels[i] = new Button { Content = names[i],
                    Style = (Style)window.FindResource("Plain"), Padding = new Thickness(1,0,1,0), FontSize = 12 };
                b.Click += (s,e) => { channel = selected-1; Sync(); };
                Find<Panel>("Channels").Children.Add(b);
            }
            AddRow(0, "Brightness", 0, 100, "Shift the digital black and white levels.");
            AddRow(1, "Contrast", 0, 100, "Adjust the separation between shadows and highlights.");
            AddRow(2, "Gamma", 50, 400, "Lighten or darken midtones. 1.00 is neutral.");
            AddRow(3, "Vibrance", 0, 100, "50% is the driver's default color intensity.");
            AddRow(4, "Hue", -180, 179, "Rotate hue in degrees. 0° is neutral.");
            var hue = new LinearGradientBrush { StartPoint = new Point(0,.5), EndPoint = new Point(1,.5) };
            string[] stops = { "#4BCEC4", "#6285EF", "#C76FD5", "#F07273", "#F3BE58", "#79D768", "#4BCEC4" };
            for (int i = 0; i < stops.Length; i++)
                hue.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(stops[i]), i/6.0));
            sliders[4].Background = hue;
            sliders[4].Foreground = Brushes.Transparent;
            sliders[3].Background = new LinearGradientBrush(Color.FromRgb(83,90,100), Color.FromRgb(69,194,143),0);
            sliders[3].Foreground = Brushes.Transparent;
            Monitors.SelectionChanged += (s,e) =>
            {
                if (updating) return;
                Switching?.Invoke();
                Configure();
            };
            Profiles.SelectionChanged += (s,e) =>
            {
                if (updating) return;
                var previous = new Named { Name = (e.RemovedItems.Count > 0 ? e.RemovedItems[0] as Named : null)?.Name ??
                    (initial.Same(Value) ? Active?.Profile.Name : null) ?? "Custom", Values = Value.Copy() };
                Value = (Selected?.Values ?? initial ?? new Tune()).Copy();
                Fit(); Sync();
                Edited?.Invoke(previous,++sequence);
            };
            Find<Button>("Neutral").Click += (s,e) =>
            {
                var previous = Current();
                Value = new Tune(); channel = -1;
                MarkEdited(); Sync();
                Edited?.Invoke(previous,++sequence);
            };
            Find<Button>("Compare").Click += (s,e) => { original = !original; Paint(); };
        }

        void AddRow(int n, string title, int minimum, int maximum, string hint)
        {
            var row = new Grid { VerticalAlignment = VerticalAlignment.Center, ToolTip = hint };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.33,GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.67,GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
            var label = captions[n] = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
            var slide = sliders[n] = new Slider { Minimum = minimum, Maximum = maximum, SmallChange = 1, LargeChange = 5,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,8,0) };
            var box = inputs[n] = new TextBox { TextAlignment = TextAlignment.Center, MaxLength = 8,
                FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            System.Windows.Automation.AutomationProperties.SetName(slide,title);
            System.Windows.Automation.AutomationProperties.SetName(box,title + " value");
            Grid.SetColumn(slide,1);
            Grid.SetColumn(box,2);
            row.Children.Add(label); row.Children.Add(slide); row.Children.Add(box);
            Find<Panel>(n < 3 ? "ToneRows" : "ColorRows").Children.Add(row);
            slide.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((s,e) =>
            {
                if (e.ChangedButton == MouseButton.Left) pointerGesture = ++sequence;
            }), true);
            slide.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler((s,e) => pointerGesture = 0), true);
            slide.PreviewKeyDown += (s,e) => { if (!e.IsRepeat) keyboardGesture = ++sequence; };
            slide.PreviewKeyUp += (s,e) => keyboardGesture = 0;
            slide.LostKeyboardFocus += (s,e) => keyboardGesture = 0;
            slide.ValueChanged += (s,e) => { if (!updating) Edit(n,(int)Math.Round(slide.Value)); };
            slide.PreviewMouseDoubleClick += (s,e) => { Edit(n, n == 2 ? 100 : n == 4 ? 0 : 50); e.Handled = true; };
            box.GotKeyboardFocus += (s,e) => box.Dispatcher.BeginInvoke((Action)box.SelectAll);
            box.LostKeyboardFocus += (s,e) => Commit(n);
            box.KeyDown += (s,e) =>
            {
                if (e.Key == Key.Return)
                {
                    Commit(n); slide.Focus(); e.Handled = true;
                }
                else if (e.Key == Key.Up || e.Key == Key.Down)
                {
                    Edit(n, (int)slide.Value + (e.Key == Key.Up ? 1 : -1)); box.SelectAll(); e.Handled = true;
                }
            };
        }

        int Read(int n, Channel c)
        {
            switch (n)
            {
                case 0: return c.Brightness;
                case 1: return c.Contrast;
                case 2: return c.Gamma;
                case 3: return Value.Vibrance;
                default: return Value.Hue;
            }
        }

        void Commit(int n)
        {
            if (updating || !inputs[n].IsEnabled) return;
            string text = inputs[n].Text.Replace("%","").Replace("°","").Trim().Replace(',','.');
            double number;
            if (text == "Mixed" || text == "—") return;
            if (double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out number) && number >= -1000 && number <= 1000)
            {
                int v = (int)Math.Round(n == 2 ? number * 100 : number);
                if (v != (int)sliders[n].Value || (n < 3 && channel < 0 && Mixed(n))) { Edit(n, v); return; }
            }
            Sync();
        }

        void Edit(int n, int input)
        {
            if (!sliders[n].IsEnabled) return;
            var before = Current();
            int value = (int)Math.Max(sliders[n].Minimum,Math.Min(sliders[n].Maximum,input));
            if (n == 3) Value.Vibrance = value;
            else if (n == 4) Value.Hue = value;
            else for (int i = 0; i < 3; i++)
            {
                if (channel >= 0 && i != channel) continue;
                if (n == 0) Value.RGB[i].Brightness = value;
                if (n == 1) Value.RGB[i].Contrast = value;
                if (n == 2) Value.RGB[i].Gamma = value;
            }
            if (before.Values.Same(Value)) { Sync(); return; }
            MarkEdited(); Sync();
            int gesture = Dragging ? pointerGesture : keyboardGesture != 0 ? keyboardGesture : ++sequence;
            Edited?.Invoke(before,gesture);
        }

        void MarkEdited()
        {
            updating = true;
            Profiles.SelectedIndex = 0;
            original = false;
            updating = false;
        }

        public void Populate(List<Display> displays, string previousKey = null, Controls sample = null)
        {
            updating = true;
            Monitors.ItemsSource = displays;
            Monitors.SelectedItem = displays.FirstOrDefault(d => d.Key == previousKey) ?? displays.FirstOrDefault();
            updating = false;
            Configure(sample);
        }

        public Assignment Active
        {
            get
            {
                Assignment value;
                return Display?.Key != null && data.Active.TryGetValue(Display.Key, out value) ? value : null;
            }
        }

        public void Configure(Controls sample = null)
        {
            var d = Display;
            var controls = sample ?? (d != null && d.IsSafe ? Controls.Read(d) : new Controls());
            Find<TextBlock>("Details").Text = d == null ? "No active desktop display" :
                d.Adapter + "   ·   " + d.Size + (d.IsSafe ? "   ·   SDR" : "");
            Find<TextBlock>("Driver").Text = controls.Info ?? "Unavailable";
            captions[3].Text = d?.Vendor == "AMD" ? "Saturation" : "Vibrance";
            captions[3].ToolTip = d?.Vendor == "NVIDIA" ? "NVIDIA Digital Vibrance" : "AMD display saturation";
            updating = true;
            for (int i = 3; i <= 4; i++)
            {
                var range = i == 3 ? controls.Saturation : controls.Hue;
                sliders[i].IsEnabled = inputs[i].IsEnabled = range != null;
                var grid = (Grid)sliders[i].Parent;
                grid.Opacity = range == null ? 0.5 : 1;
                if (i == 4)
                {
                    sliders[i].Minimum = range?.AngleMin ?? -180;
                    sliders[i].Maximum = range?.AngleMax ?? 179;
                }
                grid.ToolTip = range == null ? "This driver doesn't expose this control for the selected display." :
                    i == 3 ? "50% maps to the driver's neutral saturation." : $"Hue range {range.AngleMin}° to {range.AngleMax}°";
            }
            updating = false;
            initial = Active?.Profile.Values.Copy() ?? new Tune {
                Vibrance = controls.Saturation?.Percent() ?? 50, Hue = controls.Hue?.SignedAngle ?? 0 };
            Value = initial.Copy();
            channel = -1; original = false;
            Library();
            Find<Button>("Restore").IsEnabled = d?.IsSafe == true && Active != null;
            Find<Button>("Apply").IsEnabled = d?.IsSafe == true;
            notify(d == null ? "Connect a display and refresh." : d.Block ??
                "Move a slider to adjust this display.",
                d == null || !d.IsSafe);
            Fit(); Sync();
            Configured?.Invoke();
        }

        public void Adopt(Named state, bool remember)
        {
            if (state != null) Value = state.Values.Copy();
            if (remember) initial = Value.Copy();
            original = false;
            var match = data.Profiles.FirstOrDefault(p => p.Name == state?.Name && p.Values.Same(Value));
            Library(match);
            Fit(); Sync();
        }

        public void CancelGesture()
        {
            if (Dragging) Mouse.Capture(null);
            pointerGesture = keyboardGesture = 0;
            Sync();
        }

        public void Library(Named selection = null)
        {
            updating = true;
            Profiles.Items.Clear();
            Profiles.Items.Add("Custom");
            Profiles.Items.Add("Display settings");
            foreach (var entry in data.Profiles) Profiles.Items.Add(entry);
            var match = selection ?? data.Profiles.FirstOrDefault(p => p.Name == Active?.Profile.Name && p.Values.Same(Value));
            if (match != null) Profiles.SelectedItem = match;
            else Profiles.SelectedIndex = Value.Same(initial) ? 1 : 0;
            var label = Find<TextBlock>("Applied");
            label.Text = Active == null ? "No saved adjustment on this display" : "Saved   ·   " + Active.Profile.Name;
            label.ToolTip = label.Text;
            updating = false;
        }

        void Fit()
        {
            var changed = Value.Copy();
            if (!sliders[3].IsEnabled) Value.Vibrance = 50;
            Value.Hue = sliders[4].IsEnabled ? (int)Math.Max(sliders[4].Minimum, Math.Min(sliders[4].Maximum,Value.Hue)) : 0;
            if (!changed.Same(Value))
            {
                MarkEdited();
                notify("Color values were adjusted to this driver's limits. Review before applying.", true);
            }
        }

        bool Mixed(int n) => Value.RGB.Any(x => Read(n,x) != Read(n,Value.RGB[0]));

        public void Sync()
        {
            updating = true;
            for (int i = 0; i < 4; i++)
            {
                channels[i].Foreground = Ink(i == channel+1 ? inks[i] : "#B2BAC8");
                channels[i].Background = i == channel+1 ? Ink("#303A43") : Brushes.Transparent;
            }
            for (int i = 0; i < sliders.Length; i++)
            {
                if (i < 3) sliders[i].Foreground = Ink(inks[channel+1]);
                int v = Read(i, Value.RGB[Math.Max(0,channel)]);
                sliders[i].Value = v;
                inputs[i].Text = !sliders[i].IsEnabled ? "—" : channel < 0 && i < 3 && Mixed(i) ? "Mixed" :
                    i == 2 ? (v / 100.0).ToString("0.00", CultureInfo.InvariantCulture) : v.ToString() + units[i];
            }
            Find<TextBlock>("CurveHint").Text = channel < 0 ? "RGB" : names[channel+1];
            updating = false;
            SchedulePaint();
        }

        public void SchedulePaint() { if (!paint.IsEnabled) paint.Start(); }

        public void Paint()
        {
            paint.Stop();
            bool applied = Previewing || Active != null && Active.Profile.Values.Same(Value);
            var handle = new WindowInteropHelper(window).Handle;
            if (handle != IntPtr.Zero && Display != null &&
                System.Windows.Forms.Screen.FromHandle(handle).DeviceName != Display.Device) applied = false;
            Find<Button>("Compare").IsEnabled = !applied;
            Find<Button>("Compare").Content = applied ? "On display" : original ? "Show edits" : "Show original";
            // Avoid drawing the same adjustment twice during a desktop trial.
            Preview.Update(window, Value, channel, original || applied);
        }
    }
}
