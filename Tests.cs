using System;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GammaRamp
{
    // The application and this test build share the actual editor, WPF
    // bindings, gesture handlers and history code. No real monitor is touched.
    internal sealed partial class App
    {
        App(Engine fake, Store temporary, Func<string> readRegistration, Action<string> writeRegistration)
        {
            window = CreateWindow();
            settings = File.Exists(temporary.FileName) ? temporary.Load() : new Settings { Guard = false };
            readStartup = readRegistration;
            writeStartup = writeRegistration;
            store = temporary;
            engine = fake;
            editor = new Editor(window,settings,Status);
            edits = new LiveEdits(engine,settings,store.Save);
            ConnectLiveControls();
            ConnectStartup();
        }

        internal static void CheckEditor(Engine fake, Engine rebooted, Store temporary, Action<bool,string> check)
        {
            string registration = null;
            Func<string> read = () => registration;
            Action<string> write = command => registration = command;
            var app = new App(fake,temporary,read,write);
            var ui = app.editor;
            ui.Populate(new System.Collections.Generic.List<Display> {
                new Display { Key = "A", Model = "Test", Adapter = "Simulated", Device = "test", Vendor = "Test" }
            }, null, fake.Inspect("A").Controls);
            var rows = ui.Find<Panel>("ToneRows");
            var gamma = (Slider)((Grid)rows.Children[2]).Children[1];
            var brightness = (Slider)((Grid)rows.Children[0]).Children[1];
            var signIn = ui.Find<CheckBox>("SignIn");
            var keep = ui.Find<Button>("Keep");
            check(signIn.IsChecked == false && signIn.Visibility == Visibility.Visible && keep.Visibility == Visibility.Collapsed &&
                (string)signIn.Content == "Start with Windows", "Start with Windows is visible and opt-in during ordinary editing");
            signIn.IsChecked = true;
            signIn.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
            check(registration == "\"" + Assembly.GetExecutingAssembly().Location + "\" --tray" &&
                ui.Find<CheckBox>("Startup").IsChecked == true, "sign-in switch requests the quoted executable in tray mode");
            gamma.Value = 115;
            app.PumpLive();
            check(app.edits.Busy && fake.Inspect("A").State.Ramp[128] == 35990, "WPF slider to live output");
            check(keep.Visibility == Visibility.Collapsed, "ordinary sliders stay live without an Apply step");
            app.FinishEdits();
            check(temporary.Load().Active["A"].Profile.Values.RGB[0].Gamma == 115, "WPF live edit survives reload");
            var menuCheck = app.OptionsMenu().Items.OfType<MenuItem>().Single(m => (string)m.Header == "Check display");
            menuCheck.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            check(ui.Find<TextBlock>("Status").Text.StartsWith("Verified") && !app.edits.Busy,
                "display verification is available in the options menu");
            var restarted = new App(rebooted,temporary,read,write);
            var connected = new List<Display> {
                new Display { Key = "A", Vendor = "AMD", Device = "new ordinal", Model = "Test" }
            };
            restarted.topology = Signature(connected);
            restarted.editor.Populate(connected,null,rebooted.Inspect("A").Controls);
            check(restarted.Find<CheckBox>("SignIn").IsChecked == true && rebooted.Inspect("A").State.Ramp[128] == 32896,
                "new session starts with the saved sign-in preference and a reset display");
            restarted.Recover(true,connected);
            check(rebooted.Inspect("A").State.Ramp[128] == 35990 && !restarted.settings.Guard,
                "sign-in reapplies saved gamma after restart even when periodic recovery is off");
            restarted.Dialog(true);
            restarted.Find<CheckBox>("Startup").IsChecked = false;
            restarted.Preferences();
            check(registration == null && restarted.Find<CheckBox>("SignIn").IsChecked == false && temporary.Load().Active.Count == 1,
                "Preferences disables the sign-in switch without deleting saved profiles");
            restarted.editor.Paint();
            check(app.HistoryShortcut(Key.Z,ModifierKeys.Control,false) && gamma.Value == 100 &&
                fake.Inspect("A").State.Ramp[128] == 32896, "Ctrl+Z restores screen and control");
            check(app.HistoryShortcut(Key.Y,ModifierKeys.Control,false) && gamma.Value == 115 &&
                fake.Inspect("A").State.Ramp[128] == 35990, "Ctrl+Y restores screen and control");
            app.Dialog(false);
            check(!app.HistoryShortcut(Key.Z,ModifierKeys.Control,false), "profile name input keeps native undo");
            app.Dismiss();
            gamma.Value = 128;
            brightness.Value = 56;
            app.PumpLive();
            app.FinishEdits();
            ui.Find<Button>("Undo").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(gamma.Value == 128 && brightness.Value == 50, "rapid changes to different sliders undo separately");
            ui.Find<Button>("Redo").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(gamma.Value == 128 && brightness.Value == 56, "redo button replays the most recent slider");
            gamma.Value = 180; app.PumpLive();
            check(app.edits.Pending.Caution && keep.Visibility == Visibility.Visible && signIn.Visibility == Visibility.Collapsed &&
                (string)keep.Content == "Keep changes" && (string)ui.Find<Button>("Restore").Content == "Revert",
                "strong slider changes activate the WPF safety timer");
            ui.Find<Button>("Restore").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            check(gamma.Value == 128 && app.edits.Pending == null && keep.Visibility == Visibility.Collapsed &&
                signIn.Visibility == Visibility.Visible, "revert returns to live mode and removes confirmation");
            app.Restore(true);
            check(!temporary.Load().Active.Any() && gamma.Value == 100 && brightness.Value == 50 &&
                fake.Inspect("A").State.Ramp.SequenceEqual(new Tune().Ramp()), "emergency restore clears automatic reapplication");
            app.liveTimer.Stop();
            app.recovery.Stop();
            app.settle.Stop();
            ui.Paint();
        }

        internal static void CheckRecovery(Store temporary, Action<bool,string> check)
        {
            var a = new Tests.Fake { Ignore = true };
            var b = new Tests.Fake();
            bool offline = false;
            var engine = new Engine(key => {
                if (key == "A" && offline) throw new InvalidOperationException("Driver restarting");
                return (key == "A" ? a : b).Read("A");
            });
            var app = new App(engine,temporary,() => null,_ => {});
            var connected = new List<Display> {
                new Display { Key = "A", Model = "First", Device = "1", Vendor = "AMD" },
                new Display { Key = "B", Model = "Second", Device = "2", Vendor = "AMD" }
            };
            app.topology = Signature(connected);
            app.settings.Guard = true;
            app.settings.Active.Clear();
            foreach (var d in connected)
                app.settings.Active[d.Key] = new Assignment { Original = engine.Inspect(d.Key).State, Profile = Tests.Setting(125) };
            app.editor.Populate(connected,null,engine.Inspect("A").Controls);
            var target = Tests.Setting(125).Values.Ramp();
            var now = DateTime.UtcNow;
            Action tick = () => {
                now = now.AddSeconds(3);
                app.settle.Stop(); // Simulate the one-shot timer firing.
                app.Recover(false,connected,now);
            };
            tick();
            check(a.Writes == 0 && b.Writes == 0 && app.settle.IsEnabled, "recovery waits for a stable mismatch");
            for (int i = 0; i < 7; ++i) tick();
            check(a.Writes == 4 && b.Writes == 1 && b.Lut.SequenceEqual(target) && app.settle.IsEnabled,
                "a driver ignoring four corrections keeps getting retries without rewriting a matching display");
            a.Ignore = false;
            tick(); tick();
            check(a.Writes == 5 && a.Lut.SequenceEqual(target) && app.settle.IsEnabled,
                "recovery succeeds when the driver returns and schedules a follow-up read");
            for (int i = 0; i < 12; ++i)
            {
                a.Lut = new Tune().Ramp();
                tick(); tick();
            }
            check(a.Writes == 17 && a.Lut.SequenceEqual(target), "repeated resets never exhaust automatic recovery");
            tick(); tick();
            check(a.Writes == 17 && b.Writes == 1 && !app.settle.IsEnabled,
                "verified values end fast retries without redundant writes");

            // Lose the driver halfway through a preview. Its rollback has
            // priority over the saved profile and belongs only to display A.
            var rows = app.editor.Find<Panel>("ToneRows");
            var gamma = (Slider)((Grid)rows.Children[2]).Children[1];
            gamma.Value = 180;
            app.PumpLive();
            offline = true;
            app.CancelLive(false);
            b.Lut = new Tune().Ramp();
            tick(); tick();
            check(app.pendingRestore.ContainsKey("A") && app.settle.IsEnabled && b.Lut.SequenceEqual(target),
                "an offline display with a pending rollback does not block a second display");
            offline = false;
            tick();
            check(!app.pendingRestore.ContainsKey("A") && a.Lut.SequenceEqual(target) && gamma.Value == 125,
                "after reconnect the canceled preview is rolled back on screen and in the editor");

            offline = true;
            gamma.Value = 150;
            app.PumpLive();
            a.Lut = new Tune().Ramp();
            tick(); tick(); tick();
            check(!app.edits.Busy && !app.guard.Paused("A") && app.settle.IsEnabled,
                "a failed live edit and repeated read errors keep recovery enabled");
            offline = false;
            tick(); tick();
            check(a.Lut.SequenceEqual(target) && gamma.Value == 125 && app.settings.Active["A"].Profile.Values.RGB[0].Gamma == 125,
                "when the driver is back only the last confirmed values are reapplied");

            int before = a.Writes;
            a.Lut = new Tune().Ramp();
            connected[0].Block = "HDR";
            app.topology = Signature(connected);
            tick(); tick();
            connected[0].Block = null;
            connected[0].Vendor = "NVIDIA";
            app.topology = Signature(connected);
            tick(); tick();
            check(a.Writes == before, "persistent recovery respects HDR and a changed GPU");
            connected[0].Vendor = "AMD";
            app.topology = Signature(connected);
            tick();
            app.settings.Guard = false;
            tick(); tick();
            check(a.Writes == before && !app.settle.IsEnabled, "turning recovery off cancels a queued correction");
            app.recovery.Stop(); app.settle.Stop();
        }
    }

    internal static class Tests
    {
        static string Describe(ControlRange r)
        {
            return r == null ? "unavailable" : $"{r.Value} (range {r.Low}..{r.High}, neutral {r.Neutral})";
        }

        static void Probe()
        {
            var found = Displays.List();
            Console.WriteLine($"Read only. {found.Count} active display(s).");
            foreach (var d in found)
            {
                var c = Controls.Read(d);
                var lut = Gdi.Read(d.Device);
                Console.WriteLine($"{d} | {d.Size} | {d.Adapter} | {d.Vendor} | {d.Block ?? "SDR"} | {(d.Identity != null ? "EDID" : "path")}");
                Console.WriteLine($"  {c.Info} saturation {Describe(c.Saturation)} hue {Describe(c.Hue)}");
                Console.WriteLine(lut == null ? "  Ramp unreadable" :
                    $"  Midpoints {lut[128]}, {lut[384]}, {lut[640]} | {lut.Take(256).Distinct().Count()} distinct red levels");
            }
            Nvidia.Close();
            Amd.Close();
        }

        // For local development only. No test writes to a display unless
        // the explicitly named hardware round-trip argument is supplied.
        static void RoundTrip()
        {
            var inputs = Displays.List().Where(d => d.IsSafe && (d.Vendor == "AMD" || d.Vendor == "NVIDIA"))
                .GroupBy(d => d.Vendor).Select(g => g.First()).ToArray();
            var engine = new Engine();
            foreach (var d in inputs)
            {
                var before = Live.Read(d.Key).State;
                if (before.Saturation == null || before.Hue == null || !Tune.Matches(before.Ramp, new Tune().Ramp()))
                    throw new InvalidOperationException("Requires a neutral SDR ramp and both vendor controls.");
                var t = new Tune { Vibrance = 55, Hue = 3 };
                foreach (var c in t.RGB) c.Gamma = 180;
                Console.WriteLine("Testing " + d.Vendor + " / " + d.Model);
                try
                {
                    var trial = engine.Apply(d.Key, t);
                    System.Threading.Thread.Sleep(240);
                    var after = Live.Read(d.Key).State;
                    Console.WriteLine($"Changed {trial.Changed}, midpoint {after.Ramp[128]}, distinct {after.Ramp.Take(256).Distinct().Count()}, saturation {after.Saturation}, hue {after.Hue}.");
                    if (!trial.Verified()) throw new Exception("Driver lost the applied values.");
                    foreach (var neighbor in Displays.List().Where(n => n.IsSafe && n.Key != d.Key))
                    {
                        var other = Live.Read(neighbor.Key).State;
                        Console.WriteLine($"Neighbor {neighbor.Model} midpoint {other.Ramp[128]}, saturation {other.Saturation}, hue {other.Hue}.");
                    }
                }
                finally
                {
                    engine.Restore(d.Key, before);
                    var end = Live.Read(d.Key).State;
                    Console.WriteLine($"Restored {d.Vendor} gamma exact {end.Ramp.SequenceEqual(before.Ramp)}, saturation {end.Saturation == before.Saturation}, hue {end.Hue == before.Hue}.");
                    if (!engine.Verify(d.Key, before)) throw new Exception("Restoration failed.");
                }
            }
            Nvidia.Close();
            Amd.Close();
        }

        static int passed;
        static void Check(bool ok, string description)
        {
            if (!ok) throw new Exception("FAIL " + description);
            Console.WriteLine("PASS " + description);
            passed++;
        }
        static void Fails(Action action, string description)
        {
            try { action(); }
            catch { Check(true,description); return; }
            throw new Exception("Expected failure: " + description);
        }

        internal sealed class Fake
        {
            public ushort[] Lut = new Tune().Ramp();
            public int Sat = 100, Hue = 0, Writes;
            public bool Ignore, Missing, Reject;
            public Live Read(string key)
            {
                if (key != "A") throw new Exception("Unknown output");
                return new Live {
                    State = new Snapshot { Ramp = Lut, Vendor = "AMD",
                        Saturation = Missing ? (int?)null : Sat, Hue = Hue },
                    Controls = new Controls {
                        Saturation = Missing ? null : new ControlRange(Sat,0,200,100,1,v => { Sat = v; Writes++; return true; }),
                        Hue = new ControlRange(Hue,-30,30,0,1,v => { if (Reject) return false; Hue = v; Writes++; return true; })
                    },
                    SetRamp = lut => { Writes++; if (!Ignore) Lut = lut; return true; }
                };
            }
        }

        internal static Named Setting(int gamma, string label = "Custom")
        {
            var setting = new Named { Name = label, Values = new Tune() };
            foreach (var channel in setting.Values.RGB) channel.Gamma = gamma;
            return setting;
        }

        static void LiveTests()
        {
            var a = new Fake();
            var b = new Fake();
            var fake = new Engine(k => (k == "A" ? a : b).Read("A"));
            var settings = new Settings();
            int saves = 0;
            var edits = new LiveEdits(fake,settings,s => { s.Validate(); saves++; });
            var neutral = Setting(100);
            var first = Setting(115);
            var second = Setting(125);
            var strong = Setting(180);
            edits.Queue("A",1,neutral,Setting(108));
            edits.Queue("A",1,neutral,Setting(110));
            edits.Flush();
            Check(a.Writes == 1 && a.Lut.SequenceEqual(Setting(110).Values.Ramp()) && saves == 0,
                "live movement coalesces rapid edits and only writes the latest value");
            edits.Queue("A",1,neutral,first);
            edits.Flush(); edits.Confirm(false);
            Check(a.Writes == 2 && saves == 1 && settings.Active["A"].Profile.Values.Same(first.Values), "one drag makes one save");
            edits.Undo("A");
            Check(a.Lut.SequenceEqual(neutral.Values.Ramp()) && !edits.CanUndo("A") && edits.CanRedo("A") && !settings.Active.ContainsKey("A"),
                "undo restores the starting LUT and removes a first assignment");
            edits.Redo("A"); edits.Confirm(false);
            Check(a.Lut.SequenceEqual(first.Values.Ramp()) && !edits.CanRedo("A"), "redo restores the whole drag");
            edits.Queue("B",2,neutral,second); edits.Confirm(false);
            edits.Undo("A");
            Check(b.Lut.SequenceEqual(second.Values.Ramp()) && settings.Active.ContainsKey("B") && !settings.Active.ContainsKey("A"),
                "one display's undo leaves the other display alone");
            edits.Queue("A",3,neutral,second); edits.Confirm(false);
            Check(!edits.CanRedo("A"), "new edit invalidates a redo branch");
            edits.Queue("A",4,second,strong);
            edits.Flush();
            Check(edits.Pending.Caution && !LiveEdits.NeedsConfirmation(first.Values) && LiveEdits.NeedsConfirmation(Setting(170).Values),
                "1.15 saves automatically and 1.70 or higher requires explicit confirmation");
            Fails(() => edits.Confirm(false), "strong previews cannot be committed by an idle timer");
            edits.Cancel(false);
            Check(a.Lut.SequenceEqual(second.Values.Ramp()) && settings.Active["A"].Profile.Values.Same(second.Values), "timer rollback leaves the previous save intact");
            edits.Queue("A",5,second,first); edits.Flush();
            edits.Undo("A"); edits.Flush();
            Check(a.Lut.SequenceEqual(second.Values.Ramp()) && edits.CanRedo("A"), "undo during a live gesture stops queued writes");
            edits.Redo("A"); edits.Confirm(false);
            Check(a.Lut.SequenceEqual(first.Values.Ramp()), "redo after an interrupted gesture");
            edits.Queue("A",6,first,strong); edits.Confirm(true);
            edits.Undo("A"); edits.Redo("A");
            Check(edits.Pending.Caution && settings.Active["A"].Profile.Values.Same(first.Values), "redo of a strong profile restores its safety timer");
            edits.Cancel(false);
            var fullDisk = new LiveEdits(fake,settings,s => { throw new IOException("Simulated full disk"); });
            fullDisk.Queue("A",7,first,second);
            Fails(() => fullDisk.Confirm(false), "failed persistence reported");
            fullDisk.Cancel(false);
            Check(a.Lut.SequenceEqual(first.Values.Ramp()) && settings.Active["A"].Profile.Values.Same(first.Values),
                "failed persistence rolls the desktop and settings back together");
            var before = a.Writes;
            var sat = first.Values.Copy(); sat.Vibrance = 68;
            fake.Apply("A",sat);
            Check(a.Writes == before+1 && a.Sat == 136, "saturation does not cause a redundant gamma write");
            var guard = new Guard();
            var now = DateTime.UtcNow;
            var target = first.Values;
            before = a.Writes;
            var delayed = fake.Apply("A",target,true,s => guard.ConfirmMismatch("A",s,now));
            Check(delayed.Deferred && before == a.Writes, "first unexplained mismatch is read-only");
            a.Sat = 134;
            delayed = fake.Apply("A",target,true,s => guard.ConfirmMismatch("A",s,now.AddSeconds(3)));
            Check(delayed.Deferred && before == a.Writes, "different second reading restarts the stability check");
            var corrected = fake.Apply("A",target,true,s => guard.ConfirmMismatch("A",s,now.AddSeconds(6)));
            Check(corrected.Changed && a.Writes == before+1 && a.Sat == 100, "two matching readings permit one correction");
            guard.ClearReading("A");
            Check(!guard.ConfirmMismatch("A",corrected.Before,now.AddSeconds(7)), "a new mismatch requires fresh confirmation");
            var other = new Fake();
            other.Lut = Setting(120).Values.Ramp();
            var calibrated = new LiveEdits(new Engine(other.Read),new Settings(),s => s.Validate());
            calibrated.Queue("A",1,neutral,first); calibrated.Confirm(false); calibrated.Undo("A");
            Check(other.Lut.SequenceEqual(Setting(120).Values.Ramp()), "undo restores the exact starting calibration");

            bool writable = true;
            var undoTest = new LiveEdits(new Engine(other.Read),new Settings(),s => {
                if (!writable) throw new IOException("Simulated full disk");
            });
            undoTest.Queue("A",1,neutral,first); undoTest.Confirm(false);
            writable = false;
            Fails(() => undoTest.Undo("A",guard.Pause), "failed save after undo is reported");
            Check(guard.Paused("A") && other.Lut.SequenceEqual(Setting(120).Values.Ramp()),
                "recovery cannot undo an explicit restore if saving failed");
        }

        static void Test()
        {
            Check(Displays.LayoutValid(), "x64 Windows display structures");
            var neutral = new Tune().Ramp();
            Check(Enumerable.Range(0,768).All(i => neutral[i] == i % 256 * 257), "exact neutral ramp");
            var t = new Tune();
            for (int gamma = 50; gamma <= 400; gamma++)
            {
                foreach (var c in t.RGB) c.Gamma = gamma;
                var ramp = t.Ramp();
                if (ramp[0] != 0 || ramp[255] != 65535 || !Tune.Readable(ramp) || ramp.Take(256).Distinct().Count() != 256)
                    throw new Exception("Incorrect tone curve " + gamma);
            }
            Check(true, "351 gamma settings from 0.50 to 4.00 retain endpoints and 256 distinct 16-bit levels");
            t = new Tune(); t.RGB[0].Gamma = 180;
            Check(t.Ramp()[128] == 44687 && t.Ramp().Skip(256).SequenceEqual(neutral.Skip(256)),
                "gamma 1.80 lifts red midtones and leaves green and blue alone");
            t.RGB[0].Gamma = 101;
            Check(!Tune.Matches(neutral,t.Ramp()), "small gamma edits do not look like identity");
            t.RGB[1].Brightness = 60; t.RGB[2].Contrast = 60;
            Check(t.Ramp()[384] > neutral[384] && t.Ramp()[512+64] < neutral[512+64] && t.Ramp()[512+192] > neutral[512+192],
                "brightness and contrast work independently");
            var temp = t.Ramp();
            t.Vibrance = 77; t.Hue = -17;
            Check(t.Ramp().SequenceEqual(temp), "saturation and hue never tint the RGB ramp");
            Check(Tune.Matches(temp.Select(v => (ushort)(v & 0xff00)).ToArray(), temp), "quantized driver readback");
            var bad = new Tune(); bad.RGB[1].Gamma = 400; bad.RGB[1].Brightness = 100;
            Check(!Tune.Readable(bad.Ramp()), "near-white channel blocked");
            bad.RGB[0].Gamma = 0;
            Fails(() => bad.Ramp(), "invalid gamma blocked");
            var nv = new ControlRange(65,0,100,50,1,null);
            var amd = new ControlRange(130,0,200,100,1,null);
            Check(nv.Scale(65) == 65 && amd.Scale(65) == 130 && nv.Percent() == amd.Percent(), "normalized AMD and NVIDIA saturation");
            Check(new ControlRange(340,0,359,0,1,null).Angle(-20) == 340 &&
                new ControlRange(340,0,359,0,1,null).SignedAngle == -20, "wrapped NVIDIA hue");
            var displays = new[] { new Display { Device = "1", Identity = "a", PathKey = "p" },
                new Display { Device = "2", Identity = "b", PathKey = "q" } };
            Displays.Identify(displays);
            displays[0].Device = "3"; displays[0].PathKey = "new";
            Displays.Identify(displays);
            Check(displays[0].Key == "a", "EDID match survives renumbering and a changed port path");
            displays[1].Identity = "a"; Displays.Identify(displays);
            Check(displays[0].Key == "new" && displays[1].Key == "q", "duplicate EDIDs split by target path");
            displays[1].PathKey = "new"; Displays.Identify(displays);
            Check(displays.All(d => !d.IsSafe), "ambiguous displays blocked");

            var device = new Fake();
            var engine = new Engine(device.Read);
            var backup = device.Read("A").State;
            var change = engine.Apply("A", t);
            Check(change.Changed && change.Verified() && device.Sat == 154 && device.Hue == -17,
                "readback after tone, saturation and hue writes");
            int writes = device.Writes;
            Check(!engine.Apply("A", t).Changed && writes == device.Writes, "no redundant writes");
            change.Undo();
            Check(engine.Verify("A",backup), "cancel restores all controls");
            device.Ignore = true;
            Fails(() => engine.Apply("A", t), "driver reports success but discards the LUT");
            Check(engine.Verify("A",backup), "silent failure rolls back color");
            device.Ignore = false; device.Reject = true;
            Fails(() => engine.Apply("A",t), "driver rejects hue");
            Check(engine.Verify("A",backup), "partial write rolls back tone and saturation");
            device.Lut = Enumerable.Repeat(ushort.MaxValue,768).ToArray();
            Fails(() => engine.Apply("A",t), "a white screen cannot replace the baseline snapshot");
            engine.Restore("A",backup);
            Check(device.Lut.SequenceEqual(neutral), "known-good ramp can still restore a flat white display");
            device.Reject = false; device.Missing = true;
            Fails(() => engine.Apply("A",t), "unavailable saturation rejected on manual apply");
            var recovery = engine.Apply("A",t,true);
            Check(recovery.Limited && recovery.Verified() && device.Lut.SequenceEqual(t.Ramp()) && t.Vibrance == 77,
                "lost driver support still permits gamma recovery without changing the profile");
            Fails(() => engine.Apply("B",t), "unplugged display cannot redirect a write");
            var guard = new Guard();
            guard.Pause("A");
            guard.ClearReading();
            Check(guard.Paused("A") && !guard.Paused("B"), "an explicit restore blocks reapplication only on its own display");
            guard.Reset();
            Check(!guard.Paused("A"), "manual reset resumes protection");

            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"GammaRamp-tests-" + Guid.NewGuid().ToString("N"));
            var store = new Store(dir);
            var settings = store.Load();
            var name = new Named { Name = "Café • 工作", Values = t.Copy() };
            settings.Profiles.Add(name);
            settings.Active.Add("screen",new Assignment { Original = backup, Profile = name });
            store.Save(settings);
            settings.Profiles[0].Name = "Updated";
            store.Save(settings);
            var reloaded = store.Load();
            Check(reloaded.Profiles.Single().Name == "Updated" && reloaded.Active["screen"].Profile.Values.Same(t) &&
                reloaded.Active["screen"].Original.Ramp.SequenceEqual(neutral), "restart preserves active profile and restoration data");
            var portable = Path.Combine(dir,"portable.json");
            Store.Export(portable,name);
            Check(Store.Import(portable).Single().Values.Same(t) && !File.ReadAllText(portable).Contains("Original"), "portable profile round trip");
            File.WriteAllText(portable,"{\"version\":1,\"displays\":{\"1\":{\"r\":[0,0,50],\"g\":[0,0,57],\"b\":[0,0,80]}}}");
            var legacy = Store.Import(portable).Single().Values;
            Check(legacy.RGB[0].Gamma == 100 && legacy.RGB[1].Gamma == 170 && legacy.RGB[2].Gamma == 400, "v1 scheme conversion");
            File.WriteAllText(portable,"{}");
            Fails(() => Store.Import(portable), "invalid file rejected");
            File.WriteAllText(store.FileName,"{");
            var recovered = store.Load();
            Check(store.Warning != null && recovered.Profiles.Single().Name == "Café • 工作", "damaged settings recovered from Unicode backup");
            store.Save(recovered);
            Check(store.Load().Profiles.Single().Values.Same(t), "backup survives a recovery save");
            File.WriteAllText(store.FileName,"{}");
            File.WriteAllText(store.FileName + ".bak","{}");
            store.Load();
            Fails(() => store.Save(recovered), "two corrupt settings files are never replaced");
            foreach (var path in Directory.GetFiles(dir)) File.Delete(path);
            LiveTests();
            var testStore = new Store(dir);
            App.CheckEditor(new Engine(new Fake().Read),new Engine(new Fake().Read),testStore,Check);
            App.CheckRecovery(testStore,Check);
            foreach (var path in Directory.GetFiles(dir)) File.Delete(path);
            Directory.Delete(dir);
            Console.WriteLine(passed + " checks passed. No display writes.");
        }

        static void Render()
        {
            var app = new Application();
            var w = App.CreateWindow();
            var data = new Settings();
            var sample = new Tune { Vibrance = 63 };
            foreach (var c in sample.RGB) { c.Gamma = 134; c.Brightness = 52; c.Contrast = 55; }
            data.Profiles.Add(new Named { Name = "Evening", Values = sample });
            data.Active["demo"] = new Assignment { Profile = data.Profiles[0], Original = new Snapshot { Ramp = new Tune().Ramp() } };
            var ui = new Editor(w, data, (msg,warning) => ((TextBlock)w.FindName("Status")).Text = msg);
            ui.Populate(new System.Collections.Generic.List<Display> {
                new Display { Model = "Studio Display", Vendor = "NVIDIA", Adapter = "NVIDIA GeForce RTX", Key = "demo",
                    Device = @"\\.\DISPLAY1", Size = "2560 × 1440", Primary = true }
            }, null, new Controls { Info = "NVAPI", Saturation = new ControlRange(50,0,100,50,1,null),
                Hue = new ControlRange(0,0,359,0,1,null) });
            ui.Find<Button>("Undo").IsEnabled = true;
            ui.Find<Button>("Restore").IsEnabled = true;
            ui.Find<TextBlock>("Status").Text = "Verified   ·   Gamma 1.34   ·   Saved";
            ui.Paint();
            var frame = (FrameworkElement)w.Content;
            int width = (int)w.Width, height = (int)w.Height;
            frame.Measure(new Size(width,height));
            frame.Arrange(new Rect(0,0,width,height));
            frame.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);
            bitmap.Render(frame);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var fs = File.Create("bin/preview.png")) encoder.Save(fs);
            using (var file = new BinaryWriter(File.Create("bin/GammaRamp.ico")))
            {
                int[] sizes = { 16,24,32,48,64,128,256 };
                file.Write((short)0); file.Write((short)1); file.Write((short)sizes.Length);
                int offset = 6 + sizes.Length*16;
                var blobs = new System.Collections.Generic.List<byte[]>();
                foreach (var size in sizes)
                {
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(Preview.Logo(size)));
                    using (var stream = new MemoryStream())
                    {
                        png.Save(stream);
                        var bytes = stream.ToArray();
                        file.Write((byte)size); file.Write((byte)size); file.Write((short)0);
                        file.Write((short)1); file.Write((short)32); file.Write(bytes.Length);
                        file.Write(offset); offset += bytes.Length; blobs.Add(bytes);
                    }
                }
                foreach (var bytes in blobs) file.Write(bytes);
            }
            app.Shutdown();
        }

        [STAThread] public static int Main(string[] args)
        {
            try
            {
                if (args[0] == "Probe") Probe();
                if (args[0] == "Test") Test();
                if (args[0] == "--hardware-round-trip") RoundTrip();
                if (args[0] == "Render") Render();
                return 0;
            }
            catch (Exception e) { Console.WriteLine(e); return 1; }
        }
    }
}
