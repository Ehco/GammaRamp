using System;
using System.Linq;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GammaRamp
{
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

        sealed class Fake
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
            for (int i = 0; i < 3; i++) guard.Record("A", DateTime.UtcNow.AddSeconds(i*20));
            Check(guard.Paused("A") && !guard.Paused("B"), "recurring conflicts pause the affected display");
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
            var ui = new Editor(w, data, (msg,warning) => ((TextBlock)w.FindName("Status")).Text = msg);
            ui.Populate(new System.Collections.Generic.List<Display> {
                new Display { Model = "Studio Display", Vendor = "NVIDIA", Adapter = "NVIDIA GeForce RTX", Key = "demo",
                    Device = @"\\.\DISPLAY1", Size = "2560 × 1440", Primary = true }
            }, null, new Controls { Info = "NVAPI", Saturation = new ControlRange(50,0,100,50,1,null),
                Hue = new ControlRange(0,0,359,0,1,null) });
            ui.Profiles.SelectedIndex = 2;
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
