using System;
using System.Collections.Generic;

namespace GammaRamp
{
    // One step per gesture. A step contains the exact pre-edit desktop state,
    // including calibration data that no combination of three sliders can infer.
    internal sealed class LiveEdits
    {
        internal sealed class Step
        {
            public string Key;
            public int Gesture;
            public Named From, To;
            public Assignment Previous;
            public Snapshot Before;
            public Engine.Change LastWrite;
            public bool Dirty, FromRedo;
            public bool Caution => NeedsConfirmation(To.Values);
        }

        sealed class Timeline
        {
            public readonly List<Step> Past = new List<Step>();
            public readonly List<Step> Future = new List<Step>();
        }

        readonly Dictionary<string,Timeline> timelines = new Dictionary<string,Timeline>();
        readonly Engine engine;
        readonly Settings settings;
        readonly Action<Settings> save;
        public Step Pending { get; private set; }
        public bool Busy => Pending != null;

        public LiveEdits(Engine engine, Settings settings, Action<Settings> save)
        {
            this.engine = engine;
            this.settings = settings;
            this.save = save;
        }

        Timeline History(string key)
        {
            Timeline chart;
            if (!timelines.TryGetValue(key, out chart)) timelines[key] = chart = new Timeline();
            return chart;
        }

        public bool CanUndo(string key) => key != null && (Pending?.Key == key || History(key).Past.Count != 0);
        public bool CanRedo(string key) => !Busy && key != null && History(key).Future.Count != 0;

        // Ordinary changes stick immediately. Keep an escape period for large
        // adjustments, even if the curve passes the hard readability checks.
        public static bool NeedsConfirmation(Tune t)
        {
            foreach (var c in t.RGB)
                if (c.Gamma >= 170 || c.Gamma < 70 || c.Brightness < 26 || c.Brightness > 74 ||
                    c.Contrast < 16 || c.Contrast > 84) return true;
            var lut = t.Ramp();
            for (int k = 0; k < 3; k++)
                if (lut[k*256+128] > 50000 || lut[k*256+128] < 12000) return true;
            return false;
        }

        public void Queue(string key, int gesture, Named from, Named to)
        {
            if (key == null) throw new InvalidOperationException("Select a connected display first.");
            if (Pending != null && Pending.Key != key) throw new InvalidOperationException("Finish the other display first.");
            if (Pending == null)
            {
                Assignment prior;
                settings.Active.TryGetValue(key, out prior);
                Pending = new Step { Key = key, Gesture = gesture, From = from, Previous = prior };
            }
            if (Pending.Gesture != gesture) Pending.FromRedo = false;
            Pending.Gesture = gesture;
            Pending.To = to;
            Pending.Dirty = true;
        }

        // Multiple UI events between timer ticks collapse into this one write.
        // The UI thread serializes all calls, so Undo cannot race a queued write.
        public void Flush()
        {
            var step = Pending;
            if (step == null || !step.Dirty) return;
            var change = engine.Apply(step.Key, step.To.Values);
            if (step.Before == null) step.Before = change.Before;
            step.LastWrite = change;
            step.Dirty = false;
        }

        static void Push(List<Step> list, Step step)
        {
            list.Add(step);
            if (list.Count > 64) list.RemoveAt(0);
        }

        void Persist(string key, Assignment next)
        {
            Assignment previous;
            settings.Active.TryGetValue(key, out previous);
            if (next != null) settings.Active[key] = next;
            else settings.Active.Remove(key);
            try { save(settings); }
            catch
            {
                if (previous == null) settings.Active.Remove(key);
                else settings.Active[key] = previous;
                throw;
            }
        }

        public void Confirm(bool explicitKeep)
        {
            if (!Busy) return;
            var step = Pending;
            if (step.Caution && !explicitKeep) throw new InvalidOperationException("Keep or revert this stronger adjustment first.");
            Flush();
            if (!step.LastWrite.Verified())
                throw new InvalidOperationException("The driver changed the values before they could be saved.");
            var history = History(step.Key);
            if (step.From.Values.Same(step.To.Values) && Engine.Same(step.Before, step.LastWrite.Target) &&
                step.From.Name == step.To.Name && !step.FromRedo)
            {
                Pending = null;
                return;
            }
            var baseline = step.Previous?.Original;
            if (baseline == null || baseline.Vendor != step.Before.Vendor) baseline = step.Before;
            Persist(step.Key, new Assignment { Original = baseline, Profile = step.To });
            if (step.FromRedo && history.Future.Count > 0) history.Future.RemoveAt(history.Future.Count-1);
            else history.Future.Clear();
            Push(history.Past, step);
            Pending = null;
        }

        public Step Cancel(bool allowRedo)
        {
            var step = Pending;
            if (step == null) return null;
            Pending = null;
            if (step.Before != null) engine.Restore(step.Key, step.Before);
            if (allowRedo && !step.FromRedo && Tune.Readable(step.To.Values.Ramp()))
            {
                var future = History(step.Key).Future;
                future.Clear();
                Push(future,step);
            }
            return step;
        }

        public Step Undo(string key, Action<string> onSaveFailure = null)
        {
            if (!CanUndo(key)) return null;
            if (Busy) return Cancel(true);
            var history = History(key);
            var step = history.Past[history.Past.Count-1];
            engine.Restore(key, step.Before);
            // If writing settings fails, leave the screen at the restored
            // values. The controller pauses any automatic retries for this key.
            try { Persist(key, step.Previous); }
            catch { onSaveFailure?.Invoke(key); throw; }
            history.Past.RemoveAt(history.Past.Count-1);
            Push(history.Future,step);
            return step;
        }

        public bool Redo(string key)
        {
            if (!CanRedo(key)) return false;
            var history = History(key);
            var step = history.Future[history.Future.Count-1];
            Queue(key, -1, step.From, step.To);
            Pending.FromRedo = true;
            return true;
        }

        public void Forget(string key) { if (key != null) timelines.Remove(key); }
    }
}
