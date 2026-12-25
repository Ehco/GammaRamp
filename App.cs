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
[assembly: AssemblyVersion("1.1.2.0")]
[assembly: AssemblyFileVersion("1.1.2.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace GammaRamp
{
    internal sealed partial class App
    {
        const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string StartupName = "GammaRampDesktop";
        readonly Window window;
        readonly Editor editor;
        readonly Store store;
        readonly Settings settings;
        readonly Engine engine = new Engine();
        readonly Guard guard = new Guard();
        readonly DispatcherTimer recovery = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        readonly DispatcherTimer settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        readonly Forms.NotifyIcon tray;
        readonly Application application;
        bool closing, recoveryNotice;
        string topology;
        readonly EventWaitHandle activate;
        RegisteredWaitHandle listener;

        static string Executable => Assembly.GetExecutingAssembly().Location;
        static string StartupCommand => "\"" + Executable + "\" --tray";
        readonly Func<string> readStartup = () => Registry.GetValue(@"HKEY_CURRENT_USER\" + StartupKey,StartupName,null) as string;
        readonly Action<string> writeStartup = command =>
        {
            using (var key = Registry.CurrentUser.CreateSubKey(StartupKey))
            {
                if (command == null) key.DeleteValue(StartupName,false);
                else key.SetValue(StartupName,command,RegistryValueKind.String);
            }
        };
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
            bool created, firstLive;
            using (var signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\GammaRamp.Desktop.Open.2", out created))
            using (var liveMarker = new EventWaitHandle(false, EventResetMode.ManualReset,
                @"Local\GammaRamp.Desktop.Live." + Assembly.GetExecutingAssembly().GetName().Version, out firstLive))
            {
                if (!created)
                {
                    if (firstLive && !args.Contains("--tray"))
                        MessageBox.Show("An earlier GammaRamp is still running. Save any edits, choose Quit from its gear menu or tray icon, then reopen this version.",
                            "GammaRamp Live", MessageBoxButton.OK, MessageBoxImage.Information);
                    else if (!firstLive) signal.Set();
                    return 0;
                }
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
            edits = new LiveEdits(engine,settings,store.Save);
            ConnectLiveControls();
            window.Closing += (s,e) =>
            {
                if (closing) return;
                e.Cancel = true;
                window.Dispatcher.BeginInvoke((Action)CloseWindow);
            };
            window.PreviewKeyDown += Keys;
            window.StateChanged += (s,e) => { if (window.WindowState == WindowState.Minimized) FinishEdits(); };
            app.SessionEnding += (s,e) => FinishEdits();
            app.DispatcherUnhandledException += (s,e) =>
            {
                if (edits.Busy) CancelLive(false);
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
            Click("Refresh", () => { FinishEdits(); Amd.Close(); Nvidia.Close(); Refresh(); guard.Reset(); Recover(false); });
            ConnectStartup();
            tray = MakeTray();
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

        bool HistoryShortcut(Key key, ModifierKeys modifiers, bool repeat)
        {
            if (Overlay) return false;
            bool redo = (key == Key.Y && modifiers == ModifierKeys.Control) ||
                (key == Key.Z && modifiers == (ModifierKeys.Control | ModifierKeys.Shift));
            if (!redo && (key != Key.Z || modifiers != ModifierKeys.Control)) return false;
            if (!repeat) { if (redo) Run(Redo); else Run(Undo); }
            return true;
        }

        void Keys(object sender, KeyEventArgs e)
        {
            if (HistoryShortcut(e.Key,Keyboard.Modifiers,e.IsRepeat)) { e.Handled = true; return; }
            if (e.Key == Key.Escape)
            {
                if (editor.Profiles.IsDropDownOpen || editor.Monitors.IsDropDownOpen) return;
                if (edits.Busy) CancelLive(true);
                else if (Overlay) Dismiss();
                else if (!e.IsRepeat) Run(Undo);
                e.Handled = true;
            }
            if (e.Key == Key.Return && Overlay && Find<StackPanel>("NameDialog").IsVisible)
            {
                Run(Save); e.Handled = true;
            }
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.S && !Overlay)
            {
                Run(() => Dialog(false)); e.Handled = true;
            }
        }

        void Status(string message, bool warning = false)
        {
            recoveryNotice = false;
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
            menu.Items.Add("Restore selected display", null, (s,e) => { Show(); if (!edits.Busy && !Overlay) Run(() => Restore(false)); });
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
            FinishEdits();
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
            FinishEdits();
            closing = true;
            recovery.Stop(); settle.Stop(); liveTimer.Stop();
            RemoveEmergencyKey();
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

        // Coalesce notifications and follow-up reads. Repeated driver events
        // must not keep postponing a check that is already scheduled.
        void RecheckSoon()
        {
            if (!closing && !settle.IsEnabled) settle.Start();
        }
        void Schedule() => window.Dispatcher.BeginInvoke((Action)RecheckSoon);
        void DisplayChanged(object sender, EventArgs e) => Schedule();
        void PowerChanged(object sender, PowerModeChangedEventArgs e) { if (e.Mode == PowerModes.Resume) Schedule(); }
        void SessionChanged(object sender, SessionSwitchEventArgs e) { if (e.Reason == SessionSwitchReason.SessionUnlock) Schedule(); }

        static string Signature(IEnumerable<Display> displays) =>
            string.Join("|",displays.Select(x => x.Key + x.Device + x.Vendor + x.Block + x.Size));

        void Refresh(List<Display> current = null)
        {
            var list = current ?? Displays.List();
            guard.ClearReading();
            topology = Signature(list);
            editor.Populate(list, editor.Display?.Key);
        }

        void Recover(bool manual, List<Display> current = null, DateTime? readingTime = null)
        {
            if (edits.Busy || closing || Overlay) return;
            if (!manual && settings.Active.Count == 0 && !window.IsVisible && pendingRestore.Count == 0) return;
            bool watching = settings.Guard && store.Warning == null;
            try
            {
                var displays = current ?? Displays.List();
                if (Signature(displays) != topology)
                {
                    Amd.Close(); Nvidia.Close();
                    Refresh(displays);
                }
                int changed = 0, checkedCount = 0;
                string error = null;
                foreach (var d in displays)
                {
                    if (!d.IsSafe) continue;
                    try
                    {
                        // Finish a canceled preview first, even with recovery off.
                        // A failed rollback must not block the other monitors.
                        Snapshot original;
                        if (pendingRestore.TryGetValue(d.Key, out original))
                        {
                            engine.Restore(d.Key, original);
                            pendingRestore.Remove(d.Key);
                            guard.ClearReading(d.Key);
                            Status("Reconnected display restored.");
                        }
                        Assignment a;
                        if ((!manual && !watching) || !settings.Active.TryGetValue(d.Key, out a)) continue;
                        if (guard.Paused(d.Key))
                        {
                            error = d.Model + " · Automatic recovery is off after a restore. Refresh to resume.";
                            continue;
                        }
                        if (d.Vendor != a.Original.Vendor)
                        {
                            error = d.Model + " changed GPU. Review and apply again.";
                            continue;
                        }
                        var result = engine.Apply(d.Key, a.Profile.Values, true,
                            manual ? (Func<Snapshot,bool>)null : actual => guard.ConfirmMismatch(d.Key,actual,readingTime ?? DateTime.UtcNow));
                        if (result.Deferred)
                        {
                            error = d.Model + " · A change was detected. Waiting for a second reading.";
                            RecheckSoon();
                            continue;
                        }
                        guard.ClearReading(d.Key);
                        if (result.Limited)
                        {
                            error = d.Model + " · Tone verified. A driver color control is unavailable.";
                            Controls.Release(d.Vendor);
                        }
                        checkedCount++;
                        if (result.Changed)
                        {
                            changed++;
                            // Some drivers accept a write, then silently reset it.
                            if (watching) RecheckSoon();
                        }
                    }
                    catch (Exception e)
                    {
                        guard.ClearReading(d.Key);
                        bool retry = watching || pendingRestore.ContainsKey(d.Key);
                        if (retry) RecheckSoon();
                        error = d.Model + (retry ? " · Retrying. " : " · ") + e.Message;
                        Controls.Release(d.Vendor);
                    }
                }
                if (pendingRestore.Count == 0 && !watching) recovery.Stop();
                if (error != null) { Status(error, true); recoveryNotice = true; }
                else if (manual || changed > 0 || (recoveryNotice && checkedCount > 0))
                    Status(checkedCount == 0 ? "No confirmed profiles on connected SDR displays." :
                        "Verified " + checkedCount + " display(s). Restored " + changed + ".");
            }
            catch (Exception e)
            {
                guard.ClearReading();
                if (watching || pendingRestore.Count > 0) RecheckSoon();
                Status("Display check failed. " + e.Message, true);
                recoveryNotice = true;
            }
        }

        bool StartsWithWindows() => string.Equals(readStartup(), StartupCommand, StringComparison.OrdinalIgnoreCase);

        void SetStartup(bool enabled)
        {
            if (enabled != StartsWithWindows()) writeStartup(enabled ? StartupCommand : null);
            bool registered = StartsWithWindows();
            Find<CheckBox>("SignIn").IsChecked = registered;
            Find<CheckBox>("Startup").IsChecked = registered;
            if (registered != enabled) throw new IOException("Windows did not save the sign-in setting.");
        }

        void ConnectStartup()
        {
            var toggle = Find<CheckBox>("SignIn");
            Run(() => toggle.IsChecked = StartsWithWindows());
            toggle.Click += (s,e) =>
            {
                bool enable = toggle.IsChecked == true;
                try
                {
                    SetStartup(enable);
                    Status(enable ? "GammaRamp will start in the tray and restore your settings at sign-in." :
                        "Start with Windows is off. Saved profiles stay on this PC.");
                }
                catch (Exception ex)
                {
                    toggle.IsChecked = !enable;
                    Status("Could not change sign-in settings. " + ex.Message, true);
                }
            };
        }

        void Dialog(bool prefs)
        {
            if (edits.Pending?.Caution == true) return;
            FinishEdits();
            Find<TextBlock>("DialogTitle").Text = prefs ? "Preferences" : "Save profile";
            Find<StackPanel>("Prefs").Visibility = prefs ? Visibility.Visible : Visibility.Collapsed;
            Find<StackPanel>("NameDialog").Visibility = prefs ? Visibility.Collapsed : Visibility.Visible;
            Find<Grid>("Overlay").Visibility = Visibility.Visible;
            if (prefs)
            {
                Find<CheckBox>("Startup").IsChecked = Find<CheckBox>("SignIn").IsChecked = StartsWithWindows();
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
            bool oldStart = StartsWithWindows();
            bool oldWatch = settings.Guard, oldTray = settings.ToTray;
            settings.Guard = Find<CheckBox>("Watch").IsChecked == true;
            settings.ToTray = Find<CheckBox>("Tray").IsChecked == true;
            try
            {
                SetStartup(start);
                store.Save(settings);
            }
            catch
            {
                settings.Guard = oldWatch; settings.ToTray = oldTray;
                if (start != oldStart) SetStartup(oldStart);
                throw;
            }
            guard.ClearReading();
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
            Status("Saved “" + entry.Name + "” in your profile library.");
        }

        void SaveLibrary(List<Named> prior, Named selected)
        {
            try { store.Save(settings); }
            catch { settings.Profiles = prior; throw; }
            editor.Library(selected);
        }

        void Menu()
        {
            FinishEdits();
            OptionsMenu().IsOpen = true;
        }

        ContextMenu OptionsMenu()
        {
            var menu = new ContextMenu { PlacementTarget = Find<Button>("More"),
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            Add(menu, "Check display", CheckDisplay, editor.Display?.IsSafe == true && !edits.Busy);
            menu.Items.Add(new Separator());
            Add(menu, "Import profile or v1 scheme…", Import);
            Add(menu, "Export current sliders…", Export);
            menu.Items.Add(new Separator());
            Add(menu, "Delete saved profile…", Delete, editor.Selected != null);
            return menu;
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
            Status("Imported " + list.Count + " profile(s). Select one to apply it. Legacy values are approximate.");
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
