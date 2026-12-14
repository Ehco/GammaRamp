using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace GammaRamp
{
    internal sealed class Live
    {
        public Snapshot State;
        public Controls Controls;
        public Func<ushort[],bool> SetRamp;

        public static Live Read(string key)
        {
            var d = Displays.List().SingleOrDefault(x => key != null && x.Key == key);
            if (d == null) throw new InvalidOperationException("Display disconnected. Refresh and select it again.");
            if (!d.IsSafe) throw new InvalidOperationException(d.Block);
            var controls = GammaRamp.Controls.Read(d);
            var ramp = Gdi.Read(d.Device);
            // A broken driver may return a flat ramp after a rejected write.
            // Still allow restoring a known-good snapshot in that situation.
            return new Live {
                Controls = controls, SetRamp = values => Gdi.Write(d.Device, values),
                State = new Snapshot {
                    Ramp = ramp, Vendor = d.Vendor, Saturation = controls.Saturation?.Value, Hue = controls.Hue?.Value
                }
            };
        }

        public Snapshot Target(Tune tune)
        {
            var ramp = tune.Ramp();
            if (!Tune.Readable(ramp)) throw new InvalidOperationException("This curve loses too much detail. Reduce brightness or contrast.");
            var sat = Controls.Saturation;
            var hue = Controls.Hue;
            if (sat == null && tune.Vibrance != 50)
                throw new InvalidOperationException("This display has no saturation control. Reset vibrance to 50%.");
            if (hue == null && tune.Hue != 0)
                throw new InvalidOperationException("This display has no hue control. Reset hue to 0°.");
            if (hue != null && (tune.Hue < hue.AngleMin || tune.Hue > hue.AngleMax))
                throw new InvalidOperationException("Hue is outside this driver's range. Adjust the profile first.");
            return new Snapshot { Ramp = ramp, Vendor = State.Vendor,
                Saturation = sat?.Scale(tune.Vibrance), Hue = hue?.Angle(tune.Hue) };
        }
    }

    // Transactions never use an assumed display ordinal. Re-read the same
    // physical output after each write and restore the complete previous state
    // on any partial failure, including GDI's silent success case.
    internal sealed class Engine
    {
        readonly Func<string, Live> read;
        public Engine(Func<string,Live> reader = null) { read = reader ?? Live.Read; }
        public Live Inspect(string key) => read(key);

        internal static bool Same(Snapshot actual, Snapshot target) =>
            Tune.Matches(actual.Ramp, target.Ramp) &&
            (!target.Saturation.HasValue || target.Saturation == actual.Saturation) &&
            (!target.Hue.HasValue || target.Hue == actual.Hue);

        static void Check(ControlRange range, int? value, string what)
        {
            if (value.HasValue && (range == null || value < range.Low || value > range.High))
                throw new InvalidOperationException("Can't restore " + what + " on this driver.");
        }

        void Write(string key, Live live, Snapshot target)
        {
            if (target.Vendor != live.State.Vendor)
                throw new InvalidOperationException("Graphics adapter changed. Review the profile first.");
            Check(live.Controls.Saturation, target.Saturation, "saturation");
            Check(live.Controls.Hue, target.Hue, "hue");
            if (!Tune.Readable(target.Ramp)) throw new InvalidOperationException("This curve loses too much detail.");
            bool color = false;
            var failed = new List<string>();
            if (target.Saturation.HasValue && live.State.Saturation != target.Saturation)
            {
                color = true;
                if (!live.Controls.Saturation.Write(target.Saturation.Value)) failed.Add("saturation");
            }
            if (target.Hue.HasValue && live.State.Hue != target.Hue)
            {
                color = true;
                if (!live.Controls.Hue.Write(target.Hue.Value)) failed.Add("hue");
            }
            // Color changes can disturb the LUT. Re-read it instead of always
            // writing a second time, which can produce a visible flash.
            if (color) live = read(key);
            if (!Tune.Matches(live.State.Ramp, target.Ramp) && !live.SetRamp(target.Ramp))
                failed.Add("gamma");
            if (failed.Count > 0)
                throw new InvalidOperationException("The driver rejected " + string.Join(", ", failed) + ".");
        }

        public bool Verify(string key, Snapshot target)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (attempt != 0) Thread.Sleep(60);
                if (Same(read(key).State, target)) return true;
            }
            return false;
        }

        public void Restore(string key, Snapshot target)
        {
            var live = read(key);
            if (Same(live.State, target)) return;
            Write(key, live, target);
            if (!Verify(key, target)) throw new InvalidOperationException("The driver did not restore the previous display settings.");
        }

        public Change Apply(string key, Tune values, bool recoverTone = false, Func<Snapshot,bool> confirmMismatch = null)
        {
            var live = read(key);
            if (!Tune.Readable(live.State.Ramp))
                throw new InvalidOperationException("Can't back up a readable gamma ramp. No changes made.");
            bool limited = false;
            if (recoverTone)
            {
                // A driver upgrade may remove one optional control. Preserve
                // the confirmed curve and leave that unavailable control alone.
                values = values.Copy();
                if (live.Controls.Saturation == null && values.Vibrance != 50)
                {
                    values.Vibrance = 50;
                    limited = true;
                }
                var hue = live.Controls.Hue;
                if (values.Hue < (hue?.AngleMin ?? 0) || values.Hue > (hue?.AngleMax ?? 0))
                {
                    values.Hue = hue?.SignedAngle ?? 0;
                    limited = true;
                }
            }
            var target = live.Target(values);
            var change = new Change(this, key, live.State, target) { Limited = limited };
            if (Same(live.State, target)) return change;
            if (confirmMismatch != null && !confirmMismatch(live.State))
            {
                change.Deferred = true;
                return change;
            }
            try
            {
                Write(key, live, target);
                if (!Verify(key, target))
                    throw new InvalidOperationException("The driver ignored a change. Try a gentler curve or turn off competing color tools.");
                change.Changed = true;
                return change;
            }
            catch (Exception error)
            {
                try { Restore(key, live.State); }
                catch (Exception rollback)
                {
                    throw new InvalidOperationException(error.Message + " Restore failed. " + rollback.Message);
                }
                throw new InvalidOperationException(error.Message + " Previous settings verified.");
            }
        }

        internal sealed class Change
        {
            readonly Engine engine;
            public readonly string Key;
            public readonly Snapshot Before, Target;
            public bool Changed, Limited, Deferred;
            public Change(Engine owner, string key, Snapshot before, Snapshot target)
            {
                engine = owner; Key = key; Before = before; Target = target;
            }
            public void Undo() => engine.Restore(Key, Before);
            public bool Verified() => engine.Verify(Key, Target);
        }
    }

    // A persistent conflict with a game or another calibration service must
    // not turn into an unbounded write loop. Manual retry clears the pause.
    internal sealed class Guard
    {
        readonly Dictionary<string,Queue<DateTime>> attempts = new Dictionary<string,Queue<DateTime>>();
        readonly Dictionary<string,Snapshot> first = new Dictionary<string,Snapshot>();
        readonly Dictionary<string,DateTime> since = new Dictionary<string,DateTime>();
        readonly HashSet<string> suspended = new HashSet<string>();
        public bool Paused(string key) => suspended.Contains(key) || attempts.ContainsKey(key) && attempts[key].Count >= 2;
        public void Pause(string key) { if (key != null) suspended.Add(key); }

        public bool ConfirmMismatch(string key, Snapshot current, DateTime now)
        {
            Snapshot candidate;
            if (first.TryGetValue(key, out candidate))
            {
                var seconds = (now - since[key]).TotalSeconds;
                if (seconds >= 0 && seconds < 8 && Engine.Same(current,candidate))
                    return seconds >= 1;
            }
            first[key] = current;
            since[key] = now;
            return false;
        }

        public void Matched(string key) { first.Remove(key); since.Remove(key); }
        public void Record(string key, DateTime now)
        {
            Matched(key);
            if (!attempts.ContainsKey(key)) attempts[key] = new Queue<DateTime>();
            var q = attempts[key];
            while (q.Count > 0 && (now - q.Peek()).TotalSeconds > 90) q.Dequeue();
            q.Enqueue(now);
        }
        public void Reset(string key = null)
        {
            if (key == null) { attempts.Clear(); first.Clear(); since.Clear(); suspended.Clear(); }
            else { attempts.Remove(key); Matched(key); suspended.Remove(key); }
        }
    }
}
