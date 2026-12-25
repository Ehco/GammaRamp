using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace GammaRamp
{
    internal sealed partial class App
    {
        readonly LiveEdits edits;
        readonly DispatcherTimer liveTimer = new DispatcherTimer(DispatcherPriority.Input) {
            Interval = TimeSpan.FromMilliseconds(55)
        };
        readonly Stopwatch lastInput = new Stopwatch();
        readonly Dictionary<string,Snapshot> pendingRestore = new Dictionary<string,Snapshot>();
        int lastSecond;
        string KeyId => editor.Display?.Key;

        void ConnectLiveControls()
        {
            Click("Undo", Undo);
            Click("Redo", Redo);
            Click("Keep", () => { if (edits.Pending?.Caution == true) SaveLive(true); });
            Click("Restore", () =>
            {
                if (edits.Pending?.Caution == true) CancelLive(false);
                else { FinishEdits(); Restore(false); }
            });
            editor.Edited += Edited;
            editor.Switching += FinishEdits;
            editor.Configured += () =>
            {
                UpdateActions();
                if (editor.Display?.IsSafe == true) Run(CheckDisplay);
            };
            liveTimer.Tick += (s,e) => PumpLive();
            window.SourceInitialized += (s,e) => InstallEmergencyKey();
            window.LocationChanged += (s,e) =>
            {
                if (window.IsVisible && editor.Display != null) editor.SchedulePaint();
            };
        }

        void UpdateActions()
        {
            bool safe = editor.Display?.IsSafe == true;
            bool caution = edits.Pending?.Caution == true;
            editor.Previewing = edits.Busy;
            Find<TextBlock>("Mode").Text = !safe ? "PAUSED" : caution ? "PREVIEW" : "LIVE";
            Find<Button>("Undo").IsEnabled = safe && edits.CanUndo(KeyId);
            Find<Button>("Redo").IsEnabled = safe && edits.CanRedo(KeyId);
            var keep = Find<Button>("Keep");
            keep.Visibility = caution ? Visibility.Visible : Visibility.Collapsed;
            keep.IsEnabled = safe && caution && lastInput.ElapsedMilliseconds >= 650;
            Find<CheckBox>("SignIn").Visibility = caution ? Visibility.Collapsed : Visibility.Visible;
            var restore = Find<Button>("Restore");
            restore.Content = caution ? "Revert" : "Restore original";
            restore.Visibility = caution || editor.Active != null ? Visibility.Visible : Visibility.Collapsed;
            restore.Margin = new Thickness(caution ? 0 : 18,0,0,0);
            restore.IsEnabled = safe && (caution || editor.Active != null);
            restore.ToolTip = caution ? "Cancel this adjustment (Esc)" : "Restore the colors from before GammaRamp";
            foreach (var name in new[] { "SaveAs", "More", "SettingsButton", "Refresh" })
                Find<Button>(name).IsEnabled = !caution;
            editor.Monitors.IsEnabled = !caution;
            Find<Panel>("ToneRows").IsEnabled = safe;
            Find<Panel>("ColorRows").IsEnabled = safe;
            Find<Button>("Neutral").IsEnabled = safe;
            editor.Profiles.IsEnabled = safe;
            if (!edits.Busy) editor.SchedulePaint();
        }

        void Edited(Named previous, int gesture)
        {
            if (closing || editor.Display?.IsSafe != true || Overlay) return;
            var next = editor.Current();
            try
            {
                if (store.ReadOnly) throw new IOException(store.Warning);
                if (pendingRestore.ContainsKey(KeyId)) throw new InvalidOperationException("A restore is pending. Reconnect and refresh this display.");
                if (!Tune.Readable(next.Values.Ramp()))
                {
                    editor.CancelGesture();
                    if (edits.Busy) CancelLive(false);
                    else editor.Adopt(previous,false);
                    Status("Blocked a curve that loses too much detail. Try a smaller change.",true);
                    return;
                }
                // Distinct gestures commit independently even when the next
                // one starts before the normal idle timer. A risky edit stays
                // one unconfirmed preview until the user keeps or reduces it.
                if (edits.Busy && edits.Pending.Gesture != gesture && !edits.Pending.Caution)
                {
                    edits.Confirm(false);
                    guard.Reset(KeyId);
                }
                edits.Queue(KeyId,gesture,previous,next);
                lastInput.Restart();
                lastSecond = -1;
                UpdateActions();
                if (!liveTimer.IsEnabled) liveTimer.Start();
            }
            catch (Exception ex)
            {
                if (!edits.Busy) editor.Adopt(previous,false);
                LiveFailure(ex);
            }
        }

        void PumpLive()
        {
            if (!edits.Busy) { liveTimer.Stop(); return; }
            try
            {
                bool dirty = edits.Pending.Dirty;
                edits.Flush();
                if (edits.Pending.Caution)
                {
                    var left = 15 - (int)lastInput.Elapsed.TotalSeconds;
                    if (left <= 0) { CancelLive(false); return; }
                    Find<Button>("Keep").IsEnabled = lastInput.ElapsedMilliseconds >= 650;
                    if (left != lastSecond)
                    {
                        lastSecond = left;
                        Status("Strong adjustment. Reverting in " + left + "s unless you keep it. Esc cancels.",true);
                    }
                }
                else if (!editor.Dragging && lastInput.ElapsedMilliseconds >= 360)
                    SaveLive(false);
                else if (dirty) Status("Live   ·   " + Describe(edits.Pending.To.Values));
            }
            catch (Exception ex) { LiveFailure(ex); }
        }

        void SaveLive(bool explicitKeep)
        {
            if (!edits.Busy) return;
            if (edits.Pending.Caution && lastInput.Elapsed.TotalSeconds >= 15) { CancelLive(false); return; }
            var step = edits.Pending;
            try
            {
                edits.Confirm(explicitKeep);
                liveTimer.Stop();
                guard.Reset(step.Key);
                if (settings.Guard) recovery.Start();
                if (step.Key != KeyId) return;
                editor.Adopt(step.To,true);
                UpdateActions();
                Status("Verified   ·   " + Describe(step.To.Values) + "   ·   Saved");
            }
            catch (Exception ex) { LiveFailure(ex); }
        }

        void FinishEdits()
        {
            if (!edits.Busy) return;
            if (edits.Pending.Caution) CancelLive(false);
            else SaveLive(false);
        }

        void LiveFailure(Exception error)
        {
            editor.CancelGesture();
            if (edits.Busy && !CancelLive(false)) return;
            liveTimer.Stop();
            // A failed gesture is never a new target. Keep protecting only
            // the last confirmed settings once the driver is available.
            guard.ClearReading(KeyId);
            if (settings.Guard && editor.Active != null && !guard.Paused(KeyId)) RecheckSoon();
            UpdateActions();
            Status(error.Message,true);
        }

        bool CancelLive(bool allowRedo)
        {
            if (!edits.Busy) return true;
            var step = edits.Pending;
            liveTimer.Stop();
            editor.CancelGesture();
            try
            {
                edits.Cancel(allowRedo);
                Status("Reverted   ·   " + Describe(step.From.Values));
                return true;
            }
            catch (Exception ex)
            {
                if (step.Before != null)
                {
                    pendingRestore[step.Key] = step.Before;
                    recovery.Start();
                    RecheckSoon();
                }
                guard.ClearReading(step.Key);
                Status("Restore pending. " + ex.Message,true);
                return false;
            }
            finally
            {
                // Never carry a canceled preview into the next edit, even
                // when the hardware rollback has to wait for a reconnect.
                if (step.Key == KeyId) editor.Adopt(step.From,true);
                UpdateActions();
            }
        }

        void Undo()
        {
            editor.CancelGesture();
            if (edits.Busy) { CancelLive(true); return; }
            if (editor.Display?.IsSafe != true || !edits.CanUndo(KeyId)) { Status("No earlier edit on this display."); return; }
            try
            {
                var undo = edits.Undo(KeyId,guard.Pause);
                editor.Adopt(undo.From,true);
                guard.Reset(KeyId);
                Status("Undone   ·   " + Describe(undo.From.Values));
            }
            catch (Exception ex) { LiveFailure(ex); }
            finally { UpdateActions(); }
        }

        void Redo()
        {
            if (edits.Busy || editor.Display?.IsSafe != true) return;
            if (!edits.Redo(KeyId)) { Status("Nothing to redo on this display."); return; }
            try
            {
                editor.Adopt(edits.Pending.To,false);
                lastInput.Restart(); lastSecond = -1;
                UpdateActions();
                if (edits.Pending.Caution) { liveTimer.Start(); PumpLive(); }
                else SaveLive(false);
            }
            catch (Exception ex) { LiveFailure(ex); }
        }

        static string Describe(Tune values)
        {
            var c = values.RGB;
            string gamma = c.All(x => x.Gamma == c[0].Gamma) ? (c[0].Gamma / 100.0).ToString("0.00",CultureInfo.InvariantCulture)
                : string.Join(" / ",c.Select(x => (x.Gamma / 100.0).ToString("0.00",CultureInfo.InvariantCulture)));
            return "Gamma " + gamma;
        }

        void CheckDisplay()
        {
            if (editor.Display?.IsSafe != true || edits.Busy) return;
            var live = engine.Inspect(KeyId);
            if (live.State.Ramp == null) { Status("Windows couldn't read the gamma ramp.",true); return; }
            var expected = live.Target(editor.Value);
            bool tone = Tune.Matches(live.State.Ramp,expected.Ramp);
            string detail = tone ? Describe(editor.Value) :
                Tune.Matches(live.State.Ramp,new Tune().Ramp()) ? "Neutral ramp (1.00)" : "Different tone curve";
            bool ok = Engine.Same(live.State, expected);
            if (!ok && tone) detail += "   ·   Color controls differ";
            Status((ok ? "Verified   ·   " : "Mismatch   ·   ") + detail +
                "   ·   " + DateTime.Now.ToString("HH:mm:ss") + (guard.Paused(KeyId) ? "   ·   Recovery paused" : ""),
                !ok || guard.Paused(KeyId));
        }

        void Restore(bool emergency)
        {
            string key = KeyId;
            if (key == null) return;
            if (emergency)
            {
                Dismiss();
                editor.CancelGesture();
                if (edits.Busy) CancelLive(false);
                guard.Pause(key);
            }
            var assignment = editor.Active;
            if (assignment == null)
            {
                if (emergency) Status("Live edit stopped. No saved adjustment on this display.");
                return;
            }
            if (!emergency && MessageBox.Show(window,"Restore the original colors and stop reapplying this profile? Your saved presets will stay in the library.",
                "Restore " + editor.Display.Model, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            guard.Pause(key);
            try { engine.Restore(key,assignment.Original); }
            catch (Exception error) when (emergency)
            {
                // A driver update may have removed an optional color API.
                // Still rescue the gamma ramp on the same identified output.
                engine.Restore(key, new Snapshot { Vendor = assignment.Original.Vendor, Ramp = assignment.Original.Ramp });
                Status("Original tone restored. Color recovery paused. " + error.Message,true);
                return;
            }
            pendingRestore.Remove(key);
            settings.Active.Remove(key);
            try { store.Save(settings); }
            catch
            {
                settings.Active[key] = assignment;
                throw new IOException("Colors restored. Could not update the saved profile. Automatic recovery is paused.");
            }
            edits.Forget(key);
            editor.Configure();
            Status("Original colors restored. Automatic adjustments stopped for this display.");
        }

        // Ctrl+Z and Ctrl+Y stay local. This one dedicated combination can
        // recover the selected display even if another app has keyboard focus.
        const int EmergencyId = 0x4752;
        const int HotkeyMessage = 0x0312;
        const uint CtrlAltShiftNoRepeat = 0x4007, F11 = 0x7a;
        HwndSource messages;
        bool registered;
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);

        void InstallEmergencyKey()
        {
            messages = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
            messages.AddHook(Hotkey);
            registered = RegisterHotKey(messages.Handle,EmergencyId,CtrlAltShiftNoRepeat,F11);
            if (!registered) Find<TextBlock>("Shortcuts").Text = "Ctrl+Z undo    ·    Ctrl+Y redo    ·    Global restore shortcut unavailable";
        }

        IntPtr Hotkey(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == HotkeyMessage && wParam.ToInt32() == EmergencyId)
            {
                handled = true;
                window.Dispatcher.BeginInvoke(DispatcherPriority.Send,(Action)(() => Run(() => Restore(true))));
            }
            return IntPtr.Zero;
        }

        void RemoveEmergencyKey()
        {
            if (registered) UnregisterHotKey(messages.Handle,EmergencyId);
            messages?.RemoveHook(Hotkey);
        }
    }
}
