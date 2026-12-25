using System;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace GammaRamp
{
    // A color control is available only when the driver can read the live
    // value, reports a usable range and offers the corresponding setter.
    internal sealed class ControlRange
    {
        public int Value, Low, High, Neutral, Step;
        public Func<int, bool> Write;

        public ControlRange(int value, int min, int max, int neutral, int step, Func<int,bool> write)
        {
            Value = value; Low = min; High = max; Neutral = neutral; Step = Math.Max(1, step); Write = write;
        }

        public int Scale(int percent)
        {
            double raw = Neutral + (percent - 50) / 50.0 * (percent >= 50 ? High - Neutral : Neutral - Low);
            return Constrain(raw);
        }

        public int Percent()
        {
            if (Value == Neutral) return 50;
            return 50 + (int)Math.Round(50.0 * (Value - Neutral) / (Value > Neutral ? High - Neutral : Neutral - Low));
        }

        public int Constrain(double value) =>
            Math.Max(Low, Math.Min(High, Low + (int)Math.Round((value - Low) / Step) * Step));

        public int Angle(int degrees)
        {
            // NVIDIA uses 0..359, AMD normally uses -30..30.
            if (Low == 0 && High >= 359) return Constrain((degrees + 360) % 360);
            return Constrain(degrees);
        }

        public int SignedAngle => Value > 179 ? Value - 360 : Value;
        public int AngleMin => Low == 0 && High >= 359 ? -180 : Math.Max(-180, Low);
        public int AngleMax => Math.Min(179, High);
    }

    internal sealed class Controls
    {
        public ControlRange Saturation, Hue;
        public string Info;

        // A driver restart can invalidate the session without changing the
        // display list. Reopen it on the next read after a failed transaction.
        public static void Release(string vendor)
        {
            if (vendor == "NVIDIA") Nvidia.Close();
            if (vendor == "AMD") Amd.Close();
        }

        public static Controls Read(Display d)
        {
            try
            {
                if (d.Vendor == "NVIDIA") return Nvidia.Open(d.Device);
                if (d.Vendor == "AMD") return Amd.Open(d.Device);
            }
            catch (Exception ex) { return new Controls { Info = d.Vendor + " · " + ex.GetType().Name }; }
            return new Controls { Info = "Windows SDR" };
        }
    }

    // NVAPI display handles are reacquired on every query. These four private
    // DVC/HUE functions are optional and may disappear between driver versions.
    internal static class Nvidia
    {
        [DllImport("nvapi64.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        static extern IntPtr nvapi_QueryInterface(uint id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Initialize();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        delegate int Lookup([MarshalAs(UnmanagedType.LPStr)] string name, out IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int DvcCall(IntPtr handle, uint outputId, ref Dvc data);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int HueGet(IntPtr handle, uint outputId, ref Hue data);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int HueSet(IntPtr handle, uint outputId, int value);

        [StructLayout(LayoutKind.Sequential)]
        struct Dvc { public int Version, Current, Min, Max, Default; }
        [StructLayout(LayoutKind.Sequential)]
        struct Hue { public int Version, Current, Default; }

        static T Function<T>(uint id) where T : class
        {
            var p = nvapi_QueryInterface(id);
            return p == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        static bool ready;
        public static Controls Open(string name)
        {
            var result = new Controls { Info = "NVAPI unavailable" };
            if (!ready)
            {
                if (Function<Initialize>(0x0150E828)?.Invoke() != 0) return result;
                ready = true;
            }
            var lookup = Function<Lookup>(0x35C29134);
            IntPtr handle;
            if (lookup == null || lookup(name, out handle) != 0 || handle == IntPtr.Zero) return result;
            result.Info = "NVAPI";
            var readDvc = Function<DvcCall>(0x0E45002D);
            var writeDvc = Function<DvcCall>(0x4A82C2B1);
            var dvc = new Dvc { Version = 0x10014 };
            if (readDvc != null && writeDvc != null && readDvc(handle, 0, ref dvc) == 0 &&
                dvc.Min < dvc.Default && dvc.Default < dvc.Max && dvc.Current >= dvc.Min && dvc.Current <= dvc.Max)
            {
                result.Saturation = new ControlRange(dvc.Current, dvc.Min, dvc.Max, dvc.Default, 1, value =>
                {
                    var data = new Dvc { Version = 0x10014, Current = value };
                    return writeDvc(handle, 0, ref data) == 0;
                });
            }
            var readHue = Function<HueGet>(0x95B64341);
            var writeHue = Function<HueSet>(0xF5A0F22C);
            var hue = new Hue { Version = 0x1000C };
            if (readHue != null && writeHue != null && readHue(handle, 0, ref hue) == 0 &&
                hue.Current >= 0 && hue.Current <= 360)
                result.Hue = new ControlRange(hue.Current % 360, 0, 359, hue.Default, 1,
                    v => writeHue(handle, 0, v) == 0);
            return result;
        }

        public static void Close()
        {
            if (ready) Function<Initialize>(0xD22BDD7E)?.Invoke();
            ready = false;
        }
    }

    internal static class Amd
    {
        // Windows x64 layouts from the AMD Display Library (ADL2). Only fields
        // needed to map a GDI source to a single connected display are read.
        const string Dll = "atiadlxx.dll";
        const int AdapterBytes = 1572, DisplayBytes = 552, Saturation = 4, Hue = 8;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Alloc(int bytes);
        static readonly Alloc Allocate = Marshal.AllocHGlobal;

        [DllImport(Dll)] static extern int ADL2_Main_Control_Create(Alloc alloc, int connected, out IntPtr context);
        [DllImport(Dll)] static extern int ADL2_Main_Control_Destroy(IntPtr ctx);
        [DllImport(Dll)] static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr ctx, out int count);
        [DllImport(Dll)] static extern int ADL2_Adapter_AdapterInfo_Get(IntPtr ctx, IntPtr records, int bytes);
        [DllImport(Dll)] static extern int ADL2_Display_DisplayInfo_Get(IntPtr ctx, int adapter, out int count,
            out IntPtr records, int force);
        [DllImport(Dll)] static extern int ADL2_Display_ColorCaps_Get(IntPtr ctx, int adapter, int display,
            out int caps, out int current);
        [DllImport(Dll)] static extern int ADL2_Display_Color_Get(IntPtr ctx, int adapter, int display, int type,
            out int current, out int normal, out int min, out int max, out int step);
        [DllImport(Dll)] static extern int ADL2_Display_Color_Set(IntPtr ctx, int adapter, int display, int type, int value);
        static IntPtr context;

        static int Adapter(string name)
        {
            int count;
            if (ADL2_Adapter_NumberOfAdapters_Get(context, out count) != 0 || count <= 0 || count > 256) return -1;
            var records = Marshal.AllocHGlobal(count * AdapterBytes);
            try
            {
                for (int i = 0; i < count; ++i) Marshal.WriteInt32(records, i * AdapterBytes, AdapterBytes);
                if (ADL2_Adapter_AdapterInfo_Get(context, records, count * AdapterBytes) != 0) return -1;
                for (int i = 0; i < count; ++i)
                {
                    var entry = IntPtr.Add(records, i * AdapterBytes);
                    string gdi = Marshal.PtrToStringAnsi(IntPtr.Add(entry, 536), 256).Split('\0')[0];
                    if (string.Equals(gdi, name, StringComparison.OrdinalIgnoreCase) && Marshal.ReadInt32(entry, 792) != 0)
                        return Marshal.ReadInt32(entry, 4);
                }
                return -1;
            }
            finally { Marshal.FreeHGlobal(records); }
        }

        static int DisplayIndex(int adapter)
        {
            IntPtr records = IntPtr.Zero;
            int count, found = -1;
            try
            {
                if (ADL2_Display_DisplayInfo_Get(context, adapter, out count, out records, 0) != 0 ||
                    records == IntPtr.Zero || count > 256) return -1;
                for (int i = 0; i < count; i++)
                {
                    var entry = IntPtr.Add(records, i * DisplayBytes);
                    int flags = Marshal.ReadInt32(entry, 548);
                    if ((flags & 3) != 3 || Marshal.ReadInt32(entry, 8) != adapter) continue;
                    if (found != -1) return -1;
                    found = Marshal.ReadInt32(entry);
                }
                return found;
            }
            finally { if (records != IntPtr.Zero) Marshal.FreeHGlobal(records); }
        }

        static ControlRange Range(int adapter, int display, int type)
        {
            int current, normal, min, max, step;
            if (ADL2_Display_Color_Get(context, adapter, display, type, out current, out normal, out min,
                out max, out step) != 0 || min >= max || current < min || current > max ||
                normal < min || normal > max) return null;
            return new ControlRange(current, min, max, normal, step,
                value => ADL2_Display_Color_Set(context, adapter, display, type, value) == 0);
        }

        public static Controls Open(string device)
        {
            var result = new Controls { Info = "AMD ADL unavailable" };
            if (context == IntPtr.Zero)
            {
                IntPtr created;
                if (ADL2_Main_Control_Create(Allocate, 1, out created) != 0 || created == IntPtr.Zero) return result;
                context = created;
            }
            int adapter = Adapter(device);
            if (adapter < 0) return result;
            int display = DisplayIndex(adapter);
            if (display < 0) return result;
            int caps, current;
            if (ADL2_Display_ColorCaps_Get(context, adapter, display, out caps, out current) != 0) return result;
            result.Info = "AMD ADL";
            if ((caps & Saturation) != 0) result.Saturation = Range(adapter, display, Saturation);
            if ((caps & Hue) != 0) result.Hue = Range(adapter, display, Hue);
            return result;
        }

        public static void Close()
        {
            if (context != IntPtr.Zero) ADL2_Main_Control_Destroy(context);
            context = IntPtr.Zero;
        }
    }
}
