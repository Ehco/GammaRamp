using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace GammaRamp
{
    internal sealed class Display
    {
        public string Device, Model, Adapter, Key, Identity, PathKey, Block, Size, Vendor;
        public bool Primary;
        public override string ToString() => Device.Replace(@"\\.\DISPLAY", "") + "   " + Model + (Primary ? "   ·   Main" : "");
        public bool IsSafe => string.IsNullOrEmpty(Block) && !string.IsNullOrEmpty(Key);
    }

    // A GDI source name is valid only for the current topology. Match the physical
    // target using EDID, and resolve that name again before every transaction.
    internal static class Displays
    {
        const uint ActivePaths = 2;
        [StructLayout(LayoutKind.Sequential)]
        struct Luid { public uint Low; public int High; }

        [StructLayout(LayoutKind.Sequential)]
        struct PathInfo
        {
            public Luid SourceAdapter;
            public uint SourceId, SourceMode, SourceFlags;
            public Luid TargetAdapter;
            public uint TargetId, TargetMode, Output, Rotation, Scaling, RefreshN, RefreshD;
            public uint Scan, Available, Status, Flags;
        }

        [StructLayout(LayoutKind.Sequential, Size = 64)]
        struct ModeInfo { public uint Type; }

        [StructLayout(LayoutKind.Sequential)]
        struct Header
        {
            public uint Type, Size;
            public Luid Adapter;
            public uint Id;
            public Header(uint type, Type record, Luid adapter, uint id)
            {
                Type = type;
                Size = (uint)Marshal.SizeOf(record);
                Adapter = adapter;
                Id = id;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Source
        {
            public Header Head;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Target
        {
            public Header Head;
            public uint Flags, Output;
            public ushort Manufacturer, Product;
            public uint Connector;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Path;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Advanced
        {
            public Header Head;
            public uint Value, Encoding, Bits;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct AdapterInfo
        {
            public int Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Label;
            public int Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
        }

        [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
        [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint nPaths,
            [Out] PathInfo[] paths, ref uint nModes, [Out] ModeInfo[] modes, IntPtr topology);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref Source data);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref Target data);
        [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref Advanced data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool EnumDisplayDevices(string device, uint index, ref AdapterInfo info, uint flags);

        internal static bool LayoutValid() =>
            Marshal.SizeOf(typeof(PathInfo)) == 72 && Marshal.SizeOf(typeof(Target)) == 420
            && Marshal.SizeOf(typeof(Source)) == 84 && Marshal.SizeOf(typeof(Advanced)) == 32;

        static string Hash(string s)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s.ToUpperInvariant())), 0, 16).Replace("-", "");
        }

        static string HardwareKey(string path)
        {
            var parts = path.Split('#');
            if (parts.Length < 3 || !parts[0].EndsWith("DISPLAY", StringComparison.OrdinalIgnoreCase)) return null;
            try
            {
                var subkey = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Enum\DISPLAY\" +
                    parts[1] + "\\" + parts[2] + @"\Device Parameters";
                var edid = Registry.GetValue(subkey, "EDID", null) as byte[];
                if (edid == null || edid.Length < 128) return null;
                // The base block includes model, serial number and manufacture date.
                // Hash it locally. The settings file never needs a raw monitor serial.
                return Hash("edid/" + BitConverter.ToString(edid, 0, 128));
            }
            catch (Exception) { return null; } // fall back to the OS target path
        }

        internal static void Identify(IEnumerable<Display> displays)
        {
            foreach (var group in displays.GroupBy(d => d.Identity ?? d.PathKey))
            {
                bool collision = group.Count() > 1;
                foreach (var d in group)
                    d.Key = collision ? d.PathKey : d.Identity ?? d.PathKey;
            }
            foreach (var same in displays.GroupBy(d => d.Key).Where(g => g.Key == null || g.Count() > 1))
                foreach (var d in same) d.Block = "Windows cannot uniquely identify this display.";
        }

        public static List<Display> List()
        {
            if (!LayoutValid()) throw new InvalidOperationException("Unsupported display structure layout.");
            var result = new List<Display>();
            PathInfo[] paths = null;
            uint count = 0;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                uint modes;
                if (GetDisplayConfigBufferSizes(ActivePaths, out count, out modes) != 0) return result;
                paths = new PathInfo[count];
                int err = QueryDisplayConfig(ActivePaths, ref count, paths, ref modes, new ModeInfo[modes], IntPtr.Zero);
                if (err == 0) break;
                if (err != 122 || attempt == 3) return result;
            }
            var screens = Forms.Screen.AllScreens;
            var info = new AdapterInfo { Size = Marshal.SizeOf(typeof(AdapterInfo)) };
            for (uint i = 0; EnumDisplayDevices(null, i, ref info, 0); i++)
            {
                if ((info.Flags & 1) == 0 || (info.Flags & 8) != 0) continue;
                var screen = screens.FirstOrDefault(s => s.DeviceName == info.Name);
                var d = new Display {
                    Device = info.Name, Primary = (info.Flags & 4) != 0, Model = "Monitor",
                    Adapter = info.Label,
                    Vendor = info.Id.IndexOf("VEN_10DE", StringComparison.OrdinalIgnoreCase) >= 0 ? "NVIDIA" :
                             info.Id.IndexOf("VEN_1002", StringComparison.OrdinalIgnoreCase) >= 0 ? "AMD" : "Windows",
                    Size = screen == null ? "" : screen.Bounds.Width + " × " + screen.Bounds.Height
                };
                int matched = 0;
                for (int j = 0; j < count; j++)
                {
                    var p = paths[j];
                    var src = new Source { Head = new Header(1, typeof(Source), p.SourceAdapter, p.SourceId) };
                    if (DisplayConfigGetDeviceInfo(ref src) != 0 || src.Name != d.Device) continue;
                    matched++;
                    var target = new Target { Head = new Header(2, typeof(Target), p.TargetAdapter, p.TargetId) };
                    if (DisplayConfigGetDeviceInfo(ref target) == 0 && !string.IsNullOrWhiteSpace(target.Path))
                    {
                        if (!string.IsNullOrWhiteSpace(target.Name)) d.Model = target.Name;
                        d.PathKey = Hash("path/" + target.Path);
                        d.Identity = HardwareKey(target.Path);
                    }
                    var ac = new Advanced { Head = new Header(9, typeof(Advanced), p.TargetAdapter, p.TargetId) };
                    if (DisplayConfigGetDeviceInfo(ref ac) != 0) d.Block = "Can't verify SDR mode. Try refreshing the display.";
                    else if ((ac.Value & 2) != 0) d.Block = "HDR or Advanced Color is on. Switch to SDR to apply a profile.";
                }
                if (matched > 1) d.Block = "Mirrored displays share a color ramp. Use Extend to adjust them separately.";
                result.Add(d);
            }
            Identify(result);
            return result.OrderByDescending(x => x.Primary).ThenBy(x => x.Device).ToList();
        }
    }

    internal static class Gdi
    {
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr CreateDC(string driver, string device, string output, IntPtr mode);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern bool GetDeviceGammaRamp(IntPtr hdc, [Out] ushort[] ramp);
        [DllImport("gdi32.dll")] static extern bool SetDeviceGammaRamp(IntPtr hdc, [In] ushort[] ramp);

        public static ushort[] Read(string name)
        {
            var dc = CreateDC("DISPLAY", name, null, IntPtr.Zero);
            if (dc == IntPtr.Zero) return null;
            try
            {
                var ramp = new ushort[768];
                return GetDeviceGammaRamp(dc, ramp) ? ramp : null;
            }
            finally { DeleteDC(dc); }
        }

        public static bool Write(string name, ushort[] ramp)
        {
            if (ramp == null || ramp.Length != 768) return false;
            var dc = CreateDC("DISPLAY", name, null, IntPtr.Zero);
            if (dc == IntPtr.Zero) return false;
            try { return SetDeviceGammaRamp(dc, ramp); }
            finally { DeleteDC(dc); }
        }
    }
}
