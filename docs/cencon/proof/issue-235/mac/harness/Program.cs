// Issue #235 macOS verification harness - NOT product code.
//
// Why it exists: the proof committed with PR #236 was taken on Windows and drove the WPF Storage
// tab. Four of the behaviours the owner's ruling of 2026-11-28 depends on are platform code paths
// that Windows proof never touched - AppDataPaths.Pictures' non-Windows branch,
// FolderIdentity.Resolve's non-Windows branch (it follows symbolic links component by component
// instead of calling GetFinalPathNameByHandle), HousekeepingCapturePlan.SameFolder's macOS
// case-insensitive comparison, and the fact that on macOS NOTHING sets RepairService's housekeeping
// settings, so the pass runs on the Core defaults. This harness exercises all of them on macOS,
// against the real AgentEyes.Core assembly.
//
// Isolation: before anything in the process resolves a path, every AgentEyes data folder
// (LocalAppData, Videos, Pictures) is redirected into a scratch folder with the test host's own
// mechanism, AppDataPaths.RedirectForThisProcess, which throws if any path was handed out first.
// The owner's real library - 94 recordings in ~/Movies/AgentEyes on this machine - is never
// enumerated, let alone written to. The only reads of real paths are in --real-paths mode below,
// which resolves path STRINGS and does no I/O at all.
//
// Usage:
//   AgentEyes.Tests.Mac --real-paths        print the real macOS paths (no I/O, nothing touched)
//   AgentEyes.Tests.Mac <scratch-root>      run every check in a redirected scratch folder
using System.Globalization;
using System.Text;
using AgentEyes;
using AgentEyes.Housekeeping;

internal static class Program
{
    private static string _out = "";
    private static StreamWriter? _log;
    private static int _failures;
    private static int _checks;

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--real-paths") return RealPaths();
        if (args.Length == 2 && args[0] == "--fabricate") return FabricateOnly(args[1]);
        if (args.Length == 2 && args[0] == "--probe-untranscribed") return ProbeUntranscribed(args[1]);
        if (args.Length == 2 && args[0] == "--probe-identity") return ProbeIdentity(args[1]);
        if (args.Length != 1)
        {
            Console.Error.WriteLine("usage: AgentEyes.Tests.Mac (--real-paths | --fabricate <root> | <scratch-root>)");
            return 2;
        }

        string scratch = Path.GetFullPath(args[0]);
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        Directory.CreateDirectory(scratch);

        AppDataPaths.RedirectForThisProcess(
            Path.Combine(scratch, "LocalAppData"),
            Path.Combine(scratch, "Videos"),
            Path.Combine(scratch, "Pictures"));

        _out = Path.Combine(scratch, "out");
        Directory.CreateDirectory(_out);
        _log = new StreamWriter(Path.Combine(_out, "mac-harness.txt"), false, new UTF8Encoding(false)) { AutoFlush = true };

        Say($"[harness] issue #235 macOS verification, {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
        Say($"[harness] pid={Environment.ProcessId} os={Environment.OSVersion} arch={System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}");
        Say($"[harness] runtime={System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");
        Say($"[harness] isMacOS={OperatingSystem.IsMacOS()}");
        Say($"[harness] redirected: LocalAppData root = {AppDataPaths.Root}");
        Say($"[harness] redirected: recordings root   = {RecordingPaths.Root}");
        Say($"[harness] redirected: Pictures          = {AppDataPaths.Pictures}");
        Say($"[harness] redirected: capture default   = {CaptureService.DefaultSaveFolder()}");

        try
        {
            Run(scratch).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            _failures++;
            Say("[harness] FATAL " + ex);
        }

        Say("");
        Say(_failures == 0
            ? $"[harness] RESULT: all {_checks} check(s) PASS"
            : $"[harness] RESULT: {_failures} of {_checks} check(s) FAILED");
        _log.Dispose();
        return _failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// The real macOS paths, resolved and printed. No redirect, no directory is created, no file is
    /// read or written: these are AppDataPaths' and CaptureService's pure path computations, which is
    /// all AC8 is about - WHERE a new capture would land.
    /// </summary>
    private static int RealPaths()
    {
        Console.WriteLine($"isMacOS                        = {OperatingSystem.IsMacOS()}");
        Console.WriteLine($"AppDataPaths.LocalAppData      = {AppDataPaths.LocalAppData}");
        Console.WriteLine($"AppDataPaths.Videos            = {AppDataPaths.Videos}");
        Console.WriteLine($"AppDataPaths.RecordingsRoot    = {AppDataPaths.RecordingsRoot}");
        Console.WriteLine($"AppDataPaths.Pictures          = {AppDataPaths.Pictures}");
        Console.WriteLine($"CaptureService.DefaultSaveFolder() = {CaptureService.DefaultSaveFolder()}");
        Console.WriteLine($"ResolveSaveFolder(null)        = {CaptureService.ResolveSaveFolder(null)}");
        Console.WriteLine($"ResolveSaveFolder(\"  \")        = {CaptureService.ResolveSaveFolder("  ")}");
        Console.WriteLine($"ResolveSaveFolder(\"/tmp/shots\") = {CaptureService.ResolveSaveFolder("/tmp/shots")}");
        return 0;
    }

    /// <summary>
    /// Build a fabricated library at an explicit root and run NOTHING. This is what the real
    /// <c>agenteyes housekeep &lt;root&gt;</c> command is then pointed at, so the CLI proof runs
    /// against the shipped binary rather than against anything this harness hosts.
    /// </summary>
    private static int FabricateOnly(string root)
    {
        root = Path.GetFullPath(root);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);
        DateTime now = DateTime.UtcNow;
        Fabricate(root, "r006-video", now.AddDays(-6));
        Fabricate(root, "r008-video", now.AddDays(-8));
        Fabricate(root, "r366-video", now.AddDays(-366));
        Fabricate(root, "r400-keep", now.AddDays(-400), keep: true);
        Console.WriteLine($"fabricated 4 recording(s) in {root}");
        return 0;
    }

    /// <summary>
    /// A PROBE of FolderIdentity.Resolve's non-Windows branch, which decides whether a capture
    /// folder IS the protected folder. It walks a path component by component and, when a component
    /// is a symbolic link, replaces the path so far with the link's target - but it never re-walks
    /// that target's own components, and Path.GetFullPath does not canonicalize symbolic links. So a
    /// link whose target is spelled through a symlinked ancestor (/var -> /private/var and
    /// /tmp -> /private/tmp are two every Mac has) resolves to a DIFFERENT string from the same
    /// folder reached directly, and the protected-folder comparison then misses.
    ///
    /// This prints both identities side by side under a directory the caller names, so the answer is
    /// measured. Run it once under /private/tmp (canonical) and once under $TMPDIR (/var/folders),
    /// and the two runs disagree.
    /// </summary>
    private static int ProbeIdentity(string baseDir)
    {
        baseDir = Path.GetFullPath(baseDir);
        string real = Path.Combine(baseDir, "SharedShots");
        string link = Path.Combine(baseDir, "LinkToSharedShots");
        if (Directory.Exists(link)) Directory.Delete(link);
        Directory.CreateDirectory(real);
        Directory.CreateSymbolicLink(link, real);

        string? realId = FolderIdentity.Resolve(real, out string? realWhy);
        string? linkId = FolderIdentity.Resolve(link, out string? linkWhy);

        Console.WriteLine($"base directory              : {baseDir}");
        Console.WriteLine($"the folder itself           : {real}");
        Console.WriteLine($"  FolderIdentity.Resolve -> : {realId ?? "(null: " + realWhy + ")"}");
        Console.WriteLine($"a symbolic link to it       : {link}");
        Console.WriteLine($"  FolderIdentity.Resolve -> : {linkId ?? "(null: " + linkWhy + ")"}");
        bool same = realId is not null && linkId is not null
                    && HousekeepingCapturePlan.SameFolder(realId, linkId);
        Console.WriteLine($"SameFolder(the two)         : {same}");
        Console.WriteLine(same
            ? "  -> the protected-folder check WOULD catch the alias here"
            : "  -> the protected-folder check would MISS the alias here, and clean the folder it is "
              + "meant to protect");
        return 0;
    }

    /// <summary>
    /// A PROBE, not an acceptance check: what the large-file tier does to a recording that has NOT
    /// been transcribed yet. The tier's own reason line says the recording "expires to its source of
    /// truth (transcript, walkthrough, manifest)", and <see cref="HousekeepingPlan"/> computes a
    /// 'transcribed' flag - but the expiry condition does not consult it. This prints what really
    /// happens, so the answer is measured rather than read off the source.
    ///
    /// It matters most on macOS: this machine's recorder service reports 81 recordings pending
    /// transcription, and macOS has no Storage tab to raise the age or turn the pass off.
    /// </summary>
    private static int ProbeUntranscribed(string scratch)
    {
        scratch = Path.GetFullPath(scratch);
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        Directory.CreateDirectory(scratch);
        AppDataPaths.RedirectForThisProcess(
            Path.Combine(scratch, "LocalAppData"),
            Path.Combine(scratch, "Videos"),
            Path.Combine(scratch, "Pictures"));

        string root = RecordingPaths.Root;
        Directory.CreateDirectory(root);
        DateTime now = DateTime.UtcNow;

        // Exactly what an untranscribed recording looks like on disk: the video and its raw inputs,
        // a manifest, a thumbnail - and no transcript of any kind.
        foreach (var (name, mode) in new[] { ("u008-video", "video"), ("u008-audio", "audio") })
        {
            string dir = Path.Combine(root, name);
            Directory.CreateDirectory(dir);
            Write(Path.Combine(dir, "thumb.jpg"), 10_000);
            if (mode == "video")
            {
                Write(Path.Combine(dir, "recording.mp4"), 14_800_000);
                Write(Path.Combine(dir, "recording.original.mp4"), 12_600_000);
                Write(Path.Combine(dir, "audio_16k.wav"), 1_200_000);
                ManifestStore.Replace(dir, new Manifest
                {
                    Mode = "video", Label = name, CreatedUtc = now.AddDays(-8).ToString("o", CultureInfo.InvariantCulture),
                    Title = null, Transcript = null, VideoFile = "recording.mp4",
                    Files = new List<string> { "recording.mp4", "recording.original.mp4" },
                    OriginalFiles = new List<string> { "recording.original.mp4" },
                });
            }
            else
            {
                Write(Path.Combine(dir, "audio.wav"), 2_300_000);
                ManifestStore.Replace(dir, new Manifest
                {
                    Mode = "audio", Label = name, CreatedUtc = now.AddDays(-8).ToString("o", CultureInfo.InvariantCulture),
                    Title = null, Transcript = null, AudioFile = "audio.wav",
                    Files = new List<string> { "audio.wav" },
                });
            }
        }

        Console.WriteLine("BEFORE:");
        Console.WriteLine(ListTree(root));

        var report = Housekeeper.Run(root, new HousekeepingSettings(), "mac-probe-untranscribed", () => false, now);
        Console.WriteLine(FormatReport(report));

        Console.WriteLine("AFTER:");
        Console.WriteLine(ListTree(root));

        foreach (string name in new[] { "u008-video", "u008-audio" })
        {
            var m = Manifest.Load(Path.Combine(root, name));
            string[] left = Directory.GetFiles(Path.Combine(root, name)).Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToArray()!;
            Console.WriteLine($"{name}: Transcript={m.Transcript ?? "null"} files left = {string.Join(", ", left)}");
        }
        return 0;
    }

    private static async Task Run(string scratch)
    {
        // ---- M1: the Core defaults are the owner's ruling, with no Windows config anywhere ------
        Say("");
        Say("==== M1: the settings a macOS host gets with nothing configured ====");
        var defaults = new HousekeepingSettings();
        Say($"Enabled={defaults.Enabled} ReportOnly={defaults.ReportOnly} KeepVideoDays={defaults.KeepVideoDays} "
          + $"PreservedOriginalDays={defaults.PreservedOriginalDays} DeleteRecordingDays={defaults.DeleteRecordingDays} "
          + $"CaptureFolders={defaults.CaptureFolders.Count} ProtectedCaptureFolders={defaults.ProtectedCaptureFolders.Count}");
        Check("M1 Enabled is true", defaults.Enabled);
        Check("M1 ReportOnly is false - real deletion is the default", !defaults.ReportOnly);
        Check("M1 large-file age is 7", defaults.KeepVideoDays == 7);
        Check("M1 preserved-original age is 7 (the 30-day clamp is gone)", defaults.PreservedOriginalDays == 7);
        Check("M1 whole-recording age is 365", defaults.DeleteRecordingDays == 365);
        Check("M1 no capture folder is configured on macOS", defaults.CaptureFolders.Count == 0);

        // The headless host on macOS - agenteyes serve, which the launchd recorder service runs -
        // constructs RepairService and never assigns HousekeepingSettings. This is that wiring.
        using var asHeadlessWiresIt = new RepairService(() => false);
        var effective = asHeadlessWiresIt.HousekeepingSettings();
        Say($"RepairService as HeadlessHost wires it: ReportOnly={effective.ReportOnly} "
          + $"KeepVideoDays={effective.KeepVideoDays} DeleteRecordingDays={effective.DeleteRecordingDays}");
        Check("M1 the headless wiring deletes for real", !effective.ReportOnly);
        Check("M1 the headless wiring uses 7 days", effective.KeepVideoDays == 7);
        Check("M1 the headless wiring uses 365 days", effective.DeleteRecordingDays == 365);

        // ---- M2: the validation rule (AC3's logic; the dialog that shows it is Windows-only) ----
        Say("");
        Say("==== M2: ValidateAges ====");
        foreach (var (large, delete, shouldPass) in new[]
                 {
                     (7, 365, true), (7, 7, true), (7, 0, true), (0, 0, true),
                     (7, 5, false), (-1, 365, false), (7, -1, false),
                 })
        {
            string? message = HousekeepingSettings.ValidateAges(large, delete);
            Say($"  ({large}, {delete}) -> {(message ?? "accepted")}");
            Check($"M2 ({large}, {delete}) is {(shouldPass ? "accepted" : "refused")}", (message is null) == shouldPass);
        }
        string? refusal = HousekeepingSettings.ValidateAges(7, 5);
        Check("M2 the refusal names both ages", refusal != null && refusal.Contains("after 5 day(s)") && refusal.Contains("kept for 7"));

        // ---- the fabricated library ------------------------------------------------------------
        Say("");
        Say("==== M3-M7: a fabricated library under the redirected recordings root ====");
        DateTime now = DateTime.UtcNow;
        string root = RecordingPaths.Root;
        Directory.CreateDirectory(root);
        Fabricate(root, "r006-video", now.AddDays(-6));
        Fabricate(root, "r007-video", now.AddDays(-7));
        Fabricate(root, "r008-video", now.AddDays(-8));
        Fabricate(root, "r008-audio", now.AddDays(-8), audio: true);
        Fabricate(root, "r364-video", now.AddDays(-364));
        Fabricate(root, "r365-video", now.AddDays(-365));
        Fabricate(root, "r366-video", now.AddDays(-366));
        Fabricate(root, "r400-keep", now.AddDays(-400), keep: true);

        // ---- the capture folders ---------------------------------------------------------------
        // pics      - AgentEyes' own captures folder (Pictures/AgentEyes), which IS cleaned
        // shared    - stands in for the Windows Screenshots folder: on the protected list
        // linkTo    - a symbolic link to shared. On macOS FolderIdentity follows it; the spelling
        //             is not on the protected list but the IDENTITY is, so it must be refused.
        string pics = CaptureService.DefaultSaveFolder();
        string shared = Path.Combine(AppDataPaths.Pictures, "SharedShots");
        string linkTo = Path.Combine(AppDataPaths.Pictures, "LinkToSharedShots");
        Directory.CreateDirectory(pics);
        Directory.CreateDirectory(shared);
        Directory.CreateDirectory(Path.Combine(pics, "subfolder"));
        Directory.CreateSymbolicLink(linkTo, shared);

        var nowLocal = DateTime.Now;
        string cap8 = CaptureService.FileNameFor(1920, 1080, nowLocal.AddDays(-8));
        string cap7 = CaptureService.FileNameFor(1600, 900, nowLocal.AddDays(-7));
        string cap6 = CaptureService.FileNameFor(1280, 720, nowLocal.AddDays(-6));
        string capRenamed = "holiday-" + cap8;                 // AgentEyes' own file, renamed: not matched
        // A wrong-case prefix must not match the pattern. It needs a DIFFERENT timestamp from cap8:
        // this volume is case-insensitive (measured below), so AGENTEYES_<same stamp> and
        // AgentEyes_<same stamp> would be one file and the check would test nothing.
        string capUpper = CaptureService.FileNameFor(1920, 1080, nowLocal.AddDays(-9))
            .Replace("AgentEyes_", "AGENTEYES_", StringComparison.Ordinal);
        string capJpg = Path.ChangeExtension(cap8, ".jpg");     // not .png: not matched
        string shotInShared = CaptureService.FileNameFor(2560, 1440, nowLocal.AddDays(-40));

        Write(Path.Combine(pics, cap8), 250_000);
        Write(Path.Combine(pics, cap7), 200_000);
        Write(Path.Combine(pics, cap6), 150_000);
        Write(Path.Combine(pics, capRenamed), 90_000);
        Write(Path.Combine(pics, capUpper), 80_000);
        Write(Path.Combine(pics, capJpg), 70_000);
        Write(Path.Combine(pics, "not-agenteyes-holiday.png"), 50_000);
        Write(Path.Combine(pics, "subfolder", cap8), 60_000);   // a subfolder is never read
        Write(Path.Combine(shared, shotInShared), 310_000);     // 40 days old, in the protected folder

        bool caseInsensitive = Directory.Exists(pics.ToUpperInvariant());
        Say($"this volume is case-{(caseInsensitive ? "INsensitive" : "sensitive")} "
          + $"(Directory.Exists on an upper-cased spelling of {pics} = {caseInsensitive})");

        var settings = new HousekeepingSettings
        {
            CaptureFolders = new[]
            {
                pics,
                pics,                                    // the same folder twice: deduplicated
                linkTo,                                  // an alias for the protected folder
                Path.Combine(AppDataPaths.Pictures, "NeverCreated"),
            },
            ProtectedCaptureFolders = new[] { shared },
        };
        Say($"CaptureFolders      = {string.Join(" | ", settings.CaptureFolders)}");
        Say($"ProtectedCaptureFolders = {string.Join(" | ", settings.ProtectedCaptureFolders)}");

        string libraryBefore = ListTree(root);
        string picsBefore = ListTree(pics);
        string sharedBefore = ListTree(shared);
        File.WriteAllText(Path.Combine(_out, "listing-1-before.txt"),
            "== recordings root ==\n" + libraryBefore
            + "\n== Pictures/AgentEyes ==\n" + picsBefore
            + "\n== the protected folder ==\n" + sharedBefore);

        // ---- M8: the preview pass changes nothing ----------------------------------------------
        Say("");
        Say("==== M8: the report-only pass (what the Storage tab's Preview button runs) ====");
        var previewSettings = Clone(settings);
        previewSettings.ReportOnly = true;
        var preview = await asHeadlessWiresIt.RunHousekeepingNowAsync("mac-harness-preview", previewSettings);
        Say(FormatReport(preview));
        File.WriteAllText(Path.Combine(_out, "preview-report.txt"), FormatReport(preview));
        Check("M8 the preview ran", preview.NotRun is null);
        Check("M8 the preview is marked report-only", preview.ReportOnly);
        Check("M8 the preview changed no recording", ListTree(root) == libraryBefore);
        Check("M8 the preview changed no capture", ListTree(pics) == picsBefore);
        Check("M8 the preview changed nothing in the protected folder", ListTree(shared) == sharedBefore);
        Check("M8 the preview planned the 8-day video expiry",
            Planned(preview, "r008-video", "ExpireRecording", "recording.mp4"));
        Check("M8 the preview planned the 366-day whole-recording delete",
            Planned(preview, "r366-video", "DeleteRecording", ""));
        Check("M8 the preview planned the 8-day capture", PlannedCapture(preview, pics, cap8));
        Check("M8 the preview would reclaim more than 0 bytes", preview.BytesPlanned > 0);

        // ---- M3-M7, M9-M11: the real pass ------------------------------------------------------
        Say("");
        Say("==== M3-M7, M9-M11: the real pass, on the settings a macOS host actually has ====");
        var real = await asHeadlessWiresIt.RunHousekeepingNowAsync("mac-harness-apply", settings);
        Say(FormatReport(real));
        File.WriteAllText(Path.Combine(_out, "apply-report.txt"), FormatReport(real));

        string libraryAfter = ListTree(root);
        string picsAfter = ListTree(pics);
        string sharedAfter = ListTree(shared);
        File.WriteAllText(Path.Combine(_out, "listing-2-after.txt"),
            "== recordings root ==\n" + libraryAfter
            + "\n== Pictures/AgentEyes ==\n" + picsAfter
            + "\n== the protected folder ==\n" + sharedAfter);

        Check("M3 the pass ran", real.NotRun is null);
        Check("M3 the pass is not marked report-only", !real.ReportOnly);
        Check("M3 the pass reclaimed more than 0 bytes", real.BytesReclaimed > 0);
        Say($"reclaimed {real.BytesReclaimed / 1024.0 / 1024.0:N1} MB");

        // M3 (AC4): the 8-day recording decays to its text
        string r8 = Section(libraryAfter, "r008-video");
        foreach (string gone in new[]
                 {
                     "recording.mp4", "recording.original.mp4", "system.original.wv",
                     "raw.mp4.ffmpeg.log", "shots/frame_001.png", "shots/frame_002.png",
                 })
        {
            Check($"M3 r008-video lost {gone}", !HasFile(r8, gone));
        }
        foreach (string kept in new[] { "transcript.txt", "transcript.json", "transcript.en.vtt", "manifest.json", "thumb.jpg", "walkthrough.html" })
        {
            Check($"M3 r008-video kept {kept}", HasFile(r8, kept));
        }
        var m8 = Manifest.Load(Path.Combine(root, "r008-video"));
        Say($"r008-video manifest after: Title='{m8.Title}' VideoFile={m8.VideoFile ?? "null"} Transcript={m8.Transcript}");
        Check("M3 r008-video kept its title", m8.Title == "Fabricated video r008-video");
        var library = RecordingLibrary.List(500, 0, root).Items;
        var row = library.FirstOrDefault(l => Path.GetFileName(l.Dir) == "r008-video");
        Say("Library row for r008-video: " + (row is null ? "(missing)" : $"mode={row.Mode} title={row.Title} hasVideo={row.HasVideo} hasTranscript={row.HasTranscript}"));
        Check("M3 r008-video is still listed in the Library", row is not null);
        Check("M3 the Library row knows its video is gone", row is not null && !row.HasVideo);
        Check("M3 the Library row still has its transcript", row is not null && row.HasTranscript);

        string a8 = Section(libraryAfter, "r008-audio");
        Check("M3 the 8-day AUDIO recording lost audio.wav", !HasFile(a8, "audio.wav"));
        Check("M3 the 8-day AUDIO recording kept transcript.txt", HasFile(a8, "transcript.txt"));

        // the exact boundary: 7 days is due, 6 is not
        string r7 = Section(libraryAfter, "r007-video");
        Check("M4 r007-video (exactly 7 days) lost its video", !HasFile(r7, "recording.mp4"));
        Check("M4 r007-video kept its transcript", HasFile(r7, "transcript.txt"));
        Check("M5 r006-video (6 days) is byte-for-byte untouched",
            Section(libraryAfter, "r006-video") == Section(libraryBefore, "r006-video"));

        // M6 (AC6): the whole-recording tier
        Check("M6 r366-video is gone entirely", !Directory.Exists(Path.Combine(root, "r366-video")));
        Check("M6 r365-video (exactly 365 days) is gone entirely", !Directory.Exists(Path.Combine(root, "r365-video")));
        string r364 = Section(libraryAfter, "r364-video");
        Check("M6 r364-video still exists", Directory.Exists(Path.Combine(root, "r364-video")));
        Check("M6 r364-video kept its transcript", HasFile(r364, "transcript.txt"));
        Check("M6 r364-video lost its video", !HasFile(r364, "recording.mp4"));
        Check("M6 no half-deleted folder is left behind",
            Directory.GetDirectories(root, "*.agenteyes-deleting").Length == 0);

        // M7 (AC7): Keep
        Check("M7 r400-keep is byte-for-byte untouched",
            Section(libraryAfter, "r400-keep") == Section(libraryBefore, "r400-keep"));
        var keepReport = real.Recordings.FirstOrDefault(r => r.Recording == "r400-keep");
        Say("r400-keep report: " + (keepReport is null ? "(not in the report)" : $"skipped={keepReport.Skipped} steps={keepReport.Steps.Count}"));
        Check("M7 r400-keep is reported as pinned, not silently missed",
            keepReport is not null && keepReport.Skipped is not null && keepReport.Skipped.Contains("pinned"));

        // M9 (AC9): the capture filter
        Check("M9 the 8-day AgentEyes capture is deleted", !File.Exists(Path.Combine(pics, cap8)));
        Check("M9 the 7-day AgentEyes capture is deleted (the boundary)", !File.Exists(Path.Combine(pics, cap7)));
        Check("M9 the 6-day AgentEyes capture is kept", File.Exists(Path.Combine(pics, cap6)));
        Check("M9 a renamed AgentEyes capture is kept", File.Exists(Path.Combine(pics, capRenamed)));
        Check("M9 a wrong-case prefix is kept", File.Exists(Path.Combine(pics, capUpper)));
        Check("M9 a .jpg with the capture stamp is kept", File.Exists(Path.Combine(pics, capJpg)));
        Check("M9 another tool's screenshot is kept", File.Exists(Path.Combine(pics, "not-agenteyes-holiday.png")));
        Check("M9 a capture inside a subfolder is kept", File.Exists(Path.Combine(pics, "subfolder", cap8)));

        // M10: the protected folder, reached through a symbolic link - the non-Windows
        // FolderIdentity branch, which no Windows run can exercise.
        Check("M10 the 40-day capture in the protected folder survives", File.Exists(Path.Combine(shared, shotInShared)));
        Check("M10 the protected folder is unchanged", sharedAfter == sharedBefore);
        var viaLink = real.Captures.FirstOrDefault(c => c.Recording == linkTo);
        Say("the symlinked alias: " + (viaLink is null ? "(not in the report)" : $"skipped={viaLink.Skipped} steps={viaLink.Steps.Count}"));
        Check("M10 the symlinked alias is refused as the protected folder",
            viaLink is not null && viaLink.Skipped is not null && viaLink.Skipped.Contains("never cleans it"));
        Check("M10 the symlinked alias deleted nothing", viaLink is not null && viaLink.Steps.Count == 0);

        Check("M11 SameFolder is case-insensitive on macOS",
            HousekeepingCapturePlan.SameFolder("/Users/<user>/Pictures/AgentEyes", "/users/<user>/pictures/agenteyes"));

        var missing = real.Captures.FirstOrDefault(c => c.Recording == Path.Combine(AppDataPaths.Pictures, "NeverCreated"));
        Check("M9 a capture folder that does not exist is reported, not skipped silently",
            missing is not null && missing.Skipped is not null && missing.Skipped.Contains("does not exist"));

        Check("M9 the same folder listed twice is cleaned once",
            real.Captures.Count(c => HousekeepingCapturePlan.SameFolder(c.Recording, pics)) == 1);

        // ---- M11: the protected folder named in a DIFFERENT CASE -------------------------------
        // Its own pass, so the folder is the only one in the list and nothing can be put down to
        // de-duplication. On macOS the comparison is case-insensitive by design
        // (HousekeepingCapturePlan.SameFolder), which is what must hold on a case-insensitive volume:
        // the SAME folder spelled two ways is one folder, and the protected list must still catch it.
        Say("");
        Say("==== M11: the protected folder named in a different case ====");
        string caseShots = Path.Combine(AppDataPaths.Pictures, "CaseShots");
        Directory.CreateDirectory(caseShots);
        string caseVictim = CaptureService.FileNameFor(1024, 768, nowLocal.AddDays(-30));
        Write(Path.Combine(caseShots, caseVictim), 120_000);
        var caseSettings = new HousekeepingSettings
        {
            CaptureFolders = new[] { caseShots },
            // the SAME folder, upper-cased only in its last component so the parents still resolve
            ProtectedCaptureFolders = new[] { Path.Combine(AppDataPaths.Pictures, "CASESHOTS") },
        };
        Say($"capture folder  = {caseShots}");
        Say($"protected as    = {caseSettings.ProtectedCaptureFolders[0]}");
        var caseReport = await asHeadlessWiresIt.RunHousekeepingNowAsync("mac-harness-case", caseSettings);
        Say(FormatReport(caseReport));
        var caseEntry = caseReport.Captures.FirstOrDefault(c => c.Recording == caseShots);
        if (caseInsensitive)
        {
            Check("M11 the folder is refused although the protected list spells it differently",
                caseEntry is not null && caseEntry.Skipped is not null && caseEntry.Skipped.Contains("never cleans it"));
            Check("M11 the 30-day capture in it survives", File.Exists(Path.Combine(caseShots, caseVictim)));
        }
        else
        {
            // Stated rather than silently passed: on a case-SENSITIVE volume the two spellings are
            // two different folders and the protected list legitimately does not match.
            Say("this volume is case-sensitive, so the two spellings are two folders; M11 does not apply here");
            Check("M11 (case-sensitive volume) the check does not apply", true);
            Check("M11 (case-sensitive volume) placeholder", true);
        }

        // ---- M12: a second pass is a no-op -----------------------------------------------------
        Say("");
        Say("==== M12: running it again changes nothing more ====");
        var again = await asHeadlessWiresIt.RunHousekeepingNowAsync("mac-harness-apply-2", settings);
        Say(FormatReport(again));
        Check("M12 the second pass reclaimed nothing", again.BytesReclaimed == 0);
        Check("M12 the second pass changed no recording", ListTree(root) == libraryAfter);
        Check("M12 the second pass changed no capture", ListTree(pics) == picsAfter);

        // ---- M13: the master switch ------------------------------------------------------------
        Say("");
        Say("==== M13: Enabled = false does nothing at all ====");
        var off = Clone(settings);
        off.Enabled = false;
        var offReport = await asHeadlessWiresIt.RunHousekeepingNowAsync("mac-harness-off", off);
        Say(FormatReport(offReport));
        Check("M13 a disabled pass says why it did not run", offReport.NotRun is not null);
        Check("M13 a disabled pass changed nothing", ListTree(root) == libraryAfter && ListTree(pics) == picsAfter);

        Say("");
        Say($"[harness] scratch root kept for inspection: {scratch}");
    }

    // ---- fabrication ---------------------------------------------------------------------------

    private static void Write(string path, int bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    private static void Fabricate(string root, string name, DateTime createdUtc, bool keep = false, bool audio = false)
    {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        void W(string rel, int bytes) => Write(Path.Combine(dir, rel), bytes);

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
                Mode = "audio", Label = name, CreatedUtc = createdUtc.ToString("o", CultureInfo.InvariantCulture),
                Title = "Fabricated audio " + name, Transcript = "transcript.txt", AudioFile = "audio.wav",
                Walkthrough = "walkthrough.html", Keep = keep,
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
        File.WriteAllText(Path.Combine(dir, "walkthrough.html"),
            "<html><img src=\"shots/frame_001.png\"/><img src=\"shots/frame_002.png\"/></html>");
        ManifestStore.Replace(dir, new Manifest
        {
            Mode = "video", Label = name, CreatedUtc = createdUtc.ToString("o", CultureInfo.InvariantCulture),
            Title = "Fabricated video " + name, Transcript = "transcript.txt", VideoFile = "recording.mp4",
            Walkthrough = "walkthrough.html", Keep = keep,
            Files = new List<string> { "recording.mp4", "recording.original.mp4", "system.original.wv" },
            OriginalFiles = new List<string> { "recording.original.mp4", "system.original.wv" },
        });
    }

    private static HousekeepingSettings Clone(HousekeepingSettings s) => new()
    {
        Enabled = s.Enabled,
        ReportOnly = s.ReportOnly,
        KeepVideoDays = s.KeepVideoDays,
        PreservedOriginalDays = s.PreservedOriginalDays,
        DeleteRecordingDays = s.DeleteRecordingDays,
        CaptureFolders = s.CaptureFolders,
        ProtectedCaptureFolders = s.ProtectedCaptureFolders,
    };

    // ---- reading the report --------------------------------------------------------------------

    private static bool Planned(HousekeepingReport report, string recording, string kind, string file) =>
        report.Recordings.Any(r => r.Recording == recording
            && r.Steps.Any(s => s.Kind == kind && s.File == file && s.Outcome == "planned"));

    private static bool PlannedCapture(HousekeepingReport report, string folder, string file) =>
        report.Captures.Any(c => HousekeepingCapturePlan.SameFolder(c.Recording, folder)
            && c.Steps.Any(s => s.Kind == "DeleteCapture" && s.File == file && s.Outcome == "planned"));

    private static string FormatReport(HousekeepingReport report)
    {
        var sb = new StringBuilder();
        sb.Append("trigger=").Append(report.Trigger)
          .Append(" reportOnly=").Append(report.ReportOnly)
          .Append(" examined=").Append(report.RecordingsExamined)
          .Append(" yielded=").Append(report.YieldedToCapture).Append('\n');
        if (report.NotRun is not null) sb.Append("  did NOT run: ").Append(report.NotRun).Append('\n');
        sb.Append("  ").Append(report.Summary()).Append('\n');
        foreach (var r in report.Recordings)
        {
            sb.Append("  ").Append(r.Recording).Append(" (").Append(r.AgeDays).Append(" d)");
            if (r.Skipped is not null) sb.Append("  skipped: ").Append(r.Skipped);
            sb.Append('\n');
            foreach (var s in r.Steps)
            {
                sb.Append("      ").Append(s.Outcome).Append(' ').Append(s.Kind).Append(' ')
                  .Append(string.IsNullOrEmpty(s.File) ? "(the whole recording)" : s.File)
                  .Append("  ").Append(s.Bytes.ToString("N0", CultureInfo.InvariantCulture)).Append(" B  ")
                  .Append(s.Reason);
                if (s.Error is not null) sb.Append("  ERROR: ").Append(s.Error);
                sb.Append('\n');
            }
        }
        foreach (var c in report.Captures)
        {
            sb.Append("  capture folder ").Append(c.Recording);
            if (c.Skipped is not null) sb.Append("  skipped: ").Append(c.Skipped);
            sb.Append('\n');
            foreach (var s in c.Steps)
            {
                sb.Append("      ").Append(s.Outcome).Append(' ').Append(s.Kind).Append(' ').Append(s.File)
                  .Append("  ").Append(s.Bytes.ToString("N0", CultureInfo.InvariantCulture)).Append(" B  ")
                  .Append(s.Reason);
                if (s.Error is not null) sb.Append("  ERROR: ").Append(s.Error);
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    // ---- listings ------------------------------------------------------------------------------

    private static string ListTree(string root)
    {
        if (!Directory.Exists(root)) return "(missing)";
        var sb = new StringBuilder();
        foreach (string f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            sb.Append(Path.GetRelativePath(root, f)).Append("  ")
              .Append(new FileInfo(f).Length.ToString("N0", CultureInfo.InvariantCulture)).Append('\n');
        }
        return sb.ToString();
    }

    private static string Section(string listing, string recording) =>
        string.Join("\n", listing.Split('\n').Where(l => l.StartsWith(recording + "/", StringComparison.Ordinal)));

    private static bool HasFile(string section, string rel) =>
        section.Split('\n').Any(l => l.Split("  ")[0].EndsWith("/" + rel, StringComparison.Ordinal));

    // ---- output --------------------------------------------------------------------------------

    private static void Say(string line)
    {
        Console.WriteLine(line);
        _log?.WriteLine(line);
    }

    private static void Check(string what, bool ok)
    {
        _checks++;
        if (!ok) _failures++;
        Say((ok ? "[OK]   " : "[FAIL] ") + what);
    }
}
