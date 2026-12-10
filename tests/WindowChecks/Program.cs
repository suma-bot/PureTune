using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudLitePlayer;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using CloudLitePlayer.Views;

internal static class Program
{
    private static string Output = "", Profile = "", Stage = "";
    private static readonly List<object> Results = [];
    private static readonly List<string> Errors = [];
    private static App App = null!;
    private static MainWindow Window = null!;
    private static OfflineHandler Http = null!;
    private static NeteaseApiClient Api = null!;
    private static QQMusicApiClient QQ = null!;
    private static int ExitCode;
    private const string MixName = "午后漫游 · 双平台精选";

    [STAThread]
    public static int Main(string[] args)
    {
        Output = Path.GetFullPath(args[0]);
        Profile = Path.GetFullPath(args[1]);
        Stage = args[2];
        Directory.CreateDirectory(Output);
        Directory.CreateDirectory(Profile);
        using var watchdog = new System.Threading.Timer(_ =>
        {
            File.WriteAllText(Path.Combine(Output, $"timeout-{Stage}.txt"), "Window check exceeded the 90 second process deadline.");
            Environment.Exit(124);
        }, null, TimeSpan.FromSeconds(90), Timeout.InfiniteTimeSpan);
        // Set before constructing App or touching any application-owned static path.
        Environment.SetEnvironmentVariable("PURETUNE_DATA_DIR", Profile);
        HttpClient.DefaultProxy = new WebProxy("http://127.0.0.1:9") { BypassProxyOnLocal = false };
        App = new OfflineApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        // WPF's generated App.InitializeComponent requires its exact root type; load the
        // unmodified application resource dictionary into the startup-suppressed subclass.
        var source = System.Xml.Linq.XDocument.Load(Path.Combine(AppContext.BaseDirectory, "AppResources.xaml"));
        var root = source.Root!;
        var dictionary = root.Elements().Single().Elements().Single();
        dictionary.SetAttributeValue(System.Xml.Linq.XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        App.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(dictionary.ToString());
        App.DispatcherUnhandledException += (_, e) => { Errors.Add(e.Exception.ToString()); e.Handled = true; };
        App.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                AppSettingsService.Save(new AppSettings { CloseToTray = false, DesktopLyricsOnMinimize = false });
                Check(Path.GetFullPath(AppPaths.DataDirectory) == Profile, "profile is the explicitly isolated absolute path");
                Http = new OfflineHandler();
                Api = new NeteaseApiClient(Http, Path.Combine(Profile, "fixture-session.json"));
                QQ = new QQMusicApiClient(new QQHandler(Http));
                // Synthetic marker accepted only by our fake handler; never sent to a live service.
                QQ.SaveCookieString("uin=424242; qqmusic_key=WINDOW_CHECKS_OFFLINE_MARKER");
                Window = new MainWindow(Api, QQ)
                {
                    Width = 1160, Height = 740, ShowActivated = false, ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000
                };
                App.MainWindow = Window;
                GetField<AudioPlayerService>("_player").Volume = 0;
                GetField<AudioPlayerService>("_player").IsMuted = true;
                Window.Show();
                await Wait(() => Http.AccountCalls > 0 && !Visible("LoadingOverlay"), "startup fixture requests settle");
                if (Stage == "seed") await Seed(); else await RestartAndCloud();
                Check(!GetField<AudioPlayerService>("_player").IsPlaying, "no audio playback is active");
                Check(Errors.Count == 0, "no unhandled dispatcher exceptions", string.Join("\n", Errors));
                Check(Http.Unknown.Count == 0, "every used API has an offline fixture", string.Join("\n", Http.Unknown));
            }
            catch (Exception ex)
            {
                ExitCode = 1;
                Results.Add(new { status = "FAIL", assertion = "scenario completed", detail = ex.ToString() });
                Console.Error.WriteLine(ex);
            }
            finally
            {
                try { if (Window != null) { Window.Hide(); Window.Close(); } } catch (Exception ex) { Errors.Add(ex.ToString()); }
                File.WriteAllText(Path.Combine(Output, $"assertions-{Stage}.json"), JsonSerializer.Serialize(new
                {
                    stage = Stage, profile = Profile, processId = Environment.ProcessId, render = "WPF RenderTargetBitmap, 192 DPI / 2x",
                    network = "injected HttpMessageHandlers; global fallback proxy http://127.0.0.1:9; no live credentials",
                    results = Results, dispatcherErrors = Errors, requests = Http?.Requests
                }, new JsonSerializerOptions { WriteIndented = true }));
                App.Shutdown(ExitCode);
                Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            }
        });
        Dispatcher.Run();
        return ExitCode;
    }

    private static async Task Seed()
    {
        Click("NavMixedBtn");
        await Wait(() => Text("LibraryNoticeTitle") == "还没有混合歌单", "fresh profile shows empty library");
        Check(!Visible("HeroActionRow"), "empty library hides play-all controls");
        Capture(Window, "00-empty-library.png");
        await DialogAction(() => Click("NewMixBtn"), "新建混合歌单", dialog =>
        {
            var name = (TextBox)dialog.FindName("NameBox");
            var accept = (Button)dialog.FindName("Accept");
            Check(!accept.IsEnabled, "blank playlist name cannot be submitted");
            name.Text = MixName;
            Check(accept.IsEnabled, "entering name enables create");
            Invoke(accept);
        });
        await Wait(() => Text("ViewTitleText") == MixName, "new playlist opens after dialog submit");
        Check(Text("LibraryNoticeTitle") == "歌单里还没有歌曲", "newly created playlist is empty");

        await Search("夜航星");
        Check(Tracks().Count == 3 && Tracks().All(t => t.Source == MusicSource.Netease), "NetEase search renders fixture songs");
        for (int i = 0; i < 3; i++) await AddRow(i, MixName);
        Click("SourceQQBtn");
        await Wait(() => GetField<MusicSource>("_activeSource") == MusicSource.QQ && !Visible("LoadingOverlay"), "QQ source switch uses synthetic fixture login");
        await Search("晴天");
        Check(Tracks().Count == 3 && Tracks().All(t => t.Source == MusicSource.QQ), "QQ search renders fixture songs");
        for (int i = 0; i < 3; i++) await AddRow(i, MixName);
        Click("NavMixedBtn");
        await Wait(() => Tracks().Count == 6 && Text("ViewTitleText") == MixName, "real menus added both platforms to same local playlist");
        Check(Tracks().Count(t => t.Source == MusicSource.QQ) == 3, "mixed playlist keeps three QQ identities");
        var row = Row(0);
        row.IsSelected = true;
        Check(ReferenceEquals(Control<ListBox>("TracksListBox").SelectedItem, Tracks()[0]), "real list item selection follows selected song");
        Window.UpdateLayout();
        var sourceLabels = Descendants<TextBlock>(Control<ListBox>("TracksListBox")).Where(t => t.Name == "RowSource" && t.IsVisible).Select(t => t.Text).ToArray();
        Check(sourceLabels.Contains("网易云音乐") && sourceLabels.Contains("QQ 音乐"), "rendered mixed rows display both source labels", string.Join(", ", sourceLabels));
        await Wait(() => !Visible("ToastBanner"), "transient add toast expires before final mixed screenshot");
        await Settle();
        Capture(Window, "01-mixed-light-1160x740.png");
        await DialogAction(async () => await Manage("删除歌单…"), "删除混合歌单", d =>
        {
            Capture(d, "02-delete-mix-dialog.png");
            Invoke((Button)d.FindName("CancelButton"));
        });
        Check(new MixedPlaylistStore().List().Single().Tracks.Count == 6, "cancel delete leaves persisted mixed playlist and all six songs");
        Click("SourceNeteaseBtn");
        await Wait(() => GetField<MusicSource>("_activeSource") == MusicSource.Netease && !Visible("LoadingOverlay"), "switch back to NetEase before testing QQ album ownership");
        Click("NavMixedBtn");
        await Wait(() => Tracks().Count == 6, "mixed list reopens while NetEase is active");
        int beforeNetease = Http.Requests.Count(r => r.StartsWith("NetEase"));
        var qqRow = Row(3);
        var albumText = Descendants<TextBlock>(qqRow).Single(t => t.ToolTip?.ToString() == "点击查看专辑详情");
        albumText.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent, Source = albumText });
        await Wait(() => Http.QQAlbumCalls == 1 && !Visible("LoadingOverlay"), "QQ album click reaches QQ album fixture while NetEase is active");
        Check(Http.Requests.Count(r => r.StartsWith("NetEase")) == beforeNetease, "QQ album click never searches NetEase for a same-name album");
        Check(!GetField<AudioPlayerService>("_player").IsPlaying, "selecting and managing songs does not start audio");
        Http.LoggedIn = true;
        await Api.RefreshUserProfileAsync();
        Check(Api.CurrentUser.IsLoggedIn && QQ.HasCookie, "both playback services have synthetic logged-in fixture accounts");
        Click("NavMixedBtn");
        await Wait(() => Tracks().Count == 6, "mixed list reopens before real row play actions");
        Invoke(Descendants<Button>(Row(0)).Single(b => b.ToolTip?.ToString() == "点击直接播放"));
        await Wait(() => Http.NeteasePlaybackCalls > 0 && Text("ToastText").Contains("未返回播放地址"), "NetEase row play reaches NetEase URL fixture and surfaces legal refusal");
        Check(GetField<MusicSource>("_activeSource") == MusicSource.Netease && !GetField<AudioPlayerService>("_player").IsPlaying, "NetEase refusal keeps browsing source unchanged and audio stopped");
        int neteaseBeforeQQPlay = Http.Requests.Count(r => r.StartsWith("NetEase"));
        Invoke(Descendants<Button>(Row(3)).Single(b => b.ToolTip?.ToString() == "点击直接播放"));
        await Wait(() => Http.QQPlaybackCalls > 0 && Text("ToastText").Contains("QQ 音乐提示版权受限"), "QQ row play reaches QQ authenticated Vkey fixture and surfaces legal refusal");
        Check(Http.QQAuthenticatedPlayback, "QQ playback fixture receives its own synthetic account envelope");
        Check(Http.Requests.Count(r => r.StartsWith("NetEase")) == neteaseBeforeQQPlay, "QQ playback refusal never falls back to NetEase search or URL requests");
        Check(GetField<MusicSource>("_activeSource") == MusicSource.Netease && !GetField<AudioPlayerService>("_player").IsPlaying, "QQ row selection leaves NetEase browsing active and audio stopped");
    }

    private static async Task RestartAndCloud()
    {
        Click("NavMixedBtn");
        await Wait(() => Tracks().Count == 6, "new process restores six persisted mixed tracks");
        Check(Text("ViewTitleText") == MixName, "new process restores playlist name");
        Check(Tracks().Count(t => t.Source == MusicSource.QQ) == 3 && Tracks().Count(t => t.Source == MusicSource.Netease) == 3, "new process restores each platform identity");
        Click("NavCloudBtn");
        await Wait(() => Text("LibraryNoticeTitle") == "登录后查看云盘歌曲", "cloud drive without account explains required login");
        Check(Http.CloudCalls == 0, "signed-out cloud page does not issue cloud requests");
        Click("CloudActionBtn");
        await Wait(() => Text("LoginStatusText").StartsWith("登录出错"), "fake QR failure appears inside actual login overlay");
        Capture(Window, "03-login-error-overlay.png");
        Click("LoginCloseBtn");
        await Wait(() => !Visible("LoginOverlay"), "login overlay close works after request error");

        Http.AllowQrLogin = true;
        Click("CloudActionBtn");
        await Wait(() => Api.CurrentUser.IsLoggedIn && !Visible("LoginOverlay") && Text("UserNameText") == "离线测试账号", "actual login overlay completes a wholly offline synthetic QR success and refreshes account UI");
        await Wait(() => Tracks().Count == 2 && Visible("CloudMoreBtn"), "logged-in cloud root shows first page and load-more button");
        Check(Tracks().Select(t => t.Id).SequenceEqual(new long[] { 91001, 91002 }), "cloud rows retain upload songId rather than matched catalogue ids");
        Click("CloudMoreBtn");
        await Wait(() => Tracks().Count == 3 && !Visible("CloudMoreBtn"), "cloud load-more appends and deduplicates final page");
        Check(Http.CloudCalls == 2, "cloud paging made exactly two fixture requests");
        await DialogAction(async () =>
        {
            var menu = await RowMenu(0);
            InvokeMenu(menu, "从网易云盘删除…");
        }, "删除云盘歌曲", d =>
        {
            Capture(d, "04-delete-cloud-dialog.png");
            Invoke((Button)d.FindName("CancelButton"));
        });
        Check(Http.DeleteCalls == 0 && Tracks().Count == 3, "cloud delete cancellation sends no delete request and keeps rows");
        Click("SettingsBtn");
        await Wait(() => Visible("SettingsOverlay"), "settings opens as rendered overlay");
        Click("ThemeCardCarbon");
        Invoke(Descendants<Button>(Control<FrameworkElement>("SettingsOverlay")).Single(b => b.Content?.ToString() == "✕"));
        await Wait(() => !Visible("SettingsOverlay"), "theme settings can close");
        Window.Width = 920; Window.Height = 600;
        await Settle();
        Check(Visible("CloudUploadBtn") && Text("UserNameText") == "离线测试账号", "logged-in cloud screenshot shows upload action and matching real account panel");
        Check(Window.ActualWidth == 920 && Window.ActualHeight == 600, "minimum window renders at 920 by 600 DIPs");
        await Wait(() => !Visible("ToastBanner"), "transient toast expires before final cloud screenshot");
        Capture(Window, "05-cloud-dark-920x600.png");
        Http.NextCloudFailure = "forbidden";
        Click("CloudActionBtn");
        await Wait(() => Text("LibraryNoticeTitle") == "登录后查看云盘歌曲" && !Visible("LoadingOverlay"), "signed-in 403 cloud response returns to explicit login-required state");
        Check(Tracks().Count == 0 && !Visible("CloudUploadBtn"), "cloud permission error clears private rows and hides upload");
        Capture(Window, "07-cloud-permission-error.png");
        Http.NextCloudFailure = "network";
        Click("NavCloudBtn");
        await Wait(() => Text("LibraryNoticeTitle") == "云盘读取失败" && !Visible("LoadingOverlay"), "signed-in network failure renders retryable error rather than empty cloud");
        Check(Control<Button>("CloudActionBtn").IsEnabled && Text("LibraryNoticeText").Contains("刷新"), "network failure leaves explicit enabled refresh recovery");
        Capture(Window, "08-cloud-network-error.png");
        Click("CloudActionBtn");
        await Wait(() => Tracks().Count == 2 && !Visible("LoadingOverlay"), "cloud refresh recovers after network failure");

        Http.HoldNextCloud = true;
        Click("CloudActionBtn");
        await Wait(() => Http.PendingCloud != null, "refresh has a controlled slow fixture request");
        Http.LoggedIn = false;
        // Actual logout button; account updates must invalidate a pending cloud page.
        Click("LogoutBtn");
        await Wait(() => !Api.CurrentUser.IsLoggedIn, "logout clears active NetEase account");
        Http.PendingCloud!.TrySetResult(OfflineHandler.CloudPage(false));
        await Task.Delay(350);
        Check(Tracks().Count == 0 && Text("LibraryNoticeTitle") == "登录后查看云盘歌曲" && !Visible("CloudUploadBtn") && Control<Button>("CloudActionBtn").Content?.ToString() == "登录网易云音乐", "late cloud response after logout cannot restore private rows or authenticated actions");
        Capture(Window, "06-cloud-logged-out-after-slow-request.png");
        Check(Http.DeleteCalls == 0, "all cloud destructive operations remained cancelled");
    }

    private static async Task Search(string keyword)
    {
        Control<TextBox>("SearchBox").Text = keyword;
        var search = ((Grid)Control<TextBox>("SearchBox").Parent).Children.OfType<Button>().Single(b => Grid.GetColumn(b) == 2);
        Invoke(search);
        await Wait(() => Text("ViewTitleText") == $"搜索：{keyword}" && Tracks().Count == 3 && !Visible("LoadingOverlay"), $"search {keyword} settles");
        await Settle();
    }
    private static async Task AddRow(int index, string list)
    {
        var menu = await RowMenu(index);
        InvokeMenu(menu, list);
        await Wait(() => new MixedPlaylistStore().List().Single().Tracks.Count >= (GetField<MusicSource>("_activeSource") == MusicSource.QQ ? index + 4 : index + 1), "add song persisted through rendered row menu");
    }
    private static async Task<ContextMenu> RowMenu(int index)
    {
        var row = Row(index);
        var button = Descendants<Button>(row).Single(b => AutomationProperties.GetName(b) == "歌曲操作");
        Invoke(button);
        ContextMenu? menu = null;
        await Wait(() => (menu = OpenMenu()) != null, "song actions context menu opens");
        return menu!;
    }
    private static async Task Manage(string label)
    {
        Click("ManageMixBtn");
        await Wait(() => OpenMenu() != null, "manage playlist menu opens");
        InvokeMenu(OpenMenu()!, label);
    }
    private static ContextMenu? OpenMenu() => PresentationSource.CurrentSources.OfType<PresentationSource>()
        .Select(s => s.RootVisual).Where(v => v != null).SelectMany(v => Descendants<ContextMenu>(v!)).FirstOrDefault(m => m.IsOpen);
    private static void InvokeMenu(ContextMenu menu, string header)
    {
        var item = menu.Items.OfType<MenuItem>().Single(i => i.Header?.ToString() == header);
        menu.IsOpen = false;
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
    }
    private static async Task DialogAction(Action open, string title, Action<LibraryDialog> action) =>
        await DialogAction(() => { open(); return Task.CompletedTask; }, title, action);
    private static async Task DialogAction(Func<Task> open, string title, Action<LibraryDialog> action)
    {
        Exception? failure = null;
        bool done = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(35) };
        var clock = Stopwatch.StartNew();
        timer.Tick += (_, _) =>
        {
            var dialog = App.Windows.OfType<LibraryDialog>().FirstOrDefault(d => d.Title == title && d.IsLoaded);
            if (dialog == null)
            {
                if (clock.Elapsed > TimeSpan.FromSeconds(8)) { failure = new TimeoutException($"dialog {title} did not open"); done = true; timer.Stop(); }
                return;
            }
            timer.Stop();
            done = true;
            try { dialog.UpdateLayout(); action(dialog); }
            catch (Exception ex) { failure = ex; try { dialog.Close(); } catch { } }
        };
        timer.Start();
        await open();
        await Wait(() => done, $"dialog {title} action finishes");
        if (failure != null) throw failure;
    }
    private static ListBoxItem Row(int index)
    {
        var list = Control<ListBox>("TracksListBox");
        list.ScrollIntoView(list.Items[index]); list.UpdateLayout();
        return (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index);
    }
    private static IReadOnlyList<TrackItem> Tracks() => Control<ListBox>("TracksListBox").Items.Cast<TrackItem>().ToList();
    private static T Control<T>(string name) where T : class => (T)Window.FindName(name);
    private static string Text(string name) => Control<TextBlock>(name).Text;
    private static bool Visible(string name) => Control<UIElement>(name).Visibility == Visibility.Visible;
    private static T GetField<T>(string name) => (T)typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Window)!;
    private static void Click(string name) => Invoke(Control<Button>(name));
    private static void Invoke(Button button)
    {
        if (!button.IsEnabled) throw new InvalidOperationException($"Button {button.Name} is disabled");
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T self) yield return self;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var found in Descendants<T>(VisualTreeHelper.GetChild(root, i))) yield return found;
    }
    private static async Task Wait(Func<bool> condition, string message)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(12)) throw new TimeoutException(message);
            await Task.Delay(30);
        }
        Check(true, message);
    }
    private static async Task Settle() { await Task.Delay(400); Window.UpdateLayout(); await Window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render); }
    private static void Check(bool passed, string assertion, string? detail = null)
    {
        Results.Add(new { status = passed ? "PASS" : "FAIL", assertion, detail });
        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {assertion} {detail}");
        if (!passed) ExitCode = 1;
    }
    private static void Capture(Window window, string filename)
    {
        window.UpdateLayout();
        const double scale = 2;
        var bmp = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * scale), (int)Math.Ceiling(window.ActualHeight * scale), 192, 192, PixelFormats.Pbgra32);
        bmp.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var stream = File.Create(Path.Combine(Output, filename)); encoder.Save(stream);
        Check(bmp.PixelWidth > 0, $"captured {filename}", $"{bmp.PixelWidth} x {bmp.PixelHeight} px, 192 DPI; app visual only");
    }
}

// Application schedules OnStartup on its Dispatcher even without Application.Run().
// Suppress the production startup method, which otherwise creates a default-network window.
internal sealed class OfflineApp : App
{
    protected override void OnStartup(StartupEventArgs e) { }
}

internal sealed class QQHandler(OfflineHandler shared) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => shared.HandleQQ(request, cancellationToken);
}

internal sealed class OfflineHandler : HttpMessageHandler
{
    public readonly List<string> Requests = [];
    public readonly List<string> Unknown = [];
    public bool LoggedIn, HoldNextCloud, AllowQrLogin;
    public int AccountCalls, CloudCalls, DeleteCalls, QQAlbumCalls, NeteasePlaybackCalls, QQPlaybackCalls;
    public bool QQAuthenticatedPlayback;
    public string? NextCloudFailure;
    public TaskCompletionSource<string>? PendingCloud;
    private const string Empty = "{\"code\":200,\"data\":[],\"result\":{},\"recommend\":[],\"playlists\":[],\"playlist\":[],\"list\":[],\"songs\":[],\"ids\":[],\"albums\":[],\"djRadios\":[],\"req_1\":{\"code\":0,\"data\":{}}}";
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add($"NetEase {request.Method} {path}");
        if (path == "/weapi/nuser/account/get")
        {
            AccountCalls++;
            return Json(LoggedIn ? "{\"code\":200,\"profile\":{\"userId\":424242,\"nickname\":\"离线测试账号\",\"avatarUrl\":\"\",\"vipType\":0}}" : "{\"code\":200,\"profile\":null}");
        }
        if (path == "/weapi/login/qrcode/unikey") return AllowQrLogin ? Json("{\"code\":200,\"unikey\":\"WINDOW_CHECKS_OFFLINE_NOT_REAL_QR\"}") : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("offline QR fixture failure") };
        if (path == "/weapi/login/qrcode/client/login") { LoggedIn = true; return Json("{\"code\":803,\"message\":\"Offline fixture login only\"}"); }
        if (path == "/weapi/v1/cloud/get")
        {
            CloudCalls++;
            if (NextCloudFailure is { } failure)
            {
                NextCloudFailure = null;
                if (failure == "network") throw new HttpRequestException("Offline network failure fixture");
                return Json("{\"code\":403,\"message\":\"离线权限拒绝 fixture\"}");
            }
            if (HoldNextCloud)
            {
                HoldNextCloud = false;
                PendingCloud = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return Json(await PendingCloud.Task); // Deliberately ignores cancellation to prove late-result guards.
            }
            return Json(CloudPage(CloudCalls % 2 == 0));
        }
        if (path == "/weapi/cloud/del") { DeleteCalls++; return Json("{\"code\":200,\"succIds\":[91001]}"); }
        if (path.Contains("cloudsearch") || path == "/weapi/search/get") return Json(SearchSongs());
        if (path.Contains("/song/enhance/player/url")) { NeteasePlaybackCalls++; return Json("{\"code\":200,\"data\":[{\"id\":101,\"url\":null,\"code\":404}]}"); }
        if (path == "/weapi/cloud/dowonload") return Json("{\"code\":404,\"message\":\"offline playback fixture has no audio\"}");
        string[] known = ["/weapi/register/anonimous", "/weapi/personalized/playlist", "/weapi/playlist/list", "/weapi/toplist", "/weapi/personalized/newsong", "/weapi/search/suggest/web", "/weapi/user/playlist", "/weapi/album/sublist", "/weapi/song/like/get", "/weapi/v3/discovery/recommend/songs", "/weapi/song/lyric", "/weapi/feedback/weblog", "/weapi/v3/song/detail"];
        if (!known.Contains(path)) Unknown.Add(path);
        return Json(Empty);
    }
    public async Task<HttpResponseMessage> HandleQQ(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        Requests.Add($"QQ {request.Method} {path}");
        if (path.EndsWith("smartbox_new.fcg"))
            return Json(JsonSerializer.Serialize(new { code = 0, data = new { song = new { itemlist = Enumerable.Range(0, 3).Select(i => new { mid = $"offline-qq-{i}", name = new[] { "晴天", "稻香", "一路向北" }[i], singer = "周杰伦" }) }, singer = new { itemlist = Array.Empty<object>() } } }));
        if (path.EndsWith("fcg_query_lyric_new.fcg")) return Json("{\"code\":0,\"lyric\":\"\",\"trans\":\"\"}");
        if (path.EndsWith("musicu.fcg"))
        {
            var body = request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            using var parsed = JsonDocument.Parse(body);
            var result = new Dictionary<string, object> { ["code"] = 0 };
            foreach (var prop in parsed.RootElement.EnumerateObject().Where(p => p.Name.StartsWith("req")))
            {
                var value = prop.Value;
                if (value.TryGetProperty("method", out var method) && method.GetString() == "get_song_detail_yqq")
                {
                    var mid = value.GetProperty("param").GetProperty("song_mid").GetString()!;
                    int index = int.Parse(mid.Last().ToString());
                    result[prop.Name] = new { code = 0, data = new { track_info = new { id = 201 + index, mid, name = new[] { "晴天", "稻香", "一路向北" }[index], interval = 269 + index * 10, singer = new[] { new { name = "周杰伦", mid = "" } }, album = new { name = new[] { "叶惠美", "魔杰座", "Initial J" }[index], mid = $"offline-album-{index}" }, file = new { media_mid = mid }, pay = new { pay_play = 0 } } } };
                }
                else if (value.TryGetProperty("method", out var vkeyMethod) && vkeyMethod.GetString() == "CgiGetVkey")
                {
                    QQPlaybackCalls++;
                    QQAuthenticatedPlayback = parsed.RootElement.GetProperty("comm").TryGetProperty("authst", out var auth) && auth.GetString() == "WINDOW_CHECKS_OFFLINE_MARKER";
                    var songMid = value.GetProperty("param").GetProperty("songmid")[0].GetString();
                    result[prop.Name] = new { code = 0, data = new { midurlinfo = new[] { new { songmid = songMid, result = -1314, purl = "" } } } };
                }
                else if (value.TryGetProperty("method", out var albumMethod) && albumMethod.GetString() == "GetAlbumSongList")
                {
                    QQAlbumCalls++;
                    result[prop.Name] = new { code = 0, data = new { songList = Array.Empty<object>() } };
                }
                else result[prop.Name] = new { code = 0, data = new { Info = new { BaseInfo = new { Name = "离线 QQ 账号", Avatar = "", EncryptedUin = "offline-only" } } } };
            }
            return Json(JsonSerializer.Serialize(result));
        }
        Unknown.Add("QQ " + path);
        return Json(Empty);
    }
    private static string SearchSongs() => JsonSerializer.Serialize(new { code = 200, result = new { songs = Enumerable.Range(0, 3).Select(i => new { id = 101 + i, name = new[] { "夜航星", "起风了", "平凡之路" }[i], ar = new[] { new { id = 0, name = new[] { "不才 / 三无", "买辣椒也用券", "朴树" }[i] } }, al = new { id = 0, name = new[] { "夜航星", "起风了", "猎户星座" }[i], picUrl = "" }, dt = 238000 + i * 11000, fee = 0 }) } });
    public static string CloudPage(bool last) => JsonSerializer.Serialize(new
    {
        code = 200, count = 3, hasMore = !last, size = 125829120, maxSize = 107374182400,
        data = (last ? new[] { 91002, 91003 } : new[] { 91001, 91002 }).Select(id => new { songId = id, songName = new[] { "夜航星 · 原始母带", "夏日记录 · 私人 Demo", "旅途随想 · Live" }[id - 91001], artist = new[] { "不才 / 三无", "独立音乐人", "离线乐队" }[id - 91001], album = "我的上传", fileName = $"offline-{id}.flac", cover = "", simpleSong = new { id = 100 + id, dt = 241000, ar = Array.Empty<object>(), al = new { id = 0, name = "我的上传", picUrl = "" } } })
    });
    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
