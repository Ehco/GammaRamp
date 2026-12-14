using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace GammaRamp
{
    [DataContract]
    internal sealed class Channel
    {
        [DataMember(IsRequired = true)] public int Brightness = 50;
        [DataMember(IsRequired = true)] public int Contrast = 50;
        [DataMember(IsRequired = true)] public int Gamma = 100; // hundredths
        public Channel Copy() => (Channel)MemberwiseClone();
        internal bool Valid => Brightness >= 0 && Brightness <= 100 && Contrast >= 0 &&
            Contrast <= 100 && Gamma >= 50 && Gamma <= 400;
    }

    [DataContract]
    internal sealed class Tune
    {
        [DataMember(IsRequired = true)] public Channel[] RGB = { new Channel(), new Channel(), new Channel() };
        [DataMember(IsRequired = true)] public int Vibrance = 50;
        [DataMember(IsRequired = true)] public int Hue;

        public Tune Copy() => new Tune { RGB = RGB.Select(c => c.Copy()).ToArray(), Vibrance = Vibrance, Hue = Hue };

        public void Validate()
        {
            if (RGB == null || RGB.Length != 3 || RGB.Any(c => c == null || !c.Valid) ||
                Vibrance < 0 || Vibrance > 100 || Hue < -180 || Hue > 179)
                throw new InvalidDataException("A color value is missing or outside the supported range.");
        }

        public bool Same(Tune other)
        {
            return other != null && Vibrance == other.Vibrance && Hue == other.Hue &&
                RGB.Zip(other.RGB, (a,b) => a.Gamma == b.Gamma && a.Brightness == b.Brightness &&
                    a.Contrast == b.Contrast).All(x => x);
        }

        // Keep both endpoints fixed when adjusting gamma alone. Apply a
        // contrast slope about middle gray, then an additive brightness offset.
        // The chroma controls NEVER enter this per-channel calculation.
        public ushort[] Ramp()
        {
            Validate();
            var ramp = new ushort[768];
            for (int k = 0; k < 3; k++)
            {
                var c = RGB[k];
                double power = 100.0 / c.Gamma;
                double slope = Math.Pow(2, (c.Contrast - 50) / 32.0);
                double lift = (c.Brightness - 50) / 100.0;
                for (int i = 0; i < 256; i++)
                {
                    double x = Math.Pow(i / 255.0, power);
                    double y = (x - 0.5) * slope + 0.5 + lift;
                    ramp[k * 256 + i] = (ushort)Math.Round(Math.Min(1, Math.Max(0, y)) * 65535);
                }
            }
            return ramp;
        }

        public static bool Readable(ushort[] ramp)
        {
            if (ramp == null || ramp.Length != 768) return false;
            for (int start = 0; start < 768; start += 256)
            {
                if (ramp[start + 255] - ramp[start] < 12288) return false;
                int clipped = 0;
                for (int i = start; i < start + 256; i++)
                {
                    if (i > start && ramp[i] < ramp[i - 1]) return false;
                    if (ramp[i] < 256 || ramp[i] > 65279) clipped++;
                }
                if (clipped > 198) return false;
            }
            return true;
        }

        public static bool Matches(ushort[] actual, ushort[] requested)
        {
            // Accept a consistently quantized ramp, not a blanket absolute
            // tolerance. A 1.01 gamma adjustment is smaller than one byte.
            if (actual == null || requested == null || actual.Length != 768 || requested.Length != 768) return false;
            bool full = true, rounded = true, upper = true, expanded = true;
            for (int i = 0; i < 768; i++)
            {
                int a = actual[i], b = requested[i];
                full &= Math.Abs(a - b) <= 1;
                rounded &= a == (b + 128) / 257 * 257;
                upper &= a == (b & 0xff00);
                expanded &= a == (b >> 8) * 257;
                if (!full && !rounded && !upper && !expanded) return false;
            }
            return full || rounded || upper || expanded;
        }
    }

    [DataContract]
    internal sealed class Named
    {
        [DataMember(IsRequired = true)] public string Name;
        [DataMember(IsRequired = true)] public Tune Values;
        public override string ToString() => Name;
        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Name) || Name.Length > 60 || Name.Any(char.IsControl) || Values == null)
                throw new InvalidDataException("Give each profile a name between 1 and 60 characters.");
            Values.Validate();
        }
    }

    [DataContract]
    internal sealed class Snapshot
    {
        [DataMember(IsRequired = true)] public ushort[] Ramp;
        [DataMember] public int? Saturation;
        [DataMember] public int? Hue;
        [DataMember] public string Vendor;
    }

    [DataContract]
    internal sealed class Assignment
    {
        [DataMember(IsRequired = true)] public Snapshot Original;
        [DataMember(IsRequired = true)] public Named Profile;
    }

    [DataContract]
    internal sealed class Settings
    {
        [DataMember(IsRequired = true, Order = 0)] public int Schema = 2;
        [DataMember(IsRequired = true)] public List<Named> Profiles = new List<Named>();
        [DataMember(IsRequired = true)] public Dictionary<string, Assignment> Active = new Dictionary<string, Assignment>();
        [DataMember(IsRequired = true)] public bool Guard = true;
        [DataMember] public bool ToTray = true;

        public void Validate()
        {
            if (Schema != 2) throw new NotSupportedException("This file uses a different GammaRamp version. It was left intact.");
            if (Active == null || Profiles == null || Active.Count > 128 || Profiles.Count > 512)
                throw new InvalidDataException("Invalid profile library.");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var profile in Profiles)
            {
                if (profile == null || !names.Add(profile.Name)) throw new InvalidDataException("Missing or duplicate profile.");
                profile.Validate();
            }
            foreach (var item in Active)
            {
                var a = item.Value;
                if (string.IsNullOrEmpty(item.Key) || a?.Profile == null || a.Original == null ||
                    !Tune.Readable(a.Original.Ramp)) throw new InvalidDataException("Invalid saved display state.");
                a.Profile.Validate();
                if (!Tune.Readable(a.Profile.Values.Ramp())) throw new InvalidDataException("Unsafe saved display curve.");
            }
        }
    }

    internal sealed class Store
    {
        public readonly string FileName;
        public string Warning;
        public bool ReadOnly;
        public Store(string folder) { FileName = Path.Combine(folder, "settings.json"); }

        static DataContractJsonSerializer Codec(Type type) => new DataContractJsonSerializer(type,
            new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true, MaxItemsInObjectGraph = 150000 });

        public static T Decode<T>(string text)
        {
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(text)))
                return (T)Codec(typeof(T)).ReadObject(ms);
        }

        public static string Encode<T>(T data)
        {
            using (var ms = new MemoryStream())
            {
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, false, true, "  "))
                    Codec(typeof(T)).WriteObject(writer, data);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        static string Read(string path)
        {
            if (new FileInfo(path).Length > 4 * 1024 * 1024) throw new InvalidDataException("Profile file exceeds 4 MB.");
            return File.ReadAllText(path, Encoding.UTF8);
        }

        public Settings Load()
        {
            if (!File.Exists(FileName) && !File.Exists(FileName + ".bak")) return new Settings();
            try
            {
                var settings = Decode<Settings>(Read(FileName));
                settings.Validate();
                return settings;
            }
            catch (NotSupportedException) { throw; }
            catch (Exception)
            {
                // Never overwrite the last good backup with a corrupt primary.
                try
                {
                    var backup = Decode<Settings>(Read(FileName + ".bak"));
                    backup.Validate();
                    Warning = "Recovered the previous settings backup. Check your profiles before applying.";
                    return backup;
                }
                catch (Exception)
                {
                    ReadOnly = true;
                    Warning = "Could not read settings or backup. Files left intact. Export edits before closing.";
                    return new Settings();
                }
            }
        }

        public void Save(Settings data)
        {
            if (ReadOnly) throw new IOException("Settings are read-only until the damaged files are recovered.");
            data.Validate();
            Directory.CreateDirectory(Path.GetDirectoryName(FileName));
            string tmp = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var bytes = Encoding.UTF8.GetBytes(Encode(data));
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }
                if (File.Exists(FileName))
                    File.Replace(tmp, FileName, Warning == null ? FileName + ".bak" :
                        FileName + ".damaged-" + DateTime.UtcNow.Ticks);
                else File.Move(tmp, FileName);
                Warning = null;
            }
            finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        // A portable export contains only a name and slider values. It never
        // includes device identifiers, startup choices or raw driver state.
        public static void Export(string path, Named profile)
        {
            profile.Validate();
            File.WriteAllText(path, Encode(profile), new UTF8Encoding(false));
        }

        public static List<Named> Import(string path)
        {
            string json = Read(path);
            try
            {
                var profile = Decode<Named>(json);
                profile.Validate();
                return new List<Named> { profile };
            }
            catch (SerializationException) { }
            var old = Decode<Legacy>(json);
            if (old.version != 1 || old.displays == null || old.displays.Count == 0 || old.displays.Count > 32)
                throw new InvalidDataException("Choose an exported profile or a GammaRamp v1 scheme.");
            return old.displays.Select(d => new Named {
                Name = "Legacy display " + d.Key,
                Values = new Tune { RGB = new[] { LegacyChannel(d.Value?.r), LegacyChannel(d.Value?.g), LegacyChannel(d.Value?.b) } }
            }).ToList();
        }

        [DataContract] sealed class Legacy
        {
            [DataMember(IsRequired = true)] public int version = 0;
            [DataMember(IsRequired = true)] public Dictionary<string, LegacyRGB> displays = null;
        }
        [DataContract] sealed class LegacyRGB
        {
            [DataMember] public int[] r = null, g = null, b = null;
        }

        // v1 stored a signed slope control, signed offset and piecewise
        // gamma slider. Translate to the closest new sliders for manual review.
        static Channel LegacyChannel(int[] v)
        {
            if (v == null || v.Length != 3 || v[0] < -125 || v[0] > 125 ||
                v[1] < -125 || v[1] > 125 || v[2] < 0 || v[2] > 100)
                throw new InvalidDataException("Invalid legacy channel.");
            double slope = v[0] < 0 ? (128 + v[0]) / 128.0 : 127.0 / (127 - Math.Min(99, v[0]));
            return new Channel {
                Contrast = Math.Max(0, Math.Min(100, 50 + (int)Math.Round(32 * Math.Log(slope, 2)))),
                Brightness = 50 + (int)Math.Round(v[1] / 2.55),
                Gamma = v[2] < 50 ? 50 + v[2] : Math.Min(400, 100 + (v[2] - 50) * 10)
            };
        }
    }
}
