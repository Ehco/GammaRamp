using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Controls;

namespace GammaRamp
{
    internal static class Preview
    {
        const int W = 720, H = 260;
        static readonly int[] landscape = Landscape();
        static readonly int[] colors = { 0xFF5964, 0xFFAF42, 0xFFEA59, 0x57D683, 0x37DADD, 0x4488FF, 0xA463FF, 0xFF538F, 0xFF5964 };
        static readonly int[] spectrum = Strip(true), grays = Strip(false);

        static int Clip(double c) => c < 0 ? 0 : c > 255 ? 255 : (int)(c + 0.5);
        static int Pack(double r, double g, double b) => (Clip(r) << 16) | (Clip(g) << 8) | Clip(b);
        static int Mix(int a, int b, double t)
        {
            t = Math.Min(1, Math.Max(0, t));
            return Pack((a >> 16) * (1-t) + (b >> 16) * t, ((a >> 8) & 255) * (1-t) + ((b >> 8) & 255) * t,
                (a & 255) * (1-t) + (b & 255) * t);
        }

        static int[] Strip(bool rainbow)
        {
            var pixels = new int[W];
            for (int i = 0; i < W; i++)
            {
                double t = 8.0 * i / W;
                int k = (int)t;
                pixels[i] = rainbow ? Mix(colors[k], colors[k+1], t-k) : (int)(i * 16.0 / W) * 17 * 0x010101;
            }
            return pixels;
        }

        // An original fixed test scene. Light gradients, near-black silhouettes,
        // fine highlights and chromatic shadows stay consistent across launches.
        static int[] Landscape()
        {
            var pixels = new int[W * H];
            var rng = new Random(321);
            const double sunX = 443, sunY = 126, horizon = 175;
            for (int y = 0; y < H; y++)
            {
                double gleam = rng.NextDouble();
                double ripple = rng.NextDouble() * 28 - 14;
                for (int x = 0; x < W; x++)
                {
                    double dx = x - sunX, dy = y - sunY;
                    double radius = Math.Sqrt(dx * dx + dy * dy);
                    double grain = (rng.NextDouble() - .5) * 4;
                    double sky = y / horizon + (x - sunX) * .00016 + .018 * Math.Sin(x * .018);
                    int ink = sky < .51 ? Mix(0x182A66, 0xB368AD, sky / .51) :
                        Mix(0xB368AD, 0xFF956C, (sky - .51) / .38);
                    ink = Mix(ink, 0xFFBC63, Math.Exp(-radius / 158.0) * 1.09);
                    if (rng.NextDouble() > .9984 && y < 80) ink = Mix(ink, 0xFFE9DF, rng.NextDouble() * .8);
                    if (radius < 43) ink = Mix(0xFFFBE0, 0xFFD17B, (dy + 28) / 63);
                    double u = x + 2.8 * Math.Sin(x * .33) + 1.5 * Math.Sin(x * .73);
                    double ridge = 146 - 38 * Math.Cos(u * .012 - 1.2) - 11 * Math.Sin(u * .047) + 6 * Math.Sin(u * .105);
                    if (y > ridge) ink = Mix(0x804F8D,0xE9837E, y / 180.0);
                    double peaks = Math.Min(85 + Math.Abs(u - 177) * .395, 88 + Math.Abs(u - 659) * .45)
                        + 9 * Math.Cos(u * .065) + 2 * Math.Sin(u * .17);
                    if (y > peaks)
                    {
                        double side = (u < 420 ? 177 - u : u - 659) + (y - 90) * .31 + 8 * Math.Sin(y * .16);
                        ink = Mix(side > 0 ? 0x353277 : 0x995076, 0xDE7589, (y-peaks) / 185);
                        if (y < peaks + 18 && y < 111 + 8 * Math.Sin(u * .27+y*.1))
                            ink = Mix(ink, side > 0 ? 0xA294CA : 0xFFBD95, .71);
                    }
                    if (y > 177 - 75 * Math.Pow(Math.Abs((x-395)/400.0), 1.4) + 8 * Math.Sin(u * .047))
                        ink = Mix(0x132750, 0x675994, y / 252.0);
                    if (y > horizon)
                    {
                        double v = (y-horizon) / (H - horizon);
                        double dist = Math.Abs(dx + ripple * (1 + v) + Math.Sin(x * .037 + y * .4) * 16);
                        ink = Mix(0xCB7D96, 0x125078, Math.Sqrt(v));
                        ink = Mix(ink, 0xFF9862, Math.Exp(-dist / 113) * (.7 + .4 * gleam));
                        if (dist < (24 + v*30) * gleam + grain && (y%3 != 0))
                            ink = Mix(ink, 0xFFE298, Math.Max(.16, gleam - v*.21));
                        if (Math.Sin(x*.087 + ripple) > .59) ink = Mix(ink,0xFFDDCB,.09 * gleam);
                    }
                    double slope = Math.Min(0.234 * u + 130, .281 * (720-u) + 107) + Math.Sin(u*.039)*6;
                    if (y > slope && y < 206 + Math.Cos(x * .023) * 4)
                        ink = Mix(0x081836,0x105269,(y-slope)/120);
                    double near = 205 + .235 * u + 10*Math.Sin(u*.031);
                    if (y > near || y > 209 + (720-u) * .32 + 8 * Math.Cos(u * .069)) ink = 0x081626;
                    pixels[y * W + x] = Pack((ink>>16)+grain, ((ink>>8)&255)+grain, (ink&255)+grain);
                }
            }
            return pixels;
        }

        // The preview uses a luma-preserving chroma rotation. Actual saturation
        // and hue are implemented by the vendor, so this is an approximation.
        static BitmapSource Transform(int[] source, int height, ushort[] lut, Tune t)
        {
            double angle = t.Hue * Math.PI / 180;
            double cs = Math.Cos(angle) * t.Vibrance / 50.0, sn = Math.Sin(angle) * t.Vibrance / 50.0;
            var output = new int[source.Length];
            for (int i = 0; i < source.Length; i++)
            {
                int color = source[i];
                double r = lut[color >> 16] / 257.0, g = lut[256+((color>>8)&255)] / 257.0, b = lut[512+(color&255)] / 257.0;
                double luma = .2126*r + .7152*g + .0722*b;
                double u = (b-luma)/1.8556, v = (r-luma)/1.5748;
                double rr = luma + 1.5748*(v*cs-u*sn), bb = luma + 1.8556*(u*cs+v*sn);
                output[i] = Pack(rr, (luma-.2126*rr-.0722*bb)/.7152, bb);
            }
            var image = BitmapSource.Create(W, height, 96, 96, PixelFormats.Bgr32, null, output, 4*W);
            image.Freeze();
            return image;
        }

        static Pen PenFor(string color, double width)
        {
            return new Pen((SolidColorBrush)new BrushConverter().ConvertFromString(color), width);
        }

        static DrawingImage Graph(ushort[] lut, int focus)
        {
            var drawing = new DrawingGroup();
            using (var dc = drawing.Open())
            {
                var grid = PenFor("#292F38", 1);
                for (int i = 0; i <= 8; i++)
                {
                    dc.DrawLine(grid, new Point(i*45,0), new Point(i*45,120));
                    if (i%2==0) dc.DrawLine(grid, new Point(0,i*15), new Point(360,i*15));
                }
                var reference = PenFor("#727B88", 1);
                reference.DashStyle = DashStyles.Dash;
                dc.DrawLine(reference,new Point(0,120),new Point(360,0));
                bool common = true;
                for (int x = 0; x < 256; x++)
                    if (lut[x] != lut[x+256] || lut[x] != lut[x+512]) common = false;
                var inks = new[] { "#FF8287", "#69DDA6", "#72ADFF" };
                for (int k = 0; k < (common ? 1 : 3); k++)
                {
                    int c = common ? Math.Max(0,focus) : (k + focus + 4) % 3;
                    var path = new StreamGeometry();
                    using (var ctx = path.Open())
                    {
                        for (int i = 0; i < 256; i++)
                        {
                            var pt = new Point(i * 360.0/255, 120 - 120.0*lut[256*c+i]/65535);
                            if (i == 0) ctx.BeginFigure(pt, false, false);
                            else ctx.LineTo(pt, true, true);
                        }
                    }
                    dc.DrawGeometry(null, PenFor(common && focus < 0 ? "#72E6C1" : inks[c], focus == c || common ? 2.4 : 1.6), path);
                }
            }
            return new DrawingImage(drawing);
        }

        public static void Update(Window window, Tune tune, int focus, bool raw)
        {
            var lut = tune.Ramp();
            ((Image)window.FindName("Curve")).Source = Graph(lut, focus);
            var sample = raw ? new Tune() : tune;
            var colors = raw ? sample.Ramp() : lut;
            ((Image)window.FindName("Scene")).Source = Transform(landscape, H, colors, sample);
            ((Image)window.FindName("Spectrum")).Source = Transform(spectrum, 1, colors, sample);
            ((Image)window.FindName("Gray")).Source = Transform(grays, 1, colors, sample);
        }

        public static BitmapSource Logo(int size)
        {
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                dc.PushTransform(new ScaleTransform(size / 64.0, size / 64.0));
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(30,40,53)), null, new Rect(0,0,64,64),15,15);
                var inks = new[] { "#FF887B", "#FFD579", "#72E6C1", "#70AAFF" };
                for (int i = 0; i < 4; i++)
                {
                    var pen = PenFor(inks[i], 6.5);
                    pen.StartLineCap = pen.EndLineCap = PenLineCap.Round;
                    dc.DrawLine(pen, new Point(11 + i*11, 48),new Point(20+i*11, 36 - 8*i));
                }
            }
            var img = new RenderTargetBitmap(size,size,96,96,PixelFormats.Pbgra32);
            img.Render(v);
            img.Freeze();
            return img;
        }
    }
}
