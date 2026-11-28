// Issue #235 evidence harness - NOT product code.
//
// Drives the PRODUCTION Settings dialog (Storage tab), Config, RepairService, Housekeeper and RestServer
// with one difference from the installed app: before anything resolves a path, every AgentEyes data
// folder - LocalAppData, Videos, Pictures - is redirected into a scratch folder
// (AppDataPaths.RedirectForThisProcess, the test host's own mechanism, fail-closed if any path was
// handed out first). The recordings it cleans are FABRICATED there. The real Windows Screenshots
// folder is only LISTED (read-only) before and after, to show it is untouched.
//
// It never calls Application.Run, so App.OnStartup (tray, single-instance, the real REST port, the
// repair timer) never runs. The dialog is shown off-screen without activation; it is driven through
// its UI Automation peers, and rendered to PNG with RenderTargetBitmap.
//
// Usage: AgentEyes.Tests.exe <scratch-root> <rest-port>
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AgentEyes;
using AgentEyes.App;
using AgentEyes.Housekeeping;

internal static class Program
{
    private static string _scratch = "";
    private static string _out = "";
    private static StreamWriter? _log;
    private static int _port;
    private static int _failures;

    [STAThread]
    private static int Main(string[] args)
    {
        _scratch = Path.GetFullPath(args[0]);
        _port = int.Parse(args[1]);
        if (Directory.Exists(_scratch)) Directory.Delete(_scratch, recursive: true);
        Directory.CreateDirectory(_scratch);
        AppDataPaths.RedirectForThisProcess(Path.Combine(_scratch, "LocalAppData"), Path.Combine(_scratch, "Videos"));
        _out = Path.Combine(_scratch, "out");
        Directory.CreateDirectory(_out);
        _log = new StreamWriter(Path.Combine(_out, "harness.txt"), false, new UTF8Encoding(false)) { AutoFlush = true };

        Say($"[harness] pid={Environment.ProcessId}");
        Say($"[harness] LocalAppData root = {AppDataPaths.Root}");
        Say($"[harness] recordings root   = {RecordingPaths.Root}");
        Say($"[harness] capture default   = {CaptureService.DefaultSaveFolder()}");
        Say($"[harness] Screenshots (real, read-only) = {CaptureService.ScreenshotsKnownFolder()}");

        var app = new AgentEyes.App.App();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
        {
            try { await RunAsync(); }
            catch (Exception ex) { _failures++; Say("[harness] FATAL " + ex); }
            finally { frame.Continue = false; }
        });
        Dispatcher.PushFrame(frame);

        Say(_failures == 0 ? "[harness] RESULT: all checks PASS" : $"[harness] RESULT: {_failures} check(s) FAILED");
        _log.Dispose();
        return _failures == 0 ? 0 : 1;
    }

    // ---- the scenario -------------------------------------------------------------------------

    private static async Task RunAsync()
    {
        string configPath = Path.Combine(AppDataPaths.Root, "config.json");
        Directory.CreateDirectory(AppDataPaths.Root);

        // ---- AC11: the config upgrade -----------------------------------------------------------
        Say("");
        Say("==== AC11: config upgrade ====");
        File.WriteAllText(configPath, "{ \"HousekeepingEnabled\": true, \"HousekeepingReportOnly\": true, \"HousekeepingKeepVideoDays\": 30, \"HousekeepingPreservedOriginalDays\": 30 }");
        Say("config.json before: " + File.ReadAllText(configPath));
        var upgraded = Config.Load();
        Config.FlushPendingSave(5000);
        Say($"loaded: HousekeepingKeepVideoDays={upgraded.HousekeepingKeepVideoDays} HousekeepingReportOnly={upgraded.HousekeepingReportOnly} HousekeepingDefaultsVersion={upgraded.HousekeepingDefaultsVersion}");
        Check("AC11 30 -> 7", upgraded.HousekeepingKeepVideoDays == 7);
        Check("AC11 reportOnly -> false", upgraded.HousekeepingReportOnly == false);
        string onDisk = File.ReadAllText(configPath);
        Check("AC11 stamp written back to config.json", onDisk.Contains("\"HousekeepingDefaultsVersion\": 1") || onDisk.Contains("\"HousekeepingDefaultsVersion\":1"));
        string logLine = File.ReadAllLines(Log.CurrentFile).LastOrDefault(l => l.Contains("MigrateHousekeepingDefaults")) ?? "(none)";
        Say("log line: " + logLine);
        Check("AC11 log line present", logLine.Contains("upgraded to the issue #235 defaults"));

        File.WriteAllText(configPath, "{ \"HousekeepingReportOnly\": true, \"HousekeepingKeepVideoDays\": 45 }");
        var kept45 = Config.Load();
        Config.FlushPendingSave(5000);
        Say($"config with 45 days: loaded HousekeepingKeepVideoDays={kept45.HousekeepingKeepVideoDays}");
        Check("AC11 45 stays 45", kept45.HousekeepingKeepVideoDays == 45);

        // ---- AC1: a fresh config ---------------------------------------------------------------
        Say("");
        Say("==== AC1: Storage tab on a fresh config ====");
        File.Delete(configPath);
        var cfg = Config.Load();
        var repair = new RepairService(() => false) { HousekeepingSettings = () => cfg.HousekeepingSettings() };

        var rest = new RestServer(new RecordingService(), _port)
        {
            HousekeepingSettings = () => cfg.HousekeepingSettings(),
            HousekeepingLastReport = () => repair.LastHousekeepingReport,
            HousekeepingRunNow = () => repair.RunHousekeepingNowAsync("api"),
            HousekeepingPreviewNow = () =>
            {
                var p = cfg.HousekeepingSettings();
                p.ReportOnly = true;
                return repair.RunHousekeepingNowAsync("api-preview", p);
            },
        };
        rest.Start();

        await ShowDialogAsync(cfg, repair, async dlg =>
        {
            Say($"enable checkbox: {Field<CheckBox>(dlg, "_hkEnabled").IsChecked}");
            Say($"large-file days field: '{Field<TextBox>(dlg, "_largeDays").Text}'");
            Say($"whole-recording days field: '{Field<TextBox>(dlg, "_deleteDays").Text}'");
            Say($"keep line: '{FindByAutomationId<TextBlock>(dlg, "StorageKeepNote")?.Text}'");
            Check("AC1 checkbox checked", Field<CheckBox>(dlg, "_hkEnabled").IsChecked == true);
            Check("AC1 large-file default 7", Field<TextBox>(dlg, "_largeDays").Text == "7");
            Check("AC1 whole-recording default 365", Field<TextBox>(dlg, "_deleteDays").Text == "365");
            Check("AC1 selected tab is Storage", ((TabItem)Field<TabControl?>(dlg, "_tabs")!.SelectedItem).Header as string == "Storage");
            await WaitUntil(() => !Field<TextBlock>(dlg, "_diskUse").Text.Contains("measuring"), 10000);
            Snap(dlg, "ac1-storage-tab-defaults.png");
            dlg.Close();
        });

        // ---- AC2: change, OK, reopen, /housekeeping ---------------------------------------------
        Say("");
        Say("==== AC2: 10 and 400 persist ====");
        await ShowDialogAsync(cfg, repair, dlg =>
        {
            Field<TextBox>(dlg, "_largeDays").Text = "10";
            Field<TextBox>(dlg, "_deleteDays").Text = "400";
            Invoke(FindButton(dlg, "OK"));
            return Task.CompletedTask;
        });
        Config.FlushPendingSave(5000);
        var reread = Config.FromJson(File.ReadAllText(configPath));
        Say($"config.json after OK: HousekeepingKeepVideoDays={reread.HousekeepingKeepVideoDays} HousekeepingDeleteRecordingDays={reread.HousekeepingDeleteRecordingDays}");
        Check("AC2 saved 10", reread.HousekeepingKeepVideoDays == 10);
        Check("AC2 saved 400", reread.HousekeepingDeleteRecordingDays == 400);
        await ShowDialogAsync(Config.Load(), repair, dlg =>
        {
            Say($"reopened: '{Field<TextBox>(dlg, "_largeDays").Text}' / '{Field<TextBox>(dlg, "_deleteDays").Text}'");
            Check("AC2 reopen shows 10", Field<TextBox>(dlg, "_largeDays").Text == "10");
            Check("AC2 reopen shows 400", Field<TextBox>(dlg, "_deleteDays").Text == "400");
            Snap(dlg, "ac2-storage-tab-10-400.png");
            dlg.Close();
            return Task.CompletedTask;
        });
        cfg.HousekeepingKeepVideoDays = reread.HousekeepingKeepVideoDays;
        cfg.HousekeepingDeleteRecordingDays = reread.HousekeepingDeleteRecordingDays;
        string hk2 = await Get("/housekeeping");
        File.WriteAllText(Path.Combine(_out, "ac2-get-housekeeping.json"), hk2);
        Say("GET /housekeeping: " + Compact(hk2, 600));
        Check("AC2 /housekeeping largeFileDays 10", NoWs(hk2).Contains("\"largeFileDays\":10"));
        Check("AC2 /housekeeping deleteRecordingDays 400", NoWs(hk2).Contains("\"deleteRecordingDays\":400"));

        // ---- AC3: 7 and 5 refused --------------------------------------------------------------
        Say("");
        Say("==== AC3: whole-recording days below large-file days ====");
        string? boxText = null;
        await ShowDialogAsync(cfg, repair, async dlg =>
        {
            Field<TextBox>(dlg, "_largeDays").Text = "7";
            Field<TextBox>(dlg, "_deleteDays").Text = "5";
            boxText = await AnswerMessageBoxDuring("Storage settings", IDOK, () => Invoke(FindButton(dlg, "OK")));
            Check("AC3 dialog still open after refusal", dlg.IsVisible);
            Snap(dlg, "ac3-storage-tab-7-5-refused.png");
            dlg.Close();
        });
        Say("message box text: " + boxText);
        Check("AC3 a validation message was shown", boxText != null && boxText.Contains("cannot be deleted after 5 day(s)"));
        Config.FlushPendingSave(5000);
        var afterRefusal = Config.FromJson(File.ReadAllText(configPath));
        Say($"config.json after refusal: {afterRefusal.HousekeepingKeepVideoDays} / {afterRefusal.HousekeepingDeleteRecordingDays}");
        Check("AC3 nothing saved", afterRefusal.HousekeepingKeepVideoDays == 10 && afterRefusal.HousekeepingDeleteRecordingDays == 400);

        // ---- AC4 - AC10: fabricated recordings and captures --------------------------------------
        Say("");
        Say("==== AC4-AC10: fabricated library, defaults 7 / 365 ====");
        cfg.HousekeepingKeepVideoDays = 7;
        cfg.HousekeepingDeleteRecordingDays = 365;
        cfg.Save();

        DateTime now = DateTime.UtcNow;
        string root = RecordingPaths.Root;
        Fabricate(root, "r006-video", now.AddDays(-6));
        Fabricate(root, "r008-video", now.AddDays(-8));
        Fabricate(root, "r008-audio", now.AddDays(-8), audio: true);
        Fabricate(root, "r364-video", now.AddDays(-364));
        Fabricate(root, "r366-video", now.AddDays(-366));
        Fabricate(root, "r400-keep", now.AddDays(-400), keep: true);

        string pics = CaptureService.DefaultSaveFolder();
        Directory.CreateDirectory(pics);
        var nowLocal = DateTime.Now;
        string cap8 = CaptureService.FileNameFor(1920, 1080, nowLocal.AddDays(-8));
        string cap6 = CaptureService.FileNameFor(1280, 720, nowLocal.AddDays(-6));
        File.WriteAllBytes(Path.Combine(pics, cap8), new byte[250_000]);
        File.WriteAllBytes(Path.Combine(pics, cap6), new byte[150_000]);
        File.WriteAllBytes(Path.Combine(pics, "not-agenteyes-holiday.png"), new byte[50_000]);
        File.SetLastWriteTime(Path.Combine(pics, "not-agenteyes-holiday.png"), nowLocal.AddDays(-30));

        string screenshots = CaptureService.ScreenshotsKnownFolder();
        string shotsBefore = ListTop(screenshots);
        string libraryBefore = ListTree(root);
        string picsBefore = ListTree(pics);
        File.WriteAllText(Path.Combine(_out, "listing-1-before.txt"),
            "== recordings root ==\n" + libraryBefore + "\n== Pictures\\AgentEyes ==\n" + picsBefore + "\n== Windows Screenshots (real, top level) ==\n" + shotsBefore);

        string? previewText = null, cleanText = null, lastCleanup = null;
        string? confirmText = null;
        await ShowDialogAsync(cfg, repair, async dlg =>
        {
            Check("AC10 Storage tab starts at 7", Field<TextBox>(dlg, "_largeDays").Text == "7");
            await WaitUntil(() => !Field<TextBlock>(dlg, "_diskUse").Text.Contains("measuring"), 10000);
            Say("disk use before: " + Field<TextBlock>(dlg, "_diskUse").Text);
            Say("last clean-up before: " + Field<TextBlock>(dlg, "_lastCleanup").Text);

            Invoke(Field<Button>(dlg, "_preview"));
            await WaitUntil(() => Field<TextBox>(dlg, "_hkResult").Text.StartsWith("PREVIEW"), 20000);
            await WaitUntil(() => Field<Button>(dlg, "_preview").IsEnabled, 20000);
            previewText = Field<TextBox>(dlg, "_hkResult").Text;
            Snap(dlg, "ac10-preview.png");

            Check("AC10 preview changed nothing (recordings)", ListTree(root) == libraryBefore);
            Check("AC10 preview changed nothing (captures)", ListTree(pics) == picsBefore);

            confirmText = await AnswerMessageBoxDuring("Clean up now", IDYES, () => Invoke(Field<Button>(dlg, "_cleanNow")));
            await WaitUntil(() => Field<TextBox>(dlg, "_hkResult").Text.Contains("reclaimed"), 30000);
            await WaitUntil(() => Field<Button>(dlg, "_cleanNow").IsEnabled, 30000);
            await WaitUntil(() => !Field<TextBlock>(dlg, "_diskUse").Text.Contains("measuring"), 10000);
            cleanText = Field<TextBox>(dlg, "_hkResult").Text;
            lastCleanup = Field<TextBlock>(dlg, "_lastCleanup").Text;
            Say("disk use after: " + Field<TextBlock>(dlg, "_diskUse").Text);
            Snap(dlg, "ac10-clean-up-now.png");
            dlg.Close();
        });

        File.WriteAllText(Path.Combine(_out, "ac10-preview.txt"), previewText ?? "(none)");
        File.WriteAllText(Path.Combine(_out, "ac10-clean-up-now.txt"), cleanText ?? "(none)");
        Say("confirmation text: " + confirmText);
        Say("--- preview ---\n" + previewText);
        Say("--- clean up now ---\n" + cleanText);
        Say("last clean-up line: " + lastCleanup);

        string libraryAfter = ListTree(root);
        string picsAfter = ListTree(pics);
        string shotsAfter = ListTop(screenshots);
        File.WriteAllText(Path.Combine(_out, "listing-2-after.txt"),
            "== recordings root ==\n" + libraryAfter + "\n== Pictures\\AgentEyes ==\n" + picsAfter + "\n== Windows Screenshots (real, top level) ==\n" + shotsAfter);

        Check("AC10 preview listed the 8-day video expiry", previewText?.Contains("r008-video (8 d): ExpireRecording recording.mp4") == true);
        Check("AC10 preview listed the 366-day delete", previewText?.Contains("r366-video (366 d): DeleteRecording") == true);
        Check("AC10 preview listed the 8-day capture", previewText?.Contains(cap8) == true);
        Check("AC10 clean up reclaimed > 0 MB", lastCleanup != null && lastCleanup.Contains("reclaimed") && !lastCleanup.Contains("reclaimed 0.0 MB"));

        // AC5
        Check("AC5 6-day recording untouched", Section(libraryAfter, "r006-video") == Section(libraryBefore, "r006-video"));
        // AC4
        var r8 = Section(libraryAfter, "r008-video");
        foreach (var gone in new[] { "recording.mp4", "recording.original.mp4", "system.original.wv", "raw.mp4.ffmpeg.log", "shots/frame_001.png", "shots/frame_002.png" })
            Check($"AC4 8-day recording lost {gone}", !HasFile(r8, gone));
        foreach (var kept in new[] { "transcript.txt", "transcript.json", "transcript.en.vtt", "manifest.json", "thumb.jpg", "walkthrough.html" })
            Check($"AC4 8-day recording kept {kept}", HasFile(r8, kept));
        var m8 = Manifest.Load(Path.Combine(root, "r008-video"));
        Say($"r008-video manifest after: Title='{m8.Title}' VideoFile={m8.VideoFile ?? "null"} Transcript={m8.Transcript} Mode={m8.Mode}");
        Check("AC4 title kept in the manifest", m8.Title == "Fabricated video r008-video");
        var library = RecordingLibrary.List(500, 0, root).Items;
        var row = library.FirstOrDefault(l => Path.GetFileName(l.Dir) == "r008-video");
        Say("Library row for r008-video: " + (row == null ? "(missing)" : $"mode={row.Mode} title={row.Title} hasVideo={row.HasVideo} hasTranscript={row.HasTranscript}"));
        Check("AC4 still listed in the Library", row != null);
        var a8 = Section(libraryAfter, "r008-audio");
        Check("AC4 8-day audio recording lost audio.wav", !HasFile(a8, "audio.wav"));
        Check("AC4 8-day audio recording kept transcript.txt", HasFile(a8, "transcript.txt"));
        // AC6
        Check("AC6 366-day recording removed entirely", !Directory.Exists(Path.Combine(root, "r366-video")));
        var r364 = Section(libraryAfter, "r364-video");
        Check("AC6 364-day recording keeps transcript", HasFile(r364, "transcript.txt"));
        Check("AC6 364-day recording lost its video", !HasFile(r364, "recording.mp4"));
        // AC7
        Check("AC7 Keep at 400 days untouched", Section(libraryAfter, "r400-keep") == Section(libraryBefore, "r400-keep"));
        // AC9
        Check("AC9 8-day AgentEyes capture deleted", !File.Exists(Path.Combine(pics, cap8)));
        Check("AC9 6-day AgentEyes capture kept", File.Exists(Path.Combine(pics, cap6)));
        Check("AC9 non-AgentEyes file kept", File.Exists(Path.Combine(pics, "not-agenteyes-holiday.png")));
        Check("AC9 real Windows Screenshots folder unchanged", shotsBefore == shotsAfter);

        string hk10 = await Get("/housekeeping");
        File.WriteAllText(Path.Combine(_out, "ac10-get-housekeeping-after-clean-up.json"), PrettyJson(hk10));
        Say("GET /housekeeping after Clean up now: " + Compact(hk10, 900));
        Check("AC10 /housekeeping lastReport is the clean-up", NoWs(hk10).Contains("\"Trigger\":\"settings-cleanup\"") && NoWs(hk10).Contains("\"ReportOnly\":false"));

        // AC8: where a new capture would land
        string resolved = CaptureService.ResolveSaveFolder(cfg.CaptureSaveFolder);
        Say($"AC8 resolved capture folder (no override): {resolved}");
        Check("AC8 default capture folder is Pictures\\AgentEyes", resolved == Path.Combine(AppDataPaths.Pictures, "AgentEyes"));
        string ci = await Get("/capture-info");
        File.WriteAllText(Path.Combine(_out, "ac8-get-capture-info.json"), PrettyJson(ci));
        Say("GET /capture-info: " + ci);

        rest.Dispose();
    }

    // ---- fabrication --------------------------------------------------------------------------

    private static void Fabricate(string root, string name, DateTime createdUtc, bool keep = false, bool audio = false)
    {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        void W(string rel, int bytes)
        {
            string p = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, new byte[bytes]);
        }
        W("transcript.txt", 4_000);
        W("transcript.json", 12_000);
        W("transcript.en.vtt", 6_000);
        W("thumb.jpg", 10_000);
        if (audio)
        {
            W("audio.wav", 2_300_000);
            File.WriteAllText(Path.Combine(dir, "walkthrough.html"), "<html><audio src=\"audio.wav\"></audio></html>");
            ManifestStore.Replace(dir, new Manifest
            {
                Mode = "audio", Label = name, CreatedUtc = createdUtc.ToString("o"), Title = "Fabricated audio " + name,
                Transcript = "transcript.txt", AudioFile = "audio.wav", Walkthrough = "walkthrough.html", Keep = keep,
                Files = new List<string> { "audio.wav" },
            });
            return;
        }
        W("recording.mp4", 14_800_000);
        W("recording.original.mp4", 12_600_000);
        W("system.original.wv", 12_800_000);
        W("raw.mp4.ffmpeg.log", 41_000);
        W("shots/frame_001.png", 300_000);
        W("shots/frame_002.png", 300_000);
        W("capture.lock", 0);
        File.WriteAllText(Path.Combine(dir, "walkthrough.html"),
            "<html><img src=\"shots/frame_001.png\"/><img src=\"shots/frame_002.png\"/></html>");
        ManifestStore.Replace(dir, new Manifest
        {
            Mode = "video", Label = name, CreatedUtc = createdUtc.ToString("o"), Title = "Fabricated video " + name,
            Transcript = "transcript.txt", VideoFile = "recording.mp4", Walkthrough = "walkthrough.html", Keep = keep,
            Files = new List<string> { "recording.mp4", "recording.original.mp4", "system.original.wv" },
            OriginalFiles = new List<string> { "recording.original.mp4", "system.original.wv" },
        });
    }

    // ---- listings -----------------------------------------------------------------------------

    private static string ListTree(string root)
    {
        if (!Directory.Exists(root)) return "(missing)";
        var sb = new StringBuilder();
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
            sb.Append(Path.GetRelativePath(root, f).Replace('\\', '/')).Append("  ").Append(new FileInfo(f).Length.ToString("N0")).Append('\n');
        return sb.ToString();
    }

    private static string ListTop(string folder)
    {
        if (!Directory.Exists(folder)) return "(folder does not exist)";
        var files = Directory.GetFiles(folder);
        var newest = files.Length == 0 ? "-" : files.Max(f => File.GetLastWriteTime(f)).ToString("yyyy-MM-dd HH:mm:ss");
        long bytes = files.Sum(f => new FileInfo(f).Length);
        return $"{files.Length} file(s), {bytes:N0} bytes, newest {newest}";
    }

    private static string Section(string listing, string recording) =>
        string.Join("\n", listing.Split('\n').Where(l => l.StartsWith(recording + "/", StringComparison.Ordinal)));

    private static bool HasFile(string section, string rel) =>
        section.Split('\n').Any(l => l.Split("  ")[0].EndsWith("/" + rel, StringComparison.Ordinal));

    // ---- dialog driving -----------------------------------------------------------------------

    private static Task ShowDialogAsync(Config cfg, RepairService repair, Func<SettingsDialog, Task> drive)
    {
        var dlg = new SettingsDialog(cfg, "Storage", repair)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -4000, Top = -4000,
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        dlg.ContentRendered += async (_, _) =>
        {
            try { await drive(dlg); }
            catch (Exception ex) { _failures++; Say("[harness] dialog step FAILED " + ex); dlg.Close(); }
        };
        dlg.ShowDialog();
        return Task.CompletedTask;
    }

    private static T Field<T>(object o, string name) =>
        (T)o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(o)!;

    private static Button FindButton(DependencyObject root, string content) =>
        Descendants(root).OfType<Button>().First(b => (b.Content as string) == content);

    private static T? FindByAutomationId<T>(DependencyObject root, string id) where T : DependencyObject =>
        Descendants(root).OfType<T>().FirstOrDefault(e => System.Windows.Automation.AutomationProperties.GetAutomationId(e) == id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            yield return d;
            foreach (var child in LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>()) stack.Push(child);
        }
    }

    /// <summary>Click through the control's UI Automation Invoke pattern - the same path a UIA client uses.</summary>
    private static void Invoke(Button b)
    {
        var peer = (ButtonAutomationPeer)UIElementAutomationPeer.CreatePeerForElement(b);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)!).Invoke();
    }

    private static async Task WaitUntil(Func<bool> condition, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > ms) throw new TimeoutException("condition not met in " + ms + " ms");
            await Task.Delay(50);
        }
    }

    // ---- message boxes ------------------------------------------------------------------------

    private const int IDOK = 1, IDYES = 6;
    private const uint WM_COMMAND = 0x0111;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? cls, string title);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetDlgItemText(IntPtr h, int id, StringBuilder sb, int max);

    /// <summary>
    /// Run <paramref name="act"/>, which opens a modal message box titled <paramref name="title"/>;
    /// read its text and answer it with <paramref name="button"/> from a dispatcher timer (it runs in
    /// the message box's own nested loop). Returns the text it showed.
    /// </summary>
    private static async Task<string?> AnswerMessageBoxDuring(string title, int button, Action act)
    {
        string? text = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            IntPtr h = FindWindow("#32770", title);
            if (h == IntPtr.Zero) return;
            var sb = new StringBuilder(2048);
            GetDlgItemText(h, 0xFFFF, sb, sb.Capacity);
            text = sb.ToString();
            PostMessage(h, WM_COMMAND, (IntPtr)button, IntPtr.Zero);
            timer.Stop();
        };
        timer.Start();
        act();
        var sw = Stopwatch.StartNew();
        while (text == null && sw.ElapsedMilliseconds < 10000) await Task.Delay(50);
        timer.Stop();
        return text;
    }

    // ---- output -------------------------------------------------------------------------------

    private static void Snap(Window w, string file)
    {
        w.UpdateLayout();
        var visual = (FrameworkElement)w.Content;
        // The content's Margin offsets where it draws, so the bitmap covers margin + content + margin.
        int width = (int)Math.Ceiling(visual.ActualWidth + visual.Margin.Left + visual.Margin.Right);
        int height = (int)Math.Ceiling(visual.ActualHeight + visual.Margin.Top + visual.Margin.Bottom);
        var bmp = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen()) dc.DrawRectangle(w.Background, null, new Rect(0, 0, width, height));
        bmp.Render(bg);
        bmp.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(Path.Combine(_out, file));
        enc.Save(fs);
        Say($"[snap] {file} ({width}x{height})");
    }

    private static async Task<string> Get(string path)
    {
        using var http = new HttpClient();
        return await http.GetStringAsync($"http://127.0.0.1:{_port}{path}");
    }

    private static string PrettyJson(string json) =>
        JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement, new JsonSerializerOptions { WriteIndented = true });

    private static string NoWs(string s) => new string(s.Where(c => !char.IsWhiteSpace(c)).ToArray());

    private static string Compact(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "...";

    private static void Check(string what, bool ok)
    {
        if (!ok) _failures++;
        Say((ok ? "[PASS] " : "[FAIL] ") + what);
    }

    private static void Say(string line)
    {
        Console.WriteLine(line);
        _log?.WriteLine(line);
    }
}
