using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace RDPDeck.ScreenshotGenerator;

internal sealed record CaptureMetrics(
    string FileName,
    int PixelWidth,
    int PixelHeight,
    long FileBytes,
    int QuantizedColorBuckets,
    double OpaqueRatio,
    double NonDominantRatio);

internal static class ScreenshotCapturer
{
    private const uint PwRenderFullContent = 0x00000002;

    public static void WaitForFullRender(int settleDelayMs = 180)
    {
        PumpDispatcher(DispatcherPriority.Loaded);
        PumpDispatcher(DispatcherPriority.Render);
        PumpDispatcher(DispatcherPriority.ContextIdle);
        PumpDispatcher(DispatcherPriority.ApplicationIdle);

        // Give WPF layout, Fluent styles, and ResourceDictionary bindings a short deterministic settle window
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(settleDelayMs)
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);

        PumpDispatcher(DispatcherPriority.Render);
        PumpDispatcher(DispatcherPriority.ApplicationIdle);
    }

    public static CaptureMetrics CaptureWindowClient(
        Window window,
        string outputPath,
        double dpiScale = 2.0,
        double? targetLogicalWidth = null,
        double? targetLogicalHeight = null)
    {
        ArgumentNullException.ThrowIfNull(window);

        window.UpdateLayout();
        WaitForFullRender();

        var clientRoot = GetWindowClientRoot(window);
        // Grayscale antialiasing eliminates ClearType subpixel speckling in SoftwareOnly RenderTargetBitmap
        TextOptions.SetTextRenderingMode(clientRoot, TextRenderingMode.Grayscale);

        if (targetLogicalWidth.HasValue && targetLogicalHeight.HasValue)
        {
            var desired = new Size(targetLogicalWidth.Value, targetLogicalHeight.Value);
            clientRoot.Measure(desired);
            clientRoot.Arrange(new Rect(desired));
            clientRoot.UpdateLayout();
            WaitForFullRender(120);
        }
        else
        {
            clientRoot.UpdateLayout();
        }

        var rtb = RenderElement(clientRoot, dpiScale, window.Background ?? Brushes.White, targetLogicalWidth, targetLogicalHeight);
        return SaveAndVerify(rtb, outputPath);
    }

    public static CaptureMetrics CaptureWindowWithOpenContextMenu(
        Window window,
        Button tileButton,
        string outputPath,
        double dpiScale = 2.0,
        double? targetLogicalWidth = null,
        double? targetLogicalHeight = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(tileButton);

        var root = GetWindowClientRoot(window);
        TextOptions.SetTextRenderingMode(root, TextRenderingMode.Grayscale);

        if (targetLogicalWidth.HasValue && targetLogicalHeight.HasValue)
        {
            var desired = new Size(targetLogicalWidth.Value, targetLogicalHeight.Value);
            root.Measure(desired);
            root.Arrange(new Rect(desired));
            root.UpdateLayout();
            WaitForFullRender(120);
        }

        var menu = tileButton.ContextMenu
            ?? throw new InvalidOperationException("Target tile button does not have a ContextMenu.");

        // Open the real ContextMenu so OnTileContextMenuOpened populates dynamic Move-to-Group
        // items and enables/disables Remove from Windows RDC History against the synthetic MRU store.
        menu.PlacementTarget = tileButton;
        menu.Placement = PlacementMode.Relative;
        menu.HorizontalOffset = Math.Round(tileButton.ActualWidth * 0.42);
        menu.VerticalOffset = Math.Round(tileButton.ActualHeight * 0.52);
        menu.IsOpen = true;

        try
        {
            menu.ApplyTemplate();
            TextOptions.SetTextRenderingMode(menu, TextRenderingMode.Grayscale);
            menu.UpdateLayout();
            WaitForFullRender(260);

            if (menu.ActualWidth <= 10 || menu.ActualHeight <= 10)
            {
                menu.Measure(new Size(400, 600));
                menu.Arrange(new Rect(menu.DesiredSize));
                menu.UpdateLayout();
                WaitForFullRender(120);
            }

            // 1. Render the live base MainWindow client area
            var baseRtb = RenderElement(root, dpiScale, window.Background ?? Brushes.White, targetLogicalWidth, targetLogicalHeight);

            // 2. Render the live realized ContextMenu itself at matching DPI and verify non-blank
            var menuRtb = RenderElement(menu, dpiScale, Brushes.Transparent);
            var menuCheck = InspectBitmap(menuRtb, "ContextMenuPopup");
            if (menuCheck.QuantizedColorBuckets < 3 || menuCheck.NonDominantRatio < 0.01)
            {
                throw new InvalidOperationException(
                    $"Realized ContextMenu rendered blank (buckets={menuCheck.QuantizedColorBuckets}, nonDom={menuCheck.NonDominantRatio:P2}).");
            }

            // 3. Determine logical anchor coordinates relative to root, clamped cleanly inside bounds
            var rootLogicalW = targetLogicalWidth ?? root.ActualWidth;
            var rootLogicalH = targetLogicalHeight ?? root.ActualHeight;
            var tileTopLeft = tileButton.TransformToAncestor(root).Transform(new Point(0, 0));
            var menuLogicalW = menu.ActualWidth > 0 ? menu.ActualWidth : menu.DesiredSize.Width;
            var menuLogicalH = menu.ActualHeight > 0 ? menu.ActualHeight : menu.DesiredSize.Height;

            var x = tileTopLeft.X + tileButton.ActualWidth * 0.48;
            var y = tileTopLeft.Y + tileButton.ActualHeight * 0.55;
            x = Math.Max(16, Math.Min(x, rootLogicalW - menuLogicalW - 24));
            y = Math.Max(16, Math.Min(y, rootLogicalH - menuLogicalH - 24));

            // 4. Composite base window + subtle shadow + real ContextMenu at matching 192 DPI
            var dpi = 96.0 * dpiScale;
            var pixelW = baseRtb.PixelWidth;
            var pixelH = baseRtb.PixelHeight;
            var composite = new RenderTargetBitmap(pixelW, pixelH, dpi, dpi, PixelFormats.Pbgra32);

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawImage(baseRtb, new Rect(0, 0, rootLogicalW, rootLogicalH));

                // Draw subtle elevation shadow matching Windows 11 flyout chrome
                var shadowBrush = new SolidColorBrush(Color.FromArgb(42, 0, 0, 0));
                dc.DrawRoundedRectangle(
                    shadowBrush,
                    null,
                    new Rect(x + 2, y + 4, menuLogicalW + 2, menuLogicalH + 2),
                    8,
                    8);

                dc.DrawImage(menuRtb, new Rect(x, y, menuLogicalW, menuLogicalH));
            }

            composite.Render(visual);
            return SaveAndVerify(composite, outputPath);
        }
        finally
        {
            menu.IsOpen = false;
            WaitForFullRender(60);
        }
    }

    /// <summary>
    /// Probes native Win32 PrintWindow(PW_RENDERFULLCONTENT) support on the current Windows session
    /// to document headless CI capture capabilities honestly.
    /// </summary>
    public static (bool Supported, string Diagnostic) ProbeNativePrintWindow(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return (false, "Window has no HWND.");
            }

            if (!GetWindowRect(hwnd, out var rect))
            {
                return (false, "GetWindowRect failed.");
            }

            var w = rect.Right - rect.Left;
            var h = rect.Bottom - rect.Top;
            if (w <= 0 || h <= 0)
            {
                return (false, $"Invalid window bounds ({w}x{h}).");
            }

            var screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
            {
                return (false, "GetDC returned null.");
            }

            var memDc = IntPtr.Zero;
            var hBitmap = IntPtr.Zero;
            var oldObj = IntPtr.Zero;
            try
            {
                memDc = CreateCompatibleDC(screenDc);
                hBitmap = CreateCompatibleBitmap(screenDc, w, h);
                oldObj = SelectObject(memDc, hBitmap);

                var ok = PrintWindow(hwnd, memDc, PwRenderFullContent);
                if (!ok)
                {
                    return (false, "PrintWindow(PW_RENDERFULLCONTENT) returned false.");
                }

                var bmpSource = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap,
                    IntPtr.Zero,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());

                var check = InspectBitmap(bmpSource, "NativePrintWindowProbe");
                var nonBlank = check.QuantizedColorBuckets >= 10 && check.NonDominantRatio >= 0.02;
                return (nonBlank,
                    $"PrintWindow returned {w}x{h}, colors={check.QuantizedColorBuckets}, nonDom={check.NonDominantRatio:P1}, nonBlank={nonBlank}");
            }
            finally
            {
                if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                if (memDc != IntPtr.Zero) DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
        catch (Exception ex)
        {
            return (false, $"PrintWindow probe exception: {ex.Message}");
        }
    }

    private static FrameworkElement GetWindowClientRoot(Window window)
    {
        if (VisualTreeHelper.GetChildrenCount(window) > 0
            && VisualTreeHelper.GetChild(window, 0) is FrameworkElement templateRoot
            && templateRoot.ActualWidth > 0
            && templateRoot.ActualHeight > 0)
        {
            return templateRoot;
        }

        if (window.Content is FrameworkElement content)
        {
            return content;
        }

        throw new InvalidOperationException($"Window '{window.Title}' has no rendered visual root.");
    }

    private static RenderTargetBitmap RenderElement(
        FrameworkElement element,
        double dpiScale,
        Brush background,
        double? overrideWidth = null,
        double? overrideHeight = null)
    {
        var width = overrideWidth ?? (element.ActualWidth > 0 ? element.ActualWidth : element.DesiredSize.Width);
        var height = overrideHeight ?? (element.ActualHeight > 0 ? element.ActualHeight : element.DesiredSize.Height);

        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException($"Element '{element.GetType().Name}' has invalid size ({width}x{height}).");
        }

        var dpi = 96.0 * dpiScale;
        var pixelWidth = (int)Math.Ceiling(width * dpiScale);
        var pixelHeight = (int)Math.Ceiling(height * dpiScale);

        var rtb = new RenderTargetBitmap(pixelWidth, pixelHeight, dpi, dpi, PixelFormats.Pbgra32);

        // Paint solid background first so transparent regions in WPF root elements never become black/transparent PNGs
        if (background is not null && background != Brushes.Transparent)
        {
            var bgVisual = new DrawingVisual();
            using (var dc = bgVisual.RenderOpen())
            {
                dc.DrawRectangle(background, null, new Rect(0, 0, width, height));
            }
            rtb.Render(bgVisual);
        }

        // Compensate for any non-zero VisualOffset (e.g. Margin on root Grid) so edges are never clipped
        var offset = VisualTreeHelper.GetOffset(element);
        if (Math.Abs(offset.X) > 0.01 || Math.Abs(offset.Y) > 0.01)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var brush = new VisualBrush(element) { Stretch = Stretch.None };
                dc.DrawRectangle(brush, null, new Rect(0, 0, width, height));
            }
            rtb.Render(dv);
        }
        else
        {
            rtb.Render(element);
        }

        return rtb;
    }

    private static CaptureMetrics SaveAndVerify(RenderTargetBitmap bitmap, string outputPath)
    {
        var metrics = InspectBitmap(bitmap, Path.GetFileName(outputPath));

        if (metrics.PixelWidth < 400 || metrics.PixelHeight < 250)
        {
            throw new InvalidOperationException(
                $"Screenshot '{metrics.FileName}' appears clipped or undersized ({metrics.PixelWidth}x{metrics.PixelHeight}).");
        }

        if (metrics.OpaqueRatio < 0.98)
        {
            throw new InvalidOperationException(
                $"Screenshot '{metrics.FileName}' has excessive transparency ({metrics.OpaqueRatio:P1} opaque).");
        }

        if (metrics.QuantizedColorBuckets < 12 || metrics.NonDominantRatio < 0.025)
        {
            throw new InvalidOperationException(
                $"Screenshot '{metrics.FileName}' appears blank or single-color (buckets={metrics.QuantizedColorBuckets}, nonDom={metrics.NonDominantRatio:P2}).");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            encoder.Save(fs);
        }

        var fileLen = new FileInfo(outputPath).Length;
        if (fileLen < 8_000)
        {
            throw new InvalidOperationException(
                $"Screenshot '{metrics.FileName}' file size is unexpectedly tiny ({fileLen} bytes).");
        }

        return metrics with { FileBytes = fileLen };
    }

    private static CaptureMetrics InspectBitmap(BitmapSource source, string name)
    {
        var converted = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);

        var width = converted.PixelWidth;
        var height = converted.PixelHeight;
        var stride = width * 4;
        var pixels = new byte[stride * height];
        converted.CopyPixels(pixels, stride, 0);

        var totalPixels = width * height;
        var opaqueCount = 0;
        var buckets = new Dictionary<int, int>();

        // Sample every pixel (or stride 2 for huge bitmaps) cleanly
        var step = totalPixels > 2_000_000 ? 2 : 1;
        var sampled = 0;
        for (var y = 0; y < height; y += step)
        {
            var rowOffset = y * stride;
            for (var x = 0; x < width; x += step)
            {
                var i = rowOffset + x * 4;
                var b = pixels[i];
                var g = pixels[i + 1];
                var r = pixels[i + 2];
                var a = pixels[i + 3];

                sampled++;
                if (a >= 250) opaqueCount++;

                // 4-bit per channel quantization (4096 possible color buckets)
                var key = ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
                buckets[key] = buckets.TryGetValue(key, out var c) ? c + 1 : 1;
            }
        }

        var maxBucket = buckets.Count > 0 ? buckets.Values.Max() : sampled;
        var opaqueRatio = sampled > 0 ? (double)opaqueCount / sampled : 0;
        var nonDominantRatio = sampled > 0 ? (double)(sampled - maxBucket) / sampled : 0;

        return new CaptureMetrics(
            FileName: name,
            PixelWidth: width,
            PixelHeight: height,
            FileBytes: 0,
            QuantizedColorBuckets: buckets.Count,
            OpaqueRatio: opaqueRatio,
            NonDominantRatio: nonDominantRatio);
    }

    private static void PumpDispatcher(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectStruct
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RectStruct lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
}
