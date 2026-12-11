using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

internal static class Program
{
    private const int WmDwmSendIconicThumbnail = 0x0323;
    private const int WmDwmSendIconicLivePreviewBitmap = 0x0326;
    private readonly record struct Submission(bool LivePreview, int Width, int Height, int HResult);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static object Call(object target, string name, params object[] arguments) =>
        target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(target, arguments)!;

    private static Dictionary<string, Geometry> LoadIcons(Application app)
    {
        // 读取应用的真实资源键；独立工程无需启动主应用或加载其样式/服务。
        using var stream = typeof(Program).Assembly.GetManifestResourceStream("AppIconResources.xaml")!;
        var document = XDocument.Load(stream);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var icons = new Dictionary<string, Geometry>();
        foreach (string name in new[] { "Prev", "Play", "Pause", "Next" })
        {
            string key = "Icon" + name + "Geometry";
            var resource = document.Descendants().Single(e => e.Name.LocalName == "Geometry" && (string?)e.Attribute(x + "Key") == key);
            var geometry = Geometry.Parse(resource.Value);
            geometry.Freeze();
            icons.Add(key, geometry);
            app.Resources[key] = geometry;
        }
        return icons;
    }

    private static byte[] ImagePixels(ImageSource image)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawImage(image, new Rect(0, 0, 28, 28));
        return Pixels(visual);
    }

    private static byte[] ExpectedIconPixels(Geometry geometry)
    {
        // 由期望资源独立合成像素，不读取服务内部的缓存图标或绘图树。
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(36, 36, 44)), null, new Rect(0, 0, 28, 28), 5, 5);
            var transformed = geometry.Clone();
            transformed.Transform = new MatrixTransform(20.0 / 24, 0, 0, 20.0 / 24, 4, 4);
            dc.DrawGeometry(Brushes.White, null, transformed);
        }
        return Pixels(visual);
    }

    private static byte[] Pixels(Visual visual)
    {
        var bitmap = new RenderTargetBitmap(28, 28, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[28 * 28 * 4];
        bitmap.CopyPixels(pixels, 28 * 4, 0);
        return pixels;
    }

    private static void CheckIcon(ImageSource actual, byte[] expected, string state)
    {
        var pixels = ImagePixels(actual);
        int differences = pixels.Zip(expected, (a, e) => Math.Abs(a - e)).Count(delta => delta > 2);
        Check(differences == 0, $"{state} icon pixels differ from expected application geometry ({differences} channels)");
    }

    private static BitmapSource Solid(byte red, byte green, byte blue)
    {
        var pixels = new byte[] { blue, green, red, 255 };
        var bitmap = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static byte[] Pixel(TaskbarPreviewService preview)
    {
        var bitmap = (BitmapSource)Call(preview, "RenderCover", 250, 160);
        Check(bitmap.PixelWidth == 160 && bitmap.PixelHeight == 160, "thumbnail exceeded requested dimensions");
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(80, 80, 1, 1), pixel, 4, 0);
        return pixel;
    }

    private static Submission RequestBitmap(IntPtr hwnd, List<Submission> submissions, bool livePreview, int width, int height)
    {
        submissions.Clear();
        SendMessage(hwnd, livePreview ? WmDwmSendIconicLivePreviewBitmap : WmDwmSendIconicThumbnail,
            IntPtr.Zero, (IntPtr)((width << 16) | height));
        Check(submissions.Count == 1, $"{(livePreview ? "live preview" : "thumbnail")} message must cause exactly one native bitmap submission; observed {submissions.Count}");
        var submission = submissions[0];
        int expectedSize = livePreview ? 400 : Math.Clamp(Math.Min(width, height), 1, 512);
        Check(submission.LivePreview == livePreview, "DWM message routed to wrong native bitmap API");
        Check(submission.Width == expectedSize && submission.Height == expectedSize,
            $"DWM message dimensions mismatch: requested {width}x{height}, submitted {submission.Width}x{submission.Height}");
        return submission;
    }

    private static int FindAcceptedThumbnailSize(IntPtr hwnd, List<Submission> submissions)
    {
        // 未展开任务栏预览时的 DWM 上限随系统变化，逐步探测实际接受的尺寸。
        // 每次探测仍必须经由真实窗口消息到达原生提交；忽略消息会立即失败。
        for (int size = 512; size >= 1; size /= 2)
        {
            var submission = RequestBitmap(hwnd, submissions, false, size, size + 17);
            if (submission.HResult >= 0) return size;
        }
        throw new InvalidOperationException("DWM rejected every thumbnail size from 512px to 1px");
    }

    private static void CheckAccepted(Submission submission, string context) =>
        Check(submission.HResult >= 0, $"{context}: DWM HRESULT 0x{submission.HResult:X8}");

    private static void SettleGraphics()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        GC.Collect();
        GC.WaitForPendingFinalizers();
    }

    [STAThread]
    public static int Main()
    {
        Trace.Listeners.Add(new ConsoleTraceListener());
        var app = new Application();
        var icons = LoadIcons(app);
        // 客户区需容纳服务提交的 400px live preview；小窗口会被 DWM 以 E_INVALIDARG 拒绝。
        var window = new Window { Title = "PureTune taskbar checks", Width = 600, Height = 600 };
        int previous = 0, playPause = 0, next = 0;
        using var preview = new TaskbarPreviewService(window, () => previous++, () => playPause++, () => next++);
        var submissions = new List<Submission>();
        preview.BitmapSubmitted += (live, width, height, result) => submissions.Add(new(live, width, height, result));
        try
        {
            var info = window.TaskbarItemInfo;
            Check(info.ThumbButtonInfos.Count == 3 && info.ThumbButtonInfos.All(b => !b.IsEnabled), "empty player must disable controls");
            window.Show();
            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
            var hwnd = new WindowInteropHelper(window).Handle;
            bool enabled = (bool)typeof(TaskbarPreviewService).GetField("_customPreviewEnabled", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(preview)!;
            Check(enabled, "DWM rejected iconic bitmap attributes");

            var first = new TrackItem { Id = 1, Name = "First", Artists = "Fixture" };
            var second = new TrackItem { Id = 2, Name = "Second", Artists = "Fixture" };
            preview.SetTrack(first);
            preview.SetArtwork(first, Solid(255, 0, 0));
            Check(Pixel(preview)[2] == 255, "first artwork missing");
            preview.SetTrack(second);
            Check(Pixel(preview)[2] != 255, "previous artwork leaked across track change");
            preview.SetArtwork(first, Solid(255, 0, 0));
            Check(Pixel(preview)[2] != 255, "stale artwork callback was accepted");
            preview.SetArtwork(second, Solid(0, 0, 255));
            Check(Pixel(preview)[0] == 255 && info.Description.Contains("Second"), "current artwork/description mismatch");
            Console.WriteLine("PASS artwork switching, stale completion, tooltip and thumbnail dimensions");

            var expectedPlay = ExpectedIconPixels(icons["IconPlayGeometry"]);
            var expectedPause = ExpectedIconPixels(icons["IconPauseGeometry"]);
            Check(!expectedPlay.SequenceEqual(expectedPause), "play/pause fixtures must render distinct shapes");
            CheckIcon(info.ThumbButtonInfos[1].ImageSource, expectedPlay, "initial play");
            preview.SetPlaying(true);
            Check(info.ThumbButtonInfos[1].Description == "暂停", "playing state mismatch");
            CheckIcon(info.ThumbButtonInfos[1].ImageSource, expectedPause, "playing/pause");
            preview.SetPlaying(false);
            Check(info.ThumbButtonInfos[1].Description == "播放", "paused state mismatch");
            CheckIcon(info.ThumbButtonInfos[1].ImageSource, expectedPlay, "paused/play");
            foreach (var button in info.ThumbButtonInfos)
            {
                Check(button.IsEnabled && !button.DismissWhenClicked, "toolbar must remain open after clicking");
                Call(button, "InvokeClick");
            }
            Check(previous == 1 && playPause == 1 && next == 1, "toolbar action routed to wrong callback");
            Console.WriteLine("PASS previous/play-pause/next callbacks and real application play/pause icon pixels");

            int thumbnailSize = FindAcceptedThumbnailSize(hwnd, submissions);
            CheckAccepted(RequestBitmap(hwnd, submissions, true, 0, 0), "live preview message");
            window.WindowState = WindowState.Minimized;
            preview.SetArtwork(second, Solid(0, 255, 0));
            Check(Pixel(preview)[1] == 255, "minimized artwork update lost");
            int minimizedSize = FindAcceptedThumbnailSize(hwnd, submissions);
            CheckAccepted(RequestBitmap(hwnd, submissions, true, 0, 0), "minimized live preview message");
            Console.WriteLine($"PASS real HWND messages submit DWM thumbnail/live preview while visible and minimized (accepted thumbnail {thumbnailSize}px/{minimizedSize}px)");

            SettleGraphics();
            uint before = GetGuiResources(Process.GetCurrentProcess().Handle, 0);
            Check(before > 0, "GetGuiResources did not report process GDI handles");
            for (int i = 0; i < 100; i++)
                CheckAccepted(RequestBitmap(hwnd, submissions, false, minimizedSize, minimizedSize + 17), "repeated thumbnail message");
            SettleGraphics();
            uint after = GetGuiResources(Process.GetCurrentProcess().Handle, 0);
            Check(after <= before + 2, $"GDI resources leaked: {before} -> {after}");
            preview.Dispose();
            preview.Dispose();
            submissions.Clear();
            SendMessage(hwnd, WmDwmSendIconicThumbnail, IntPtr.Zero, (IntPtr)((minimizedSize << 16) | minimizedSize));
            SendMessage(hwnd, WmDwmSendIconicLivePreviewBitmap, IntPtr.Zero, IntPtr.Zero);
            Check(submissions.Count == 0, "disposed service still submits bitmaps for window messages");
            Check(window.TaskbarItemInfo == null, "taskbar state not released");
            Check(!(bool)typeof(TaskbarPreviewService).GetField("_customPreviewEnabled", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(preview)!, "custom preview not disabled");
            Console.WriteLine($"PASS 100 message-driven submissions, GDI lifetime ({before} -> {after}), native teardown and idempotent disposal");
            Console.WriteLine("4 taskbar checks passed on Windows; no music service or account used.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            window.Close();
            app.Shutdown();
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);
}
