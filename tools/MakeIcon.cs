using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

/// <summary>
/// PNG -> ICO. Writes the small sizes as 32-bit BMP entries (what Windows has
/// always understood) and 256x256 as an embedded PNG (how large icons are
/// stored since Vista).
/// </summary>
internal static class MakeIcon
{
    private static readonly int[] Sizes = { 16, 24, 32, 48, 64, 128, 256 };

    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("usage: MakeIcon <source.png> <out.ico>");
            return 2;
        }

        using (var source = new Bitmap(args[0]))
        {
            Console.WriteLine("source: " + source.Width + "x" + source.Height +
                              " " + source.PixelFormat);

            var payloads = new List<byte[]>();
            foreach (int size in Sizes)
            {
                using (Bitmap scaled = Resize(source, size))
                {
                    payloads.Add(size == 256 ? AsPng(scaled) : AsBmp(scaled));
                }
            }

            using (var output = new FileStream(args[1], FileMode.Create, FileAccess.Write))
            using (var writer = new BinaryWriter(output))
            {
                writer.Write((ushort)0);            // reserved
                writer.Write((ushort)1);            // type: icon
                writer.Write((ushort)Sizes.Length);

                int offset = 6 + 16 * Sizes.Length;
                for (int i = 0; i < Sizes.Length; i++)
                {
                    int size = Sizes[i];
                    writer.Write((byte)(size == 256 ? 0 : size));
                    writer.Write((byte)(size == 256 ? 0 : size));
                    writer.Write((byte)0);          // palette count
                    writer.Write((byte)0);          // reserved
                    writer.Write((ushort)1);        // planes
                    writer.Write((ushort)32);       // bits per pixel
                    writer.Write(payloads[i].Length);
                    writer.Write(offset);
                    offset += payloads[i].Length;
                }

                foreach (byte[] payload in payloads) writer.Write(payload);
            }
        }

        var info = new FileInfo(args[1]);
        Console.WriteLine("wrote " + args[1] + " (" + info.Length + " bytes, " +
                          Sizes.Length + " sizes)");
        return 0;
    }

    private static Bitmap Resize(Bitmap source, int size)
    {
        var scaled = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(scaled))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.Clear(Color.Transparent);
            g.DrawImage(source, new Rectangle(0, 0, size, size));
        }
        return scaled;
    }

    private static byte[] AsPng(Bitmap bitmap)
    {
        using (var buffer = new MemoryStream())
        {
            bitmap.Save(buffer, ImageFormat.Png);
            return buffer.ToArray();
        }
    }

    /// <summary>32-bit BGRA DIB, bottom-up, with the 1bpp AND mask an ICO expects.</summary>
    private static byte[] AsBmp(Bitmap bitmap)
    {
        int width = bitmap.Width, height = bitmap.Height;
        using (var buffer = new MemoryStream())
        using (var writer = new BinaryWriter(buffer))
        {
            writer.Write(40);                    // BITMAPINFOHEADER size
            writer.Write(width);
            writer.Write(height * 2);            // XOR image plus AND mask
            writer.Write((ushort)1);             // planes
            writer.Write((ushort)32);            // bpp
            writer.Write(0);                     // BI_RGB
            writer.Write(width * height * 4);    // image size
            writer.Write(0); writer.Write(0);    // pixels per metre
            writer.Write(0); writer.Write(0);    // palette

            for (int y = height - 1; y >= 0; y--)
            {
                for (int x = 0; x < width; x++)
                {
                    Color pixel = bitmap.GetPixel(x, y);
                    writer.Write(pixel.B);
                    writer.Write(pixel.G);
                    writer.Write(pixel.R);
                    writer.Write(pixel.A);
                }
            }

            // AND mask: unused for 32-bit icons but must be present and padded
            // to 4-byte rows.
            int maskRow = ((width + 31) / 32) * 4;
            for (int y = 0; y < height; y++) writer.Write(new byte[maskRow]);

            return buffer.ToArray();
        }
    }
}
