using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BubuTranslar;

public static class IconBuilder
{
    public static void Generate(string? targetPath = null)
    {
        string outputPath = targetPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.ico");
        outputPath = Path.GetFullPath(outputPath);
        Console.WriteLine($"Generating icon to: {outputPath}");

        int[] sizes = [256, 128, 64, 48, 32, 16];
        byte[][] pngFrames = new byte[sizes.Length][];

        for (int i = 0; i < sizes.Length; i++)
        {
            pngFrames[i] = RenderFrame(sizes[i]);
        }

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        // Header: ICONDIR
        writer.Write((ushort)0); // Reserved
        writer.Write((ushort)1); // Icon type
        writer.Write((ushort)sizes.Length); // Image count

        int headerSize = 6 + (sizes.Length * 16);
        int currentOffset = headerSize;

        for (int i = 0; i < sizes.Length; i++)
        {
            int s = sizes[i];
            byte[] data = pngFrames[i];
            byte wByte = s >= 256 ? (byte)0 : (byte)s;
            byte hByte = s >= 256 ? (byte)0 : (byte)s;

            writer.Write(wByte);
            writer.Write(hByte);
            writer.Write((byte)0); // Palette
            writer.Write((byte)0); // Reserved
            writer.Write((ushort)1); // Color planes
            writer.Write((ushort)32); // Bits per pixel
            writer.Write((uint)data.Length);
            writer.Write((uint)currentOffset);

            currentOffset += data.Length;
        }

        for (int i = 0; i < sizes.Length; i++)
        {
            writer.Write(pngFrames[i]);
        }

        writer.Flush();
        string dir = Path.GetDirectoryName(outputPath)!;
        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(outputPath, ms.ToArray());
        Console.WriteLine($"Icon created successfully! Size: {ms.Length} bytes.");
    }

    private static byte[] RenderFrame(int size)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            double radius = size * 0.22;

            // 1. Background Rounded Squircle with Vibrant Fluent Gradient
            var bgBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            bgBrush.GradientStops.Add(new GradientStop(Color.FromRgb(37, 99, 235), 0.0));   // Royal Blue
            bgBrush.GradientStops.Add(new GradientStop(Color.FromRgb(124, 58, 237), 0.5));  // Indigo Purple
            bgBrush.GradientStops.Add(new GradientStop(Color.FromRgb(168, 85, 247), 1.0));  // Light Violet

            var borderPen = new Pen(new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)), Math.Max(1.0, size * 0.02));
            dc.DrawRoundedRectangle(bgBrush, borderPen, new Rect(size * 0.05, size * 0.05, size * 0.9, size * 0.9), radius, radius);

            // 2. Translucent Glassmorphism Card
            var cardBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            cardBrush.GradientStops.Add(new GradientStop(Color.FromArgb(245, 255, 255, 255), 0.0));
            cardBrush.GradientStops.Add(new GradientStop(Color.FromArgb(220, 240, 248, 255), 1.0));

            var cardPen = new Pen(new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)), Math.Max(1.0, size * 0.015));
            var cardRect = new Rect(size * 0.16, size * 0.18, size * 0.68, size * 0.64);
            dc.DrawRoundedRectangle(cardBrush, cardPen, cardRect, size * 0.14, size * 0.14);

            // 3. Central Character: "布" in Deep Azure
            var typeface = new Typeface(new FontFamily("Microsoft YaHei, Segoe UI, sans-serif"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            var charText = new FormattedText(
                "布",
                System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                size * 0.38,
                new SolidColorBrush(Color.FromRgb(37, 99, 235)),
                1.0
            );

            Point charPoint = new Point(
                cardRect.Left + (cardRect.Width - charText.Width) / 2.0,
                cardRect.Top + (cardRect.Height - charText.Height) / 2.0 - (size * 0.03)
            );
            dc.DrawText(charText, charPoint);

            // 4. Accent Translation Badge at Bottom Right
            var badgeBrush = new SolidColorBrush(Color.FromRgb(16, 185, 129)); // Emerald Green
            var badgeRect = new Rect(size * 0.58, size * 0.58, size * 0.32, size * 0.32);
            var badgePen = new Pen(new SolidColorBrush(Colors.White), Math.Max(1.0, size * 0.02));
            dc.DrawRoundedRectangle(badgeBrush, badgePen, badgeRect, size * 0.10, size * 0.10);

            var badgeText = new FormattedText(
                "译",
                System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                size * 0.18,
                new SolidColorBrush(Colors.White),
                1.0
            );
            Point badgePoint = new Point(
                badgeRect.Left + (badgeRect.Width - badgeText.Width) / 2.0,
                badgeRect.Top + (badgeRect.Height - badgeText.Height) / 2.0
            );
            dc.DrawText(badgeText, badgePoint);
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }
}
