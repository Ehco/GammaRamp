using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("GammaRamp")]
[assembly: AssemblyDescription("Desktop color profiles for Windows")]
[assembly: AssemblyCompany("GammaRamp contributors")]
[assembly: AssemblyProduct("GammaRamp")]
[assembly: AssemblyCopyright("© 2026 Ehco and GammaRamp contributors")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace GammaRamp
{
    internal sealed class App
    {
        const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string StartupName = "GammaRampDesktop";
        readonly Window window;
        readonly Editor editor;
        readonly Store store;
        readonly Settings settings;
        readonly Engine engine = new Engine();
        readonly Guard guard = new Guard();
        readonly DispatcherTimer countdown = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        readonly DispatcherTimer recovery = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        readonly DispatcherTimer settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        readonly Forms.NotifyIcon tray;
        readonly Stopwatch trialWatch = new Stopwatch();
        readonly Application application;
        Engine.Change trial;
        bool closing;
        string topology;
        readonly EventWaitHandle activate;
        RegisteredWaitHandle listener;

        static string Executable => Assembly.GetExecutingAssembly().Location;
        static string StartupCommand => "\"" + Executable + "\" --tray";
        T Find<T>(string name) where T : class => editor.Find<T>(name);
        bool Overlay => Find<Grid>("Overlay").Visibility == Visibility.Visible;

        public static Window CreateWindow()
        {
            using (var xaml = Assembly.GetExecutingAssembly().GetManifestResourceStream("Window.xaml"))
                return (Window)XamlReader.Load(xaml);
        }

        [STAThread]
        static int Main(string[] args)
        {
            bool created;
            using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\GammaRamp.Desktop.Open.2", out created))
            {
                if (!created) { signal.Set(); return 0; }
                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    var main = new App(app, signal, args.Contains("--tray"));
                    int exitCode = app.Run();
                    GC.KeepAlive(main);
                    return exitCode;
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.GetBaseException().Message, "GammaRamp", MessageBoxButton.OK, MessageBoxImage.Error);
                    return 1;
                }
            }
        }

        App(Application app, EventWaitHandle signal, bool hidden)
        {
            application = app;
            activate = signal;
            store = new Store(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "GammaRamp", "Desktop"));
            bool fresh = !File.Exists(store.FileName) && !File.Exists(store.FileName + ".bak");
            settings = store.Load();
            if (fresh) Seed(settings);
            window = CreateWindow();
            window.MaxHeight = Math.Max(550,SystemParameters.WorkArea.Height);
            window.Height = Math.Min(window.Height,window.MaxHeight);
            editor = new Editor(window, settings, Status);
            window.Closing += (s,e) =>
            {
                if (closing) return;
                e.Cancel = true;
                window.Dispatcher.BeginInvoke((Action)CloseWindow);
            };
            window.PreviewKeyDown += Keys;
            window.StateChanged += (s,e) => { if (window.WindowState == WindowState.Minimized && trial != null) Revert(); };
            app.SessionEnding += (s,e) => { if (trial != null) Revert(); };
            app.DispatcherUnhandledException += (s,e) =>
            {
                if (trial != null) Revert();
                Status(e.Exception.GetBaseException().Message, true);
                e.Handled = true;
            };
            Click("Minimize", () => window.WindowState = WindowState.Minimized);
            Click("Close", CloseWindow);
            Click("SettingsButton", () => Dialog(true));
            Click("Dismiss", Dismiss);
            Click("Done", Preferences);
            Click("Quit", Quit);
            Click("SaveAs", () => Dialog(false));
            Click("Save", Save);
            Click("More", Menu);
            Click("Refresh", () => { Amd.Close(); Nvidia.Close(); Refresh(); guard.Reset(); Recover(false); });
            Click("Apply", () => { if (trial == null) TryProfile(); else Keep(); });
            Click("Restore", () => { if (trial == null) Restore(); else Revert(); });
            tray = MakeTray();
            countdown.Tick += (s,e) => Tick();
            recovery.Tick += (s,e) => Recover(false);
            settle.Tick += (s,e) => { settle.Stop(); Recover(false); };
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            SystemEvents.PowerModeChanged += PowerChanged;
            SystemEvents.SessionSwitch += SessionChanged;
            listener = ThreadPool.RegisterWaitForSingleObject(activate, (state, timeout) =>
                window.Dispatcher.BeginInvoke((Action)Show), null, -1, false);
            Refresh();
            if (store.Warning != null) Status(store.Warning, true);
            if (!hidden || store.Warning != null) window.Show();
            else new WindowInteropHelper(window).EnsureHandle();
            if (hidden && store.Warning == null) Recover(true);
            if (settings.Guard && store.Warning == null) { recovery.Start(); settle.Start(); }
        }

        static void Seed(Settings s)
        {
            var vivid = new Tune { Vibrance = 62 };
            foreach (var c in vivid.RGB) c.Contrast = 54;
            var shadows = new Tune();
            foreach (var c in shadows.RGB) c.Gamma = 130;
            var warm = new Tune();
            warm.RGB[0].Gamma = 104;
            warm.RGB[2].Gamma = 89;
            s.Profiles.Add(new Named { Name = "Vivid", Values = vivid });
            s.Profiles.Add(new Named { Name = "Lift shadows", Values = shadows });
            s.Profiles.Add(new Named { Name = "Warm evening", Values = warm });
        }

        void Click(string name, Action action) => Find<Button>(name).Click += (s,e) => Run(action);
        void Run(Action action)
        {
            try { action(); }
            catch (Exception e)
            {
                Status(e.Message, true);
                if (Overlay) MessageBox.Show(window, e.Message, "GammaRamp", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        void Keys(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (trial != null) Revert();
                else if (Overlay) Dismiss();
                else return;
                e.Handled = true;
            }
            if (e.Key == Key.Return && Overlay && Find<StackPanel>("NameDialog").IsVisible)
            {
                Run(Save); e.Handled = true;
            }
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S && trial == null && !Overlay)
            {
                Dialog(false); e.Handled = true;
            }
        }

        void Status(string message, bool warning = false)
        {
            var label = (TextBlock)window.FindName("Status");
            label.Text = message;
            label.ToolTip = message;
            ((System.Windows.Shapes.Ellipse)window.FindName("Indicator")).Fill =
                new SolidColorBrush(warning ? Color.FromRgb(254,181,95) : Color.FromRgb(114,230,193));
        }

        Forms.NotifyIcon MakeTray()
        {
            var icon = new Forms.NotifyIcon { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Executable), Text = "GammaRamp" };
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Open GammaRamp", null, (s,e) => Show());
            menu.Items.Add("Reapply confirmed profiles", null, (s,e) => { guard.Reset(); Recover(true); });
            menu.Items.Add("Restore selected display", null, (s,e) => { Show(); if (trial == null && !Overlay) Run(Restore); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Quit", null, (s,e) => Quit());
            icon.ContextMenuStrip = menu;
            icon.DoubleClick += (s,e) => Show();
            icon.Visible = true;
            return icon;
        }

        void Show()
        {
            if (closing) return;
            window.Show();
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
        }

        void CloseWindow()
        {
            if (trial != null) Revert();
            Dismiss();
            if (settings.ToTray)
            {
                window.Hide();
                if (firstHide) tray.ShowBalloonTip(2400, "GammaRamp is in the tray",
                    "Double-click the icon to open. Right-click to quit.", Forms.ToolTipIcon.Info);
                firstHide = false;
            }
            else Quit();
        }
        bool firstHide = true;

        void Quit()
        {
            if (closing) return;
            if (trial != null) Revert();
            closing = true;
            recovery.Stop(); settle.Stop(); countdown.Stop();
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            SystemEvents.PowerModeChanged -= PowerChanged;
            SystemEvents.SessionSwitch -= SessionChanged;
            listener?.Unregister(null);
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            Nvidia.Close();
            Amd.Close();
            application.Shutdown();
        }

        void Schedule()
        {
            window.Dispatcher.BeginInvoke((Action)(() =>
            {
                if (closing) return;
                if (trial != null) Revert();
                settle.Stop(); settle.Start();
            }));
        }
        void DisplayChanged(object sender, EventArgs e) => Schedule();
        void PowerChanged(object sender, PowerModeChangedEventArgs e) { if (e.Mode == PowerModes.Resume) Schedule(); }
        void SessionChanged(object sender, SessionSwitchEventArgs e) { if (e.Reason == SessionSwitchReason.SessionUnlock) Schedule(); }

        static string Signature(IEnumerable<Display> displays) =>
            string.Join("|",displays.Select(x => x.Key + x.Device + x.Vendor + x.Block + x.Size));

        void Refresh(List<Display> current = null)
        {
            var list = current ?? Displays.List();
            topology = Signature(list);
            editor.Populate(list, editor.Display?.Key);
        }

        void Recover(bool manual)
        {
            if (trial != null || closing || Overlay) return;
            if (!manual && settings.Active.Count == 0 && !window.IsVisible && pendingRestore.Count == 0) return;
            try
            {
                var displays = Displays.List();
                if (Signature(displays) != topology)
                {
                    Amd.Close(); Nvidia.Close();
                    Refresh(displays);
                }
                // If a cable was pulled mid-trial, roll back on reconnect even
                // if automatic profile recovery has been disabled.
                foreach (var d in displays.Where(x => x.IsSafe && pendingRestore.ContainsKey(x.Key)))
                {
                    engine.Restore(d.Key, pendingRestore[d.Key]);
                    pendingRestore.Remove(d.Key);
                    Status("Reconnected display restored.");
                }
                if (pendingRestore.Count == 0 && !settings.Guard) recovery.Stop();
                if (!manual && (!settings.Guard || store.Warning != null)) return;
                int changed = 0, checkedCount = 0;
                string error = null;
                foreach (var d in displays)
                {
                    Assignment a;
                    if (!d.IsSafe || !settings.Active.TryGetValue(d.Key, out a)) continue;
                    if (guard.Paused(d.Key))
                    {
                        error = d.Model + " paused after repeated resets. Refresh to retry.";
                        continue;
                    }
                    if (d.Vendor != a.Original.Vendor)
                    {
                        error = d.Model + " changed GPU. Review and apply again.";
                        continue;
                    }
                    try
                    {
                        var result = engine.Apply(d.Key, a.Profile.Values, true);
                        if (result.Limited) error = d.Model + " · Tone verified. A driver color control is unavailable.";
                        checkedCount++;
                        if (result.Changed) { changed++; guard.Record(d.Key, DateTime.UtcNow); }
                    }
                    catch (Exception e)
                    {
                        guard.Record(d.Key,DateTime.UtcNow);
                        error = d.Model + " · " + e.Message;
                    }
                }
                if (error != null) Status(error, true);
                else if (manual || changed > 0)
                    Status(checkedCount == 0 ? "No confirmed profiles on connected SDR displays." :
                        "Verified " + checkedCount + " display(s). Restored " + changed + ".");
            }
            catch (Exception e) { Status("Display check failed. " + e.Message, true); }
        }

        void TryProfile()
        {
            if (editor.Display?.IsSafe != true) return;
            if (store.ReadOnly) throw new IOException(store.Warning);
            if (pendingRestore.ContainsKey(editor.Display.Key))
                throw new InvalidOperationException("Previous changes still need to revert. Check the display connection and refresh.");
            trial = engine.Apply(editor.Display.Key, editor.Value);
            trialWatch.Restart();
            TrialMode(true);
            countdown.Start(); Tick();
        }

        void TrialMode(bool on)
        {
            editor.Previewing = on;
            Find<Grid>("EditorArea").IsEnabled = !on;
            Find<Button>("SettingsButton").IsEnabled = !on;
            Find<Button>("Restore").Content = on ? "Revert" : "Restore original";
            Find<Button>("Restore").ToolTip = on ? "Undo the preview (Esc)" : "Restore the settings from before the first kept profile";
            Find<Button>("Restore").IsEnabled = on || editor.Active != null;
            Find<Button>("Apply").Content = on ? "Keep changes" : "Apply";
            Find<Button>("Apply").IsEnabled = !on;
            Find<Button>("Apply").ToolTip = on ? "Save and remember for this display" : "Try these settings for 15 seconds";
            Find<Button>("Restore").Focus();
            editor.Paint();
        }

        void Tick()
        {
            if (trial == null) return;
            int left = 15 - (int)trialWatch.Elapsed.TotalSeconds;
            if (left <= 0) { Revert(); return; }
            if (trialWatch.ElapsedMilliseconds >= 750) Find<Button>("Apply").IsEnabled = true;
            Status("Keep these settings? Reverting in " + left + "s. Esc cancels.", true);
        }

        void Revert()
        {
            if (trial == null) return;
            var cancel = trial; trial = null;
            countdown.Stop();
            try { cancel.Undo(); Status("Previous display settings restored. Your edits are still here."); }
            catch (Exception e)
            {
                Status("Restore failed. " + e.Message, true);
                // Retain the recovery snapshot, including after an unplug during a trial.
                pendingRestore[cancel.Key] = cancel.Before;
                recovery.Start();
                settle.Stop(); settle.Start();
            }
            TrialMode(false);
        }

        readonly Dictionary<string,Snapshot> pendingRestore = new Dictionary<string,Snapshot>();

        void Keep()
        {
            if (trial == null) return;
            if (trialWatch.Elapsed.TotalSeconds >= 15) { Revert(); return; }
            var prior = editor.Active;
            string key = trial.Key;
            try
            {
                if (!trial.Verified()) throw new InvalidOperationException("The driver changed during the preview.");
                var baseline = prior?.Original;
                if (baseline == null || baseline.Vendor != trial.Before.Vendor) baseline = trial.Before;
                settings.Active[key] = new Assignment {
                    Original = baseline, Profile = new Named { Name = editor.ProfileName, Values = editor.Value.Copy() } };
                store.Save(settings);
            }
            catch (Exception e)
            {
                if (prior == null) settings.Active.Remove(key); else settings.Active[key] = prior;
                Revert();
                if (pendingRestore.ContainsKey(key)) return;
                throw new IOException("Could not keep the profile. " + e.Message);
            }
            trial = null; countdown.Stop();
            guard.Reset();
            TrialMode(false);
            editor.Configure();
            if (settings.Guard) recovery.Start();
            Status("Saved for " + editor.Display.Model + ". " +
                (StartsWithWindows() ? "Restores at sign-in." : "Enable start at sign-in in Preferences to restore after reboot."));
        }

        void Restore()
        {
            var assignment = editor.Active;
            if (assignment == null) { Status("No profile is active on this display."); return; }
            if (MessageBox.Show(window,"Restore the original colors and stop reapplying this display's profile? Your saved presets will stay in the library.",
                "Restore " + editor.Display.Model, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var key = editor.Display.Key;
            var current = Live.Read(key).State;
            try
            {
                engine.Restore(key, assignment.Original);
                settings.Active.Remove(key);
                store.Save(settings);
            }
            catch
            {
                settings.Active[key] = assignment;
                if (Tune.Readable(current.Ramp)) engine.Restore(key,current);
                throw;
            }
            editor.Configure();
            Status("Original display settings restored. Automatic reapplication stopped for this display.");
        }

        static bool StartsWithWindows() => string.Equals(Registry.GetValue(@"HKEY_CURRENT_USER\" + StartupKey,
            StartupName,null) as string, StartupCommand, StringComparison.OrdinalIgnoreCase);

        void Dialog(bool prefs)
        {
            if (trial != null) return;
            Find<TextBlock>("DialogTitle").Text = prefs ? "Preferences" : "Save profile";
            Find<StackPanel>("Prefs").Visibility = prefs ? Visibility.Visible : Visibility.Collapsed;
            Find<StackPanel>("NameDialog").Visibility = prefs ? Visibility.Collapsed : Visibility.Visible;
            Find<Grid>("Overlay").Visibility = Visibility.Visible;
            if (prefs)
            {
                Find<CheckBox>("Startup").IsChecked = StartsWithWindows();
                Find<CheckBox>("Watch").IsChecked = settings.Guard;
                Find<CheckBox>("Tray").IsChecked = settings.ToTray;
                Find<Button>("Done").Focus();
            }
            else
            {
                var name = Find<TextBox>("ProfileName");
                name.Text = editor.Selected?.Name ?? "";
                name.Focus(); name.SelectAll();
            }
        }

        void Dismiss() => Find<Grid>("Overlay").Visibility = Visibility.Collapsed;

        void Preferences()
        {
            bool start = Find<CheckBox>("Startup").IsChecked == true;
            bool oldWatch = settings.Guard, oldTray = settings.ToTray;
            settings.Guard = Find<CheckBox>("Watch").IsChecked == true;
            settings.ToTray = Find<CheckBox>("Tray").IsChecked == true;
            try
            {
                store.Save(settings);
                using (var key = Registry.CurrentUser.CreateSubKey(StartupKey))
                {
                    if (start) key.SetValue(StartupName,StartupCommand,RegistryValueKind.String);
                    else key.DeleteValue(StartupName,false);
                }
            }
            catch
            {
                settings.Guard = oldWatch; settings.ToTray = oldTray;
                throw;
            }
            guard.Reset();
            if (settings.Guard || pendingRestore.Count > 0) recovery.Start(); else recovery.Stop();
            Dismiss();
            Status("Preferences saved." + (start ? " GammaRamp will start in the tray at sign-in." : ""));
        }

        void Save()
        {
            string name = Find<TextBox>("ProfileName").Text.Trim();
            var entry = new Named { Name = name, Values = editor.Value.Copy() };
            entry.Validate();
            var existing = settings.Profiles.FirstOrDefault(p => string.Equals(name, p.Name, StringComparison.OrdinalIgnoreCase));
            var prior = settings.Profiles.ToList();
            if (existing != null)
            {
                if (MessageBox.Show(window, "Replace the saved profile “" + existing.Name + "”?",
                    "Save profile",MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                settings.Profiles[settings.Profiles.IndexOf(existing)] = entry;
            }
            else settings.Profiles.Add(entry);
            SaveLibrary(prior,entry);
            Dismiss();
            Status("Saved “" + entry.Name + "”. Apply to use it on this display.");
        }

        void SaveLibrary(List<Named> prior, Named selected)
        {
            try { store.Save(settings); }
            catch { settings.Profiles = prior; throw; }
            editor.Library(selected);
        }

        void Menu()
        {
            var menu = new ContextMenu { PlacementTarget = Find<Button>("More"),
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            Add(menu, "Import profile or v1 scheme…", Import);
            Add(menu, "Export current sliders…", Export);
            menu.Items.Add(new Separator());
            Add(menu, "Delete saved profile…", Delete, editor.Selected != null);
            menu.IsOpen = true;
        }

        void Add(ContextMenu menu, string name, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = name, IsEnabled = enabled };
            item.Click += (s,e) => Run(action);
            menu.Items.Add(item);
        }

        void Export()
        {
            var dialog = new SaveFileDialog { Filter = "GammaRamp profile|*.json", FileName = "GammaRamp profile.json" };
            if (dialog.ShowDialog(window) != true) return;
            if (string.Equals(dialog.FileName, store.FileName, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a different location from the settings library.");
            Store.Export(dialog.FileName, new Named { Name = editor.ProfileName, Values = editor.Value.Copy() });
            Status("Exported the current slider values.");
        }

        void Import()
        {
            var dialog = new OpenFileDialog { Filter = "GammaRamp profile or scheme|*.json" };
            if (dialog.ShowDialog(window) != true) return;
            var list = Store.Import(dialog.FileName);
            var prior = settings.Profiles.ToList();
            foreach (var p in list)
            {
                string root = p.Name;
                int n = 2;
                while (settings.Profiles.Any(x => string.Equals(x.Name,p.Name,StringComparison.OrdinalIgnoreCase)))
                    p.Name = root.Substring(0, Math.Min(52, root.Length)) + " (" + n++ + ")";
                settings.Profiles.Add(p);
            }
            SaveLibrary(prior,null);
            editor.Profiles.SelectedItem = list[0];
            Status("Imported " + list.Count + " profile(s). Review before applying. Legacy values are approximate.");
        }

        void Delete()
        {
            var p = editor.Selected;
            if (p == null || MessageBox.Show(window, "Delete “" + p.Name + "” from the library? Confirmed display settings stay active.",
                "Delete profile", MessageBoxButton.YesNo,MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var prior = settings.Profiles.ToList();
            settings.Profiles.Remove(p);
            SaveLibrary(prior,null);
            Status("Deleted the preset. Display settings have not changed.");
        }
    }
}
