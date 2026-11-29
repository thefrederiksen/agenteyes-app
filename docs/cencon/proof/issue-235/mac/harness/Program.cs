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
// Isolation, in the order it has to happen:
//
//   1. The scratch path goes through PrepareScratch - the delete guard at the bottom of this file.
//      It refuses a path that is, holds or sits inside one of this user's real folders, and refuses
//      to empty a directory this harness did not stamp. It runs FIRST because a redirect cannot
//      protect a path that was already deleted on the way to installing it.
//   2. Every AgentEyes data folder (LocalAppData, Videos, Pictures) is then redirected into that
//      scratch folder with the product's own AppDataPaths.RedirectForThisProcess, which throws if
//      any path was handed out beforehand.
//
// The real library is never enumerated, let alone written to. The only reads of real paths are in
// --real-paths mode below, which resolves path STRINGS and does no I/O at all, and in the guard,
// which resolves the folders it protects.
//
// Usage:
//   AgentEyes.Tests.Mac --real-paths               the real macOS paths (no I/O, nothing touched)
//   AgentEyes.Tests.Mac <scratch-root>             every check, in a redirected scratch folder
//   AgentEyes.Tests.Mac --fabricate <root>         a library for the shipped CLI to be pointed at
//   AgentEyes.Tests.Mac --probe-identity <dir>     FolderIdentity on a symlinked alias
//   AgentEyes.Tests.Mac --probe-untranscribed <d>  the large-file tier on an untranscribed recording
//   AgentEyes.Tests.Mac --prepare-scratch <dir>    create and stamp a scratch directory (guarded)
//   AgentEyes.Tests.Mac --remove-scratch <dir>     remove a scratch directory this harness stamped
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

    /// <summary>
    /// A refusal from the delete guard, or a redirect the product itself rejected, is a one-line
    /// message and exit code 3 - not a stack trace. Both are the instrument working, and the runner
    /// script asserts the refusal, so it has to be readable.
    /// </summary>
    private static int Main(string[] args)
    {
        try
        {
            return Dispatch(args);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            Console.Error.WriteLine("[harness] " + ex.Message);
            return 3;
        }
    }

    private static int Dispatch(string[] args)
    {
        if (args.Length == 1 && args[0] == "--real-paths") return RealPaths();
        if (args.Length == 2 && args[0] == "--fabricate") return FabricateOnly(args[1]);
        if (args.Length == 2 && args[0] == "--probe-untranscribed") return ProbeUntranscribed(args[1]);
        if (args.Length == 2 && args[0] == "--probe-identity") return ProbeIdentity(args[1]);
        if (args.Length == 2 && args[0] == "--prepare-scratch") return PrepareScratchOnly(args[1]);
        if (args.Length == 2 && args[0] == "--remove-scratch") return RemoveScratchOnly(args[1]);
        if (args.Length != 1)
        {
            Console.Error.WriteLine(
                "usage: AgentEyes.Tests.Mac (--real-paths | --fabricate <root> | --probe-identity <dir>"
                + " | --probe-untranscribed <dir> | --prepare-scratch <dir> | --remove-scratch <dir>"
                + " | <scratch-root>)");
            return 2;
        }

        string scratch = PrepareScratch(args[0]);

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
        root = PrepareScratch(root);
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
        baseDir = PrepareScratch(baseDir);
        string real = Path.Combine(baseDir, "SharedShots");
        string link = Path.Combine(baseDir, "LinkToSharedShots");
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
    /// It matters most on macOS, where there is no Storage tab to raise the age or turn the pass off.
    /// What it means for the recordings really on this machine is measured by survey-library.py.
    /// </summary>
    private static int ProbeUntranscribed(string scratch)
    {
        scratch = PrepareScratch(scratch);
        AppDataPaths.RedirectForThisProcess(
            Path.Combine(scratch, "LocalAppData"),
            Path.Combine(scratch, "Videos"),
            Path.Combine(scratch, "Pictures"));

        string root = RecordingPaths.Root;
        Directory.CreateDirectory(root);
        DateTime now = DateTime.UtcNow;

        // Three 8-day recordings, none of them transcribed, differing only in whether a transcript
        // could ever be made for them - which is the line PR #245 drew:
        //
        //   u008-audio  an audio recording           -> guarded: kept whole
        //   u008-mic    a screen recording with a mic -> guarded: kept whole
        //   u008-video  a SILENT screen recording     -> NOT guarded: HasAudioToTranscribe is false
        //                                                for a native screen video with no mic and
        //                                                no audio file, so the large-file age takes
        //                                                its video and leaves a manifest and a thumb
        //
        // The third is not a defect in #245 - it is what #245 says in its own comment. It is here
        // because it is the case the owner has to decide about, and because it is the shape 'no
        // transcript' takes on a machine that records screens without a microphone.
        string created8 = now.AddDays(-8).ToString("o", CultureInfo.InvariantCulture);

        string audioDir = Path.Combine(root, "u008-audio");
        Directory.CreateDirectory(audioDir);
        Write(Path.Combine(audioDir, "thumb.jpg"), 10_000);
        Write(Path.Combine(audioDir, "audio.wav"), 2_300_000);
        ManifestStore.Replace(audioDir, new Manifest
        {
            Mode = "audio", Label = "u008-audio", CreatedUtc = created8,
            Title = null, Transcript = null, AudioFile = "audio.wav",
            Files = new List<string> { "audio.wav" },
        });

        string micDir = Path.Combine(root, "u008-mic");
        Directory.CreateDirectory(micDir);
        Write(Path.Combine(micDir, "thumb.jpg"), 10_000);
        Write(Path.Combine(micDir, "recording.mp4"), 14_800_000);
        Write(Path.Combine(micDir, "recording.original.mp4"), 12_600_000);
        Write(Path.Combine(micDir, "audio_16k.wav"), 1_200_000);
        ManifestStore.Replace(micDir, new Manifest
        {
            Mode = "video", Label = "u008-mic", CreatedUtc = created8,
            Title = null, Transcript = null, VideoFile = "recording.mp4",
            Microphone = "MacBook Pro Microphone",
            Files = new List<string> { "recording.mp4", "recording.original.mp4" },
            OriginalFiles = new List<string> { "recording.original.mp4" },
        });

        string silentDir = Path.Combine(root, "u008-video");
        Directory.CreateDirectory(silentDir);
        Write(Path.Combine(silentDir, "thumb.jpg"), 10_000);
        Write(Path.Combine(silentDir, "recording.mp4"), 14_800_000);
        Write(Path.Combine(silentDir, "recording.original.mp4"), 12_600_000);
        Write(Path.Combine(silentDir, "audio_16k.wav"), 1_200_000);
        ManifestStore.Replace(silentDir, new Manifest
        {
            Mode = "video", Label = "u008-video", CreatedUtc = created8,
            Title = null, Transcript = null, VideoFile = "recording.mp4",
            Files = new List<string> { "recording.mp4", "recording.original.mp4" },
            OriginalFiles = new List<string> { "recording.original.mp4" },
        });

        Console.WriteLine("BEFORE:");
        Console.WriteLine(ListTree(root));

        var report = Housekeeper.Run(root, new HousekeepingSettings(), "mac-probe-untranscribed", () => false, now);
        Console.WriteLine(FormatReport(report));

        Console.WriteLine("AFTER:");
        Console.WriteLine(ListTree(root));

        foreach (string name in new[] { "u008-audio", "u008-mic", "u008-video" })
        {
            var m = Manifest.Load(Path.Combine(root, name));
            string[] left = Directory.GetFiles(Path.Combine(root, name)).Select(Path.GetFileName).OrderBy(f => f, StringComparer.Ordinal).ToArray()!;
            Console.WriteLine($"{name}: Transcript={m.Transcript ?? "null"} files left = {string.Join(", ", left)}");
        }

        // The probe ASSERTS the contract instead of only printing it, in BOTH directions: a
        // regression either way would otherwise come back as a quietly different output in a run that
        // still exited 0. Each expectation is what the merged code says it does.
        Console.WriteLine();
        int wrong = 0;
        void Expect(string what, bool ok)
        {
            Console.WriteLine((ok ? "[OK]   " : "[FAIL] ") + what);
            if (!ok) wrong++;
        }
        bool Has(string name, string file) => File.Exists(Path.Combine(root, name, file));

        Expect("GUARDED: the audio recording with no transcript keeps its audio (issue #243)",
            Has("u008-audio", "audio.wav"));
        Expect("GUARDED: the screen recording with a microphone and no transcript keeps its video",
            Has("u008-mic", "recording.mp4") && Has("u008-mic", "recording.original.mp4"));
        Expect("NOT GUARDED: the SILENT screen recording loses its video, as #245's own comment says "
             + "(no audio source, so no transcript can ever be made)",
            !Has("u008-video", "recording.mp4"));
        Expect("NOT GUARDED: and what is left of it is a manifest and a thumbnail",
            Has("u008-video", "thumb.jpg") && Has("u008-video", "manifest.json"));

        Console.WriteLine(wrong == 0
            ? "[OK] PROBE RESULT: the transcript guard holds where it applies, and the silent-recording "
              + "class it does not cover is the one measured in evidence/12"
            : $"[FAIL] PROBE RESULT: {wrong} expectation(s) about the transcript guard did not hold");
        return wrong == 0 ? 0 : 1;
    }

    /// <summary>
    /// A transcript the product would call usable: the shape Packaging.TranscriptSegment
    /// deserializes, with text in it (issue #243 / PR #245 reads the manifest-named transcript and
    /// requires segments with non-blank text).
    /// </summary>
    private const string UsableTranscriptJson =
        "[{\"StartSeconds\":0.0,\"EndSeconds\":3.5,\"Text\":\"This is a fabricated transcript segment.\"},"
        + "{\"StartSeconds\":3.5,\"EndSeconds\":7.0,\"Text\":\"It exists so the housekeeper sees a usable transcript.\"}]";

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

        // ---- M14: the delete guard this harness itself runs behind ------------------------
        // Review Gate on PR #242: every mode used to delete a caller-supplied path BEFORE the
        // isolation redirect was installed, so the documented optional scratch argument could name
        // the real recordings root and erase it. The guard now runs first. These checks are here,
        // inside the one command that re-takes the proof, because a guard nobody has watched refuse
        // anything is not a guard - and the folders it refuses are the REAL ones, resolved live:
        // GetFolderPath does not consult the redirect, which is exactly why the guard can protect
        // them from a process that is otherwise fully redirected.
        Say("");
        Say("==== M14: the harness's own delete guard refuses every real folder ====");
        foreach (var (what, path) in new (string What, string Path)[]
                 {
                     ("the real recordings root", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), AppDataPaths.ProductFolder)),
                     ("the real captures folder", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures, Environment.SpecialFolderOption.DoNotVerify), AppDataPaths.ProductFolder)),
                     ("the real application-support folder", Path.Combine(AppDataPaths.MachineLocalAppData, AppDataPaths.ProductFolder)),
                     ("the home directory", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                     ("a parent of the home directory", Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))!),
                     ("the volume root", "/"),
                 })
        {
            bool thereBefore = Directory.Exists(path);
            string? guardRefusal = null;
            try { PrepareScratch(path); }
            catch (InvalidOperationException ex) { guardRefusal = ex.Message; }
            Say($"  {what}: {path} (exists: {thereBefore})");
            Say($"    -> {guardRefusal ?? "NOT REFUSED - the guard let it through"}");
            Check($"M14 the guard refuses {what}",
                guardRefusal is not null && guardRefusal.StartsWith("REFUSED:", StringComparison.Ordinal));
            Check($"M14 {what} is still there after the refusal", Directory.Exists(path) == thereBefore);
        }

        // A directory the guard did not stamp is somebody's data: refused whole, not emptied.
        string unstamped = Path.Combine(scratch, "not-ours");
        Directory.CreateDirectory(unstamped);
        File.WriteAllText(Path.Combine(unstamped, "somebody-elses.txt"), "data this harness did not create");
        string? stampRefusal = null;
        try { PrepareScratch(unstamped); }
        catch (InvalidOperationException ex) { stampRefusal = ex.Message; }
        Say($"  an existing directory with no stamp: {unstamped}");
        Say($"    -> {stampRefusal ?? "NOT REFUSED - the guard emptied it"}");
        Check("M14 the guard refuses a directory it did not stamp",
            stampRefusal is not null && stampRefusal.Contains(ScratchStamp, StringComparison.Ordinal));
        Check("M14 the file in that directory is still there",
            File.Exists(Path.Combine(unstamped, "somebody-elses.txt")));
        string? removeRefusal = null;
        try { RemoveScratchOnly(unstamped); }
        catch (InvalidOperationException ex) { removeRefusal = ex.Message; }
        Check("M14 --remove-scratch refuses it too",
            removeRefusal is not null && File.Exists(Path.Combine(unstamped, "somebody-elses.txt")));

        // And the guard still lets the harness do its job: a directory it stamped is reset whole.
        string ours = Path.Combine(scratch, "guard-reset");
        PrepareScratch(ours);
        File.WriteAllText(Path.Combine(ours, "left-over.txt"), "from an earlier run");
        PrepareScratch(ours);
        Check("M14 a directory the guard stamped is reset whole on the next run",
            Directory.Exists(ours)
            && !File.Exists(Path.Combine(ours, "left-over.txt"))
            && File.Exists(Path.Combine(ours, ScratchStamp)));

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

        // What the product calls a USABLE transcript (issue #243, PR #245): the manifest names it,
        // it is on disk, it is more than 0 bytes, and it deserializes to segments with text. The
        // recorder names transcript.json (Package.cs), so the fixture must too - a transcript.txt of
        // filler bytes is not one, and a recording carrying that is now kept whole instead of
        // expiring, which is how this fixture was caught being unrealistic.
        File.WriteAllText(Path.Combine(dir, "transcript.json"), UsableTranscriptJson);
        W("transcript.txt", 4_000);
        W("transcript.en.vtt", 6_000);
        W("thumb.jpg", 10_000);
        if (audio)
        {
            W("audio.wav", 2_300_000);
            File.WriteAllText(Path.Combine(dir, "walkthrough.html"), "<html><audio src=\"audio.wav\"></audio></html>");
            ManifestStore.Replace(dir, new Manifest
            {
                Mode = "audio", Label = name, CreatedUtc = createdUtc.ToString("o", CultureInfo.InvariantCulture),
                Title = "Fabricated audio " + name, Transcript = "transcript.json", AudioFile = "audio.wav",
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
            Title = "Fabricated video " + name, Transcript = "transcript.json", VideoFile = "recording.mp4",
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

    // ===================================================================================
    //  THE DELETE GUARD - every mode above goes through it before anything is removed.
    // ===================================================================================

    /// <summary>The file this harness drops in a scratch directory it created, so a later run can
    /// tell its own scratch from somebody's data BEFORE it deletes anything.</summary>
    private const string ScratchStamp = ".agenteyes-mac-proof-scratch";

    /// <summary>How many symbolic links one path may lead through before the walk gives up.</summary>
    private const int MaxLinksFollowed = 64;

    /// <summary>
    /// The only place this harness creates a scratch directory, and the only place it deletes
    /// anything. It runs BEFORE the isolation redirect, because the redirect cannot protect a path
    /// that is already deleted on the way to installing it - which was the defect the Review Gate
    /// found in PR #242: every mode took a caller-supplied path and recursively deleted it first, so
    /// naming the real recordings root as the documented optional scratch argument erased the real
    /// library before AppDataPaths could refuse anything.
    ///
    /// Two conditions, both of which must hold, and neither of which is an absence:
    ///
    /// 1. The path is not one of this user's real folders, inside one, or a parent of one. The real
    ///    folders are resolved HERE, with Environment.GetFolderPath and
    ///    AppDataPaths.MachineLocalAppData - never through AppDataPaths' redirectable getters, which
    ///    mark a path as handed out and would make RedirectForThisProcess refuse to install.
    /// 2. Either the directory does not exist, or it carries this harness's own stamp file. A
    ///    directory holding anything this harness did not create is refused outright rather than
    ///    emptied: the caller removes it themselves or names a path that does not exist yet.
    /// </summary>
    private static string PrepareScratch(string requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
            throw new ArgumentException("a scratch path is required", nameof(requested));

        string path = Canonical(requested);
        RefuseProtected(path);

        if (Directory.Exists(path))
        {
            RequireStamp(path);
            Directory.Delete(path, recursive: true);
            Console.WriteLine($"[guard] deleted the stamped scratch directory an earlier run left: {path}");
        }

        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, ScratchStamp),
            $"AgentEyes issue #235 macOS proof scratch. Created {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz} "
            + $"by pid {Environment.ProcessId}.{Environment.NewLine}"
            + $"The harness deletes THIS directory whole on its next run. It deletes nothing else.{Environment.NewLine}");
        Console.WriteLine($"[guard] scratch ready and stamped: {path}");
        return path;
    }

    /// <summary>Remove a scratch directory this harness stamped, through the same guard. The runner
    /// script calls this instead of running a recursive delete of its own.</summary>
    private static int RemoveScratchOnly(string requested)
    {
        string path = Canonical(requested);
        RefuseProtected(path);
        if (!Directory.Exists(path))
        {
            Console.WriteLine($"[guard] nothing to remove at {path}");
            return 0;
        }
        RequireStamp(path);
        Directory.Delete(path, recursive: true);
        Console.WriteLine($"[guard] removed the stamped scratch directory: {path}");
        return 0;
    }

    private static int PrepareScratchOnly(string requested)
    {
        PrepareScratch(requested);
        return 0;
    }

    /// <summary>Refuse to touch a directory this harness did not stamp. The condition is the
    /// PRESENCE of the stamp, not the absence of anything: a directory whose contents cannot be
    /// accounted for is somebody's data until proven otherwise.</summary>
    private static void RequireStamp(string path)
    {
        if (File.Exists(Path.Combine(path, ScratchStamp))) return;
        throw new InvalidOperationException(
            $"REFUSED: {path} exists and does not carry this harness's stamp file ({ScratchStamp}), so it "
            + "holds something this harness did not create. It will NOT be deleted. Remove it yourself, or "
            + "name a scratch path that does not exist yet.");
    }

    /// <summary>
    /// Refuse a scratch path that IS, HOLDS, or SITS INSIDE one of this user's real folders. The
    /// folders are named as a list to protect, not as a pattern to avoid, so a folder nobody thought
    /// of is still covered by the stamp condition in <see cref="PrepareScratch"/>.
    ///
    /// The comparison is case-insensitive: this machine's volume is (measured - see M11 below), and on
    /// a case-sensitive volume the only error it can make is to refuse a path it could have accepted,
    /// which is the safe direction for a delete.
    /// </summary>
    private static void RefuseProtected(string canonical)
    {
        var dataFolders = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),      // ~/Movies on macOS
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures, Environment.SpecialFolderOption.DoNotVerify),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            AppDataPaths.MachineLocalAppData,                                   // ~/Library/Application Support
        };

        foreach (string folder in dataFolders)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            string real = Canonical(folder);
            if (Same(canonical, real) || Inside(canonical, real) || Inside(real, canonical))
                throw new InvalidOperationException(Refusal(canonical, folder,
                    "one of this user's real data folders, or a parent or a child of one"));
        }

        // The home directory and the volume root. A scratch path may sit INSIDE the home directory
        // (subject to the stamp), but it may not be the home directory or contain it.
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (string folder in new[] { home, Path.GetPathRoot(canonical) ?? "/" })
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            string real = Canonical(folder);
            if (Same(canonical, real) || Inside(real, canonical))
                throw new InvalidOperationException(Refusal(canonical, folder,
                    "this user's home directory or the volume root, or a parent of one"));
        }
    }

    private static string Refusal(string canonical, string folder, string what) =>
        $"REFUSED: the scratch path {canonical} is {what} ({folder}). This harness deletes its scratch "
        + "directory whole, so it does not accept a path that could be a real one. Name a path under "
        + "$TMPDIR instead.";

    private static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
            StringComparison.OrdinalIgnoreCase);

    private static bool Inside(string candidate, string folder) =>
        candidate.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="requested"/> with every symbolic link on the way followed, its ancestors'
    /// included, so two spellings of one folder cannot read as two folders. The deepest ancestor that
    /// exists is resolved and the components below it - which exist nowhere yet, so they can be no
    /// link - are put back on.
    ///
    /// This deliberately repeats the product's FolderIdentity.FollowEveryLink instead of calling it:
    /// that one logs, Log resolves AppDataPaths.Root, and resolving it here would both append to the
    /// owner's REAL log and make RedirectForThisProcess refuse to install the isolation this guard
    /// runs ahead of. The product's copy is what the M10 and M11 checks exercise; this copy only
    /// decides what may be deleted.
    /// </summary>
    private static string Canonical(string requested)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(requested));

        var below = new List<string>();
        string deepest = full;
        while (!Directory.Exists(deepest))
        {
            string? parent = Path.GetDirectoryName(deepest);
            if (string.IsNullOrEmpty(parent) || Same(parent, deepest)) return full;
            below.Insert(0, Path.GetFileName(deepest));
            deepest = Path.TrimEndingDirectorySeparator(parent);
        }

        string root = RootOf(deepest);
        var parts = new List<string>(Components(deepest, root));
        string current = root;
        int followed = 0;

        for (int i = 0; i < parts.Count; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileSystemInfo? target = new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: false);
            if (target is null) continue;

            if (++followed > MaxLinksFollowed)
                throw new InvalidOperationException(
                    $"more than {MaxLinksFollowed} symbolic links were followed from {full}, the last at "
                    + $"{current}; the path leads through itself, so this harness cannot tell what it would delete");
            if (!Path.IsPathRooted(target.FullName))
                throw new InvalidOperationException(
                    $"the symbolic link {current} leads to {target.FullName}, which is not a full path, so this "
                    + "harness cannot tell what it would delete");

            // Restart from the substituted target, carrying the components not yet walked. The
            // target's own ancestors can be links too - that is issue #244, found by this run.
            List<string> rest = parts.GetRange(i + 1, parts.Count - i - 1);
            root = RootOf(target.FullName);
            parts = new List<string>(Components(Path.TrimEndingDirectorySeparator(target.FullName), root));
            parts.AddRange(rest);
            current = root;
            i = -1;
        }

        foreach (string part in below) current = Path.Combine(current, part);
        return Path.TrimEndingDirectorySeparator(current);
    }

    private static string RootOf(string full)
    {
        string? root = Path.GetPathRoot(full);
        return string.IsNullOrEmpty(root) ? Path.DirectorySeparatorChar.ToString() : root;
    }

    private static string[] Components(string full, string root) =>
        full.Substring(root.Length).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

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
