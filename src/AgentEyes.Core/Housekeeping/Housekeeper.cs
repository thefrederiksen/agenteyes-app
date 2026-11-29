using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace AgentEyes.Housekeeping
{
    /// <summary>
    /// The doing half of the Housekeeper (issues #55, #56): walk the recordings root, ask
    /// <see cref="HousekeepingPlan"/> what each recording needs, carry it out, and write down what
    /// happened.
    ///
    /// It decides NOTHING. Every condition that could spare or condemn a file lives in the planner,
    /// which is pure and tested without a disk; this class turns a list of steps into file operations
    /// and a report. Keeping the two apart is what makes a destructive pass reviewable: you can read
    /// the whole policy in one file that cannot delete anything.
    ///
    /// It is called from <see cref="RepairService"/> and inherits that pump's guards rather than
    /// bringing its own - the 15-minute timer, the refusal to start while a recording is in progress,
    /// and the capture-epoch yield (issues #142, #154). Capture always wins: the yield is re-tested
    /// before EVERY step, not once per recording, because a single transcode of a multi-gigabyte WAV
    /// lasts long enough for a whole recording to start and finish inside it.
    /// </summary>
    internal static class Housekeeper
    {
        /// <summary>
        /// Run one pass.
        /// </summary>
        /// <param name="root">The recordings root.</param>
        /// <param name="settings">What the pass is allowed to do.</param>
        /// <param name="trigger">Why it ran, for the report and the log.</param>
        /// <param name="shouldYield">Asked before every step; true stops the pass. This is how the
        /// capture-epoch guard reaches in without this class knowing anything about capture.</param>
        /// <param name="nowUtc">The clock, injectable so age boundaries are testable.</param>
        /// <param name="beforeDeleteRecordingValidates">TEST SEAM (issue #235, Review Gate on PR #236):
        /// runs between the plan and the final validation of a whole-recording delete, with the
        /// directory, so a test can change a safety signal (Keep, a pending mux, a live capture) in
        /// exactly the window the review named. It belongs to THIS pass only (issue #250): it was a
        /// process-wide static, and a seam one test set fired inside another test's concurrent pass.
        /// Production passes null.</param>
        public static HousekeepingReport Run(
            string root,
            HousekeepingSettings settings,
            string trigger,
            Func<bool> shouldYield,
            DateTime nowUtc,
            Action<string>? beforeDeleteRecordingValidates = null)
        {
            var report = new HousekeepingReport
            {
                StartedUtc = nowUtc,
                Trigger = trigger,
                ReportOnly = settings.ReportOnly,
            };

            if (!settings.Enabled)
            {
                report.NotRun = "housekeeping is turned off in settings";
                report.FinishedUtc = DateTime.UtcNow;
                Log.Info($"[Housekeeper] Run: trigger={trigger} - {report.NotRun}");
                return report;
            }

            Log.Info($"[Housekeeper] Run: trigger={trigger}, reportOnly={settings.ReportOnly}, root={root}");

            // Load every recording once: its manifest, its files, its age. Both the ceiling and the
            // planner need all three, and reading the tree twice would let it change underneath.
            // A recordings root that does not exist yet is zero recordings, not a reason to skip the
            // pass: the capture cleanup below is independent of it (Review Gate, PR #236) - someone
            // who only ever used the Capture tab has captures and no recordings folder.
            var loaded = new List<LoadedRecording>();
            if (Directory.Exists(root))
            {
                FinishInterruptedDeletes(root, settings, report);
                foreach (string dir in Directory.GetDirectories(root))
                {
                    if (dir.EndsWith(DeletingSuffix, StringComparison.Ordinal)) continue;
                    var one = Load(dir, nowUtc);
                    if (one is not null) loaded.Add(one);
                }
            }
            else
            {
                Log.Info($"[Housekeeper] Run: the recordings root does not exist yet ({root}); 0 recordings");
            }

            var advanced = HousekeepingCeiling.Advance(
                loaded.Select(l => new HousekeepingCandidate
                {
                    Recording = l.Name,
                    Bytes = l.Files.Values.Sum(),
                    AgeDays = l.AgeDays,
                    Pinned = l.Manifest.Keep,
                }).ToList(),
                settings.CeilingBytes,
                settings.PreservedOriginalDays);

            if (advanced.Count > 0)
            {
                Log.Info($"[Housekeeper] Run: the footprint ceiling advanced {advanced.Count} recording(s) "
                       + $"to the {settings.PreservedOriginalDays}-day boundary");
            }

            foreach (var one in loaded)
            {
                if (shouldYield())
                {
                    report.YieldedToCapture = true;
                    Log.Info($"[Housekeeper] Run: trigger={trigger} - yielding to a capture; report is partial");
                    break;
                }

                report.RecordingsExamined++;

                int age = advanced.Contains(one.Name) ? settings.PreservedOriginalDays : one.AgeDays;

                // The ceiling may advance the age for the large-file tiers, but the whole-recording
                // delete always sees the real age (issue #235).
                var steps = HousekeepingPlan.For(one.Manifest, one.Files, age, settings, one.TranscriptHasText,
                    out string? skip, trueAgeDays: one.AgeDays);

                // Every exemption is named in the log as well as the report (issue #243): a week-old
                // recording that still holds its video must say why, where the owner will look.
                if (skip is not null) Log.Info($"[Housekeeper] Run: {one.Name} ({one.AgeDays} days) skipped - {skip}");

                var recordingReport = new HousekeepingRecordingReport
                {
                    Recording = one.Name,
                    AgeDays = one.AgeDays,
                    Skipped = skip,
                };

                foreach (var step in steps)
                {
                    if (shouldYield())
                    {
                        report.YieldedToCapture = true;
                        Log.Info($"[Housekeeper] Run: yielding to a capture mid-recording {one.Name}; "
                               + "report is partial");
                        break;
                    }

                    recordingReport.Steps.Add(settings.ReportOnly
                        ? Planned(step)
                        : Apply(one.Path, step, settings, nowUtc, beforeDeleteRecordingValidates));
                }

                if (recordingReport.Steps.Count > 0 || skip is not null) report.Recordings.Add(recordingReport);
                if (report.YieldedToCapture) break;
            }

            if (!report.YieldedToCapture) CleanCaptures(settings, report, shouldYield, nowUtc);

            report.FinishedUtc = DateTime.UtcNow;
            Log.Info($"[Housekeeper] Run: trigger={trigger} done - {report.Summary()}");
            return report;
        }

        /// <summary>A step in a report-only pass: described, costed, and not carried out.</summary>
        private static HousekeepingStepReport Planned(HousekeepingStep step) => new()
        {
            Kind = step.Kind.ToString(),
            File = step.File,
            Output = step.Output,
            Bytes = step.Bytes,
            // A transcode's saving cannot be known without doing it, so a report-only pass does not
            // claim one. Counting an estimate here would put a number in a report that the real pass
            // then contradicts, and the report exists to be trusted.
            BytesReclaimed = step.Kind switch
            {
                HousekeepingKind.DeleteDerived => step.Bytes,
                HousekeepingKind.DeletePreservedOriginal => step.Bytes,
                HousekeepingKind.DeleteCompositionInput => step.Bytes,
                HousekeepingKind.ExpireRecording => step.Bytes,
                HousekeepingKind.DeleteLog => step.Bytes,
                HousekeepingKind.DeleteRecording => step.Bytes,
                HousekeepingKind.DeleteCapture => step.Bytes,
                HousekeepingKind.DeleteScreenshots => step.Bytes,
                HousekeepingKind.TruncateLog => step.Bytes - step.KeepBytes,
                _ => 0,
            },
            Reason = step.Reason,
            Outcome = "planned",
        };

        /// <summary>Carry one step out. Every failure is caught and recorded; none is fatal to the pass.</summary>
        private static HousekeepingStepReport Apply(
            string dir, HousekeepingStep step, HousekeepingSettings settings, DateTime nowUtc,
            Action<string>? beforeDeleteRecordingValidates)
        {
            var result = new HousekeepingStepReport
            {
                Kind = step.Kind.ToString(),
                File = step.File,
                Output = step.Output,
                Bytes = step.Bytes,
                Reason = step.Reason,
            };

            try
            {
                switch (step.Kind)
                {
                    case HousekeepingKind.DeleteDerived:
                        File.Delete(Path.Combine(dir, step.File));
                        result.Outcome = "done";
                        result.BytesReclaimed = step.Bytes;
                        break;

                    case HousekeepingKind.TruncateLog:
                        result.BytesReclaimed = TruncateToTail(Path.Combine(dir, step.File), step.KeepBytes);
                        result.Outcome = "done";
                        break;

                    case HousekeepingKind.DeleteLog:
                        // A log is named by no manifest field, so there is no reference to retire first.
                        File.Delete(Path.Combine(dir, step.File));
                        result.Outcome = "done";
                        result.BytesReclaimed = step.Bytes;
                        break;

                    case HousekeepingKind.DeleteRecording:
                        ApplyDeleteRecording(dir, step, settings, nowUtc, result, beforeDeleteRecordingValidates);
                        // On success the folder - manifest included - is gone, so there is nowhere to
                        // record it; the report and the log are the record. A refusal is recorded.
                        if (result.Outcome == "done") return result;
                        break;

                    case HousekeepingKind.DeleteScreenshots:
                        ApplyDeleteScreenshots(dir, result);
                        break;

                    case HousekeepingKind.DeletePreservedOriginal:
                        // The manifest stops naming the file BEFORE the file leaves the disk. A crash
                        // between the two leaves an unreferenced file on disk - inert, wasted bytes
                        // the next pass can see - never a manifest naming a file that is gone.
                        ManifestStore.Update(dir, m =>
                        {
                            m.OriginalFiles.RemoveAll(f => string.Equals(f, step.File, StringComparison.OrdinalIgnoreCase));
                            m.Files.RemoveAll(f => string.Equals(f, step.File, StringComparison.OrdinalIgnoreCase));
                        });
                        File.Delete(Path.Combine(dir, step.File));
                        result.Outcome = "done";
                        result.BytesReclaimed = step.Bytes;
                        break;

                    case HousekeepingKind.DeleteCompositionInput:
                        // The same law: the manifest stops naming the input, then the input leaves the
                        // disk. An interrupted run leaves an unreferenced file, never a dead name.
                        ManifestStore.Update(dir, m =>
                        {
                            if (string.Equals(m.CameraFile, step.File, StringComparison.OrdinalIgnoreCase)) m.CameraFile = null;
                            m.Files.RemoveAll(f => string.Equals(f, step.File, StringComparison.OrdinalIgnoreCase));
                        });
                        File.Delete(Path.Combine(dir, step.File));
                        result.Outcome = "done";
                        result.BytesReclaimed = step.Bytes;
                        break;

                    case HousekeepingKind.ExpireRecording:
                        ApplyExpiry(dir, step, result);
                        break;

                    case HousekeepingKind.TranscodePreservedAudio:
                        ApplyTranscode(dir, step, settings, result);
                        break;

                    case HousekeepingKind.ConvertFramesToJpeg:
                        ApplyFrameConversion(dir, settings, result);
                        break;

                    default:
                        result.Outcome = "refused";
                        result.Error = $"unknown step kind {step.Kind}";
                        break;
                }
            }
            catch (Exception ex)
            {
                result.Outcome = "failed";
                result.Error = ex.Message;
                Log.Error($"[Housekeeper] {step.Kind} {step.File} in {dir} FAILED", ex);
            }

            Record(dir, step, result);
            return result;
        }

        /// <summary>
        /// The suffix a recording folder is renamed to just before it is deleted (issue #235). A folder
        /// under the recordings root with this suffix is positively a deletion this code started.
        /// </summary>
        internal const string DeletingSuffix = ".agenteyes-deleting";

        /// <summary>
        /// Finish whole-recording deletes an earlier pass started but could not complete: folders this
        /// code renamed to <see cref="DeletingSuffix"/>. Nothing else is matched.
        /// </summary>
        private static void FinishInterruptedDeletes(string root, HousekeepingSettings settings, HousekeepingReport report)
        {
            foreach (string dir in Directory.GetDirectories(root, "*" + DeletingSuffix))
            {
                if (!Path.GetFileName(dir).EndsWith(DeletingSuffix, StringComparison.Ordinal)) continue;
                var r = new HousekeepingRecordingReport { Recording = Path.GetFileName(dir) };
                var step = new HousekeepingStepReport
                {
                    Kind = nameof(HousekeepingKind.DeleteRecording),
                    Reason = "finishing a whole-recording delete an earlier pass started",
                    Outcome = settings.ReportOnly ? "planned" : "",
                };
                if (!settings.ReportOnly)
                {
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                        step.Outcome = "done";
                        Log.Info($"[Housekeeper] finished the interrupted delete of {dir}");
                    }
                    catch (Exception ex)
                    {
                        step.Outcome = "failed";
                        step.Error = ex.Message;
                        Log.Warn($"[Housekeeper] could not finish the interrupted delete of {dir}: {ex.Message}");
                    }
                }
                r.Steps.Add(step);
                report.Recordings.Add(r);
            }
        }

        /// <summary>
        /// Delete a whole recording folder (issue #235).
        ///
        /// The plan was made from a snapshot taken at the start of the pass, and a pass can run for a
        /// long time before it reaches this folder. So EVERY safety signal is refreshed here, under a
        /// claim on the directory that is held across the delete:
        ///   - the in-process work claim (RecordingWorkset) - refused if a capture, a pipeline or a
        ///     stage owns the directory;
        ///   - the cross-process capture lock (CaptureLock.Inspect) - refused if another process is
        ///     writing, or if liveness cannot be determined;
        ///   - the manifest, re-read: it must still exist, Keep must still be false, PendingMux must
        ///     still be null, and CreatedUtc must still parse to an age at or past the
        ///     whole-recording age.
        /// Any doubt refuses; the recording is still there for the next pass.
        /// </summary>
        private static void ApplyDeleteRecording(
            string dir, HousekeepingStep step, HousekeepingSettings settings, DateTime nowUtc, HousekeepingStepReport result,
            Action<string>? beforeDeleteRecordingValidates)
        {
            void Refuse(string why)
            {
                result.Outcome = "refused";
                result.Error = why;
                Log.Warn($"[Housekeeper] refusing to delete the whole recording {dir}: {why}");
            }

            // The caller's own seam, never a process-wide one (issue #250). Null in production.
            beforeDeleteRecordingValidates?.Invoke(dir);

            if (!RecordingWorkset.TryClaim(dir, RecordingWorkKind.FullPipeline, "housekeeping: delete the whole recording", out var ticket))
            {
                Refuse("another piece of work owns this recording right now (" + (RecordingWorkset.OwnerDescription(dir) ?? "unknown") + ")");
                return;
            }

            try
            {
                var live = CaptureLock.Inspect(dir);
                if (live.Live)
                {
                    Refuse("a capture may still be writing here: " + live.Reason);
                    return;
                }

                if (!File.Exists(Path.Combine(dir, ManifestStore.FileName)))
                {
                    Refuse("the manifest is no longer there, so this folder is not provably a recording");
                    return;
                }

                var now = Manifest.Load(dir);
                if (now.Keep) { Refuse("it was marked Keep after this pass planned it"); return; }
                if (now.PendingMux is not null) { Refuse("a deferred mux is pending on it"); return; }
                DateTime? basis = AgeBasisUtc(dir, now, out string ageWhy);
                if (basis is null) { Refuse(ageWhy); return; }
                int age = Math.Max(0, (int)(nowUtc - basis.Value).TotalDays);
                if (settings.DeleteRecordingDays <= 0 || age < settings.DeleteRecordingDays)
                {
                    Refuse($"it is {age} days old, short of the {settings.DeleteRecordingDays}-day whole-recording age");
                    return;
                }

                // All or nothing (Review Gate on PR #236): RENAME the folder first. On Windows the rename
                // fails at once while any file inside is open, leaving the recording exactly as it was -
                // never a half-deleted folder with its manifest gone. Only the renamed folder is deleted;
                // if that is interrupted, the next pass finishes it by its unique suffix.
                string doomed = dir + DeletingSuffix;
                try
                {
                    Directory.Move(dir, doomed);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Refuse("a file in it is in use, so nothing was deleted (" + ex.Message + ")");
                    return;
                }
                Directory.Delete(doomed, recursive: true);
            }
            finally
            {
                RecordingWorkset.Release(ticket);
            }

            result.Outcome = "done";
            result.BytesReclaimed = step.Bytes;
            Log.Info($"[Housekeeper] deleted the whole recording {Path.GetFileName(dir)}: "
                   + $"{step.Bytes / 1024.0 / 1024.0:N1} MB - {step.Reason}");
        }

        /// <summary>
        /// Delete the screenshots taken during a recording (issue #235). The same ordering law as the
        /// expiry: the walkthrough stops showing them and the manifest stops naming them BEFORE any
        /// file leaves the disk, so an interrupted pass leaves references that still resolve.
        /// Only <see cref="HousekeepingPlan.IsHandShotFile"/> names are touched.
        /// </summary>
        private static void ApplyDeleteScreenshots(string dir, HousekeepingStepReport result)
        {
            // Re-identified from the CURRENT manifest and disk, not the plan's snapshot.
            var manifest = Manifest.Load(dir);
            var onDisk = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            string shots = Path.Combine(dir, HousekeepingPlan.FramesDirectory);
            if (Directory.Exists(shots))
            {
                foreach (string file in Directory.EnumerateFiles(shots, "*", SearchOption.TopDirectoryOnly))
                {
                    try { onDisk[Path.GetRelativePath(dir, file).Replace('\\', '/')] = new FileInfo(file).Length; }
                    catch (IOException) { /* a file that vanishes mid-enumeration is not one to delete */ }
                }
            }
            var names = HousekeepingPlan.MarkerScreenshotsOf(manifest, onDisk);
            var set = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var doomed = names.Select(n => (Path: Path.Combine(dir, n), Relative: n, Bytes: onDisk[n])).ToList();

            string page = Path.Combine(dir, FrameConversion.WalkthroughFile);
            if (doomed.Count > 0 && File.Exists(page))
            {
                string html = File.ReadAllText(page);
                string retired = WalkthroughRetirement.RetireScreenshots(html, set, DateTime.UtcNow);
                if (retired != html)
                {
                    string temp = page + ".housekeeping.tmp";
                    File.WriteAllText(temp, retired);
                    File.Move(temp, page, overwrite: true);
                }
            }

            ManifestStore.Update(dir, m =>
            {
                m.Shots.RemoveAll(s => set.Contains((s.File ?? "").Trim().Replace('\\', '/')));
                m.Files.RemoveAll(f => set.Contains(f.Trim().Replace('\\', '/')));
            });

            long reclaimed = 0;
            foreach (var (path, _, bytes) in doomed)
            {
                try { File.Delete(path); reclaimed += bytes; }
                catch (Exception ex) { Log.Warn($"[Housekeeper] could not delete {path}: {ex.Message}"); }
            }

            result.Outcome = "done";
            result.BytesReclaimed = reclaimed;
            Log.Info($"[Housekeeper] {Path.GetFileName(dir)}: {doomed.Count} screenshot(s) deleted, "
                   + $"{reclaimed / 1024.0 / 1024.0:N1} MB reclaimed");
        }

        /// <summary>
        /// The capture pass (issue #235): AgentEyes' own Capture-tab screenshots past the large-file
        /// age, in the configured capture folders only. The decision is
        /// <see cref="HousekeepingCapturePlan"/>'s; this only lists each folder's top-level files and
        /// carries the steps out. Subfolders are never read.
        /// </summary>
        private static void CleanCaptures(
            HousekeepingSettings settings, HousekeepingReport report, Func<bool> shouldYield, DateTime nowUtc)
        {
            // Protected folders compared by IDENTITY, not spelling (Review Gate, PR #236): a junction
            // or link that leads to the Windows Screenshots folder is that folder. A protected folder
            // whose identity cannot be established makes every capture folder refuse (fail closed).
            var protectedIds = new List<string>();
            string? protectedError = null;
            foreach (string p in settings.ProtectedCaptureFolders)
            {
                string? id = FolderIdentity.Resolve(p, out string? why);
                if (id is null) protectedError ??= $"the protected folder {p} could not be resolved ({why})";
                else protectedIds.Add(id);
            }

            var seen = new List<string>();
            foreach (string folder in settings.CaptureFolders)
            {
                if (string.IsNullOrWhiteSpace(folder)) continue;

                if (!Directory.Exists(folder))
                {
                    Log.Info($"[Housekeeper] CleanCaptures: {folder} does not exist; nothing to clean");
                    report.Captures.Add(new HousekeepingRecordingReport { Recording = folder, Skipped = "the folder does not exist yet" });
                    continue;
                }

                string? folderId = FolderIdentity.Resolve(folder, out string? folderWhy);
                if (folderId is null || protectedError is not null)
                {
                    string why = folderId is null ? $"its real location could not be resolved ({folderWhy})" : protectedError!;
                    report.Captures.Add(new HousekeepingRecordingReport { Recording = folder, Skipped = "not cleaned: " + why });
                    Log.Warn($"[Housekeeper] CleanCaptures: {folder} - not cleaned: {why}");
                    continue;
                }
                if (seen.Any(f => HousekeepingCapturePlan.SameFolder(f, folderId))) continue;
                seen.Add(folderId);

                var files = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (string path in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
                {
                    try { files[Path.GetFileName(path)] = new FileInfo(path).Length; }
                    catch (Exception ex) { Log.Warn($"[Housekeeper] CleanCaptures: could not size {path} - {ex.Message}"); }
                }

                var steps = HousekeepingCapturePlan.For(folderId, protectedIds, files, nowUtc, TimeZoneInfo.Local, settings, out string? skip);
                var folderReport = new HousekeepingRecordingReport { Recording = folder, Skipped = skip };

                foreach (var step in steps)
                {
                    if (shouldYield())
                    {
                        report.YieldedToCapture = true;
                        Log.Info("[Housekeeper] CleanCaptures: yielding to a capture; report is partial");
                        break;
                    }

                    if (settings.ReportOnly)
                    {
                        folderReport.Steps.Add(Planned(step));
                        continue;
                    }

                    var done = new HousekeepingStepReport
                    {
                        Kind = step.Kind.ToString(),
                        File = step.File,
                        Bytes = step.Bytes,
                        Reason = step.Reason,
                    };
                    try
                    {
                        File.Delete(Path.Combine(folder, step.File));
                        done.Outcome = "done";
                        done.BytesReclaimed = step.Bytes;
                    }
                    catch (Exception ex)
                    {
                        done.Outcome = "failed";
                        done.Error = ex.Message;
                        Log.Error($"[Housekeeper] DeleteCapture {step.File} in {folder} FAILED", ex);
                    }
                    folderReport.Steps.Add(done);
                }

                Log.Info($"[Housekeeper] CleanCaptures: {folder} - {folderReport.Steps.Count} capture(s) "
                       + (settings.ReportOnly ? "planned" : "handled") + (skip is null ? "" : $"; skipped: {skip}"));
                // Every swept folder is reported, even with nothing to delete, so a Preview shows the
                // reader exactly which folders the clean-up covers (Review Gate on PR #236).
                report.Captures.Add(folderReport);
                if (report.YieldedToCapture) break;
            }
        }

        /// <summary>
        /// The one step that can refuse itself. The source is deleted only after the output has been
        /// verified against it; anything else leaves both files in place and says why.
        /// </summary>
        private static void ApplyTranscode(
            string dir, HousekeepingStep step, HousekeepingSettings settings, HousekeepingStepReport result)
        {
            string source = Path.Combine(dir, step.File);
            string output = Path.Combine(dir, step.Output!);

            var transcode = PreservedAudioTranscode.Run(
                source, output,
                settings.PreservedAudioCodec,
                settings.PreservedAudioCompressionLevel,
                settings.PreservedAudioMustBeBitExact);

            result.BitExact = transcode.BitExact;
            result.SourceHash = transcode.SourceHash;
            result.OutputHash = transcode.OutputHash;

            if (!transcode.Verified)
            {
                result.Outcome = "refused";
                result.Error = transcode.Error;
                result.BytesReclaimed = 0;
                Log.Warn($"[Housekeeper] refusing to replace {step.File} in {dir}: {transcode.Error}");
                return;
            }

            // Repoint BEFORE deleting, the same law FrameConversion states for itself after the defect
            // that left 268 references pointing at deleted files. A crash between these two leaves the
            // manifest naming the verified output (which exists) beside an orphaned WAV on disk - wasted
            // bytes, inert - never a manifest naming a file that is gone.
            ManifestStore.Update(dir, m =>
            {
                Swap(m.OriginalFiles, step.File, step.Output!);
                Swap(m.Files, step.File, step.Output!);
            });

            File.Delete(source);

            result.Outcome = "done";
            result.BytesReclaimed = transcode.SourceBytes - transcode.OutputBytes;
            Log.Info($"[Housekeeper] {step.File} -> {step.Output} in {dir}: "
                   + $"{transcode.SourceBytes:N0} -> {transcode.OutputBytes:N0} bytes, "
                   + $"bitExact={transcode.BitExact}");
        }

        /// <summary>
        /// Convert one recording's frames. Reported as ONE action over the whole set, with the count in
        /// the reason, because a recording can hold 2,775 of them.
        ///
        /// A partial result is reported as "done" with what it actually reclaimed and how many frames
        /// refused to convert. It is not a failure: every frame that failed still has its PNG, so the
        /// walkthrough is intact and the next pass tries those again. Calling it a failure would hide
        /// the hundreds that worked.
        /// </summary>
        private static void ApplyFrameConversion(
            string dir, HousekeepingSettings settings, HousekeepingStepReport result)
        {
            var outcome = FrameConversion.Run(dir, settings.FrameJpegQuality);

            if (outcome.Error != null)
            {
                result.Outcome = "refused";
                result.Error = outcome.Error;
                return;
            }

            result.Outcome = "done";
            result.BytesReclaimed = outcome.BytesReclaimed;
            if (outcome.Failed > 0)
            {
                result.Error = $"{outcome.Converted} frame(s) converted, {outcome.Failed} left as PNG "
                             + "because they could not be re-encoded; their pages still resolve";
            }
        }

        /// <summary>
        /// The tail of the decay ladder (issue #59): the recording's video, its composition inputs and
        /// its extracted frames go; the transcript, the walkthrough text, the manifest, the thumbnail
        /// and the owner's hand-taken shots stay.
        ///
        /// The ordering law applies to the WHOLE set: the page is rewritten and the manifest stops
        /// naming every doomed file BEFORE anything is deleted. A crash at any point therefore leaves
        /// references that still resolve and a pass that simply runs again - never a page or manifest
        /// pointing at files that are gone.
        /// </summary>
        private static void ApplyExpiry(string dir, HousekeepingStep step, HousekeepingStepReport result)
        {
            // What goes, positively enumerated. In the fresh case: the keeper, the composition
            // inputs, the extracted frames - nothing else, and a hand-taken shot is not on any list
            // that could reach it. In the RESUME case: exactly the names an earlier pass wrote into
            // PendingExpiry, which is the written record of the same set. Each path is considered
            // once (a keeper that is also a composition input must not be counted or deleted twice).
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var doomed = new List<(string Path, long Bytes, string Relative)>();
            void Consider(string relative)
            {
                string p = Path.Combine(dir, relative);
                if (!seen.Add(p)) return;
                if (!File.Exists(p)) return;
                try { doomed.Add((p, new FileInfo(p).Length, relative)); }
                catch (IOException) { /* a file that vanishes mid-enumeration is not one to delete */ }
            }

            var manifestNow = Manifest.Load(dir);
            if (manifestNow.PendingExpiry is { Count: > 0 })
            {
                foreach (string name in manifestNow.PendingExpiry) Consider(name);

                // Belt and braces: the written record is the authority for the video and the
                // composition inputs, but a frame a LATER tier renamed (PNG -> JPEG) after the record
                // was written would sit at a name the record does not know. Whatever extracted
                // frames are on disk join the doomed set - the recording is being deleted either
                // way, and a dedupe set keeps the double-naming harmless.
                string shots = Path.Combine(dir, HousekeepingPlan.FramesDirectory);
                if (Directory.Exists(shots))
                {
                    foreach (string pattern in new[] { "frame_*.png", "frame_*.jpg" })
                    {
                        foreach (string frame in Directory.EnumerateFiles(shots, pattern))
                        {
                            Consider(Path.GetRelativePath(dir, frame).Replace('\\', '/'));
                        }
                    }
                }
            }
            else
            {
                Consider(step.File);
                foreach (string input in HousekeepingPlan.CompositionInputFiles) Consider(input);

                string shots = Path.Combine(dir, HousekeepingPlan.FramesDirectory);
                if (Directory.Exists(shots))
                {
                    foreach (string pattern in new[] { "frame_*.png", "frame_*.jpg" })
                    {
                        foreach (string frame in Directory.EnumerateFiles(shots, pattern))
                        {
                            Consider(Path.GetRelativePath(dir, frame).Replace('\\', '/'));
                        }
                    }
                }
            }

            // 1) The page first, so nothing the reader opens points at what is about to disappear.
            string page = Path.Combine(dir, FrameConversion.WalkthroughFile);
            if (File.Exists(page))
            {
                string html = File.ReadAllText(page);
                string retired = WalkthroughRetirement.Rewrite(html, DateTime.UtcNow);
                if (retired != html)
                {
                    string temp = page + ".housekeeping.tmp";
                    File.WriteAllText(temp, retired);
                    File.Move(temp, page, overwrite: true);
                    Log.Info($"[Housekeeper] {Path.GetFileName(dir)}: {FrameConversion.WalkthroughFile} retired its frame images");
                }
            }

            // 2) The manifest stops naming every file the disk is about to lose.
            ManifestStore.Update(dir, m =>
            {
                // The intent goes on the record first: if this process dies before the deletes
                // finish, the next pass completes the expiry from these names rather than from a
                // keeper it can no longer see.
                m.PendingExpiry = doomed.Count > 0 ? doomed.Select(d => d.Relative).ToList() : null;
                m.VideoFile = null;
                // Issue #235: an audio recording's keeper is its audio file; it stops being named too.
                if (string.Equals(m.AudioFile, step.File, StringComparison.OrdinalIgnoreCase)) m.AudioFile = null;
                foreach (string input in HousekeepingPlan.CompositionInputFiles)
                {
                    if (string.Equals(m.CameraFile, input, StringComparison.OrdinalIgnoreCase)) m.CameraFile = null;
                }
                m.Files.RemoveAll(f =>
                    string.Equals(f, step.File, StringComparison.OrdinalIgnoreCase)
                    || HousekeepingPlan.CompositionInputFiles.Contains(f, StringComparer.OrdinalIgnoreCase)
                    || HousekeepingPlan.IsExtractedFrameFile(f)
                    || (m.PendingExpiry ?? new List<string>()).Contains(f, StringComparer.OrdinalIgnoreCase));
                m.Shots.RemoveAll(s => HousekeepingPlan.IsExtractedFrameFile(s.File));
            });

            // 3) Now the files can leave.
            long reclaimed = 0;
            foreach (var (path, bytes, _) in doomed)
            {
                try
                {
                    File.Delete(path);
                    reclaimed += bytes;
                }
                catch (Exception ex)
                {
                    Log.Warn($"[Housekeeper] could not delete {path} while expiring {dir}: {ex.Message}");
                }
            }

            // The deletes are done, so the written intent is spent: clear it in its own update. A
            // crash between the deletes and this line leaves a PendingExpiry naming files that are
            // already gone - the next pass filters those to what exists, finds nothing, and clears it.
            ManifestStore.Update(dir, m => m.PendingExpiry = null);

            result.Outcome = "done";
            result.BytesReclaimed = reclaimed;
            Log.Info($"[Housekeeper] expired {Path.GetFileName(dir)}: {doomed.Count} file(s), "
                   + $"{reclaimed / 1024.0 / 1024.0:N1} MB reclaimed; the recording survives as its text");
        }

        /// <summary>Replace a name in a manifest list, in place, leaving order alone.</summary>
        private static void Swap(List<string> names, string from, string to)
        {
            for (int i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], from, StringComparison.OrdinalIgnoreCase)) names[i] = to;
            }
            if (!names.Contains(to, StringComparer.OrdinalIgnoreCase)) names.Add(to);
        }

        /// <summary>
        /// Rewrite a log so only its last <paramref name="keepBytes"/> survive, and return the bytes
        /// reclaimed. The kept part starts at the first line break inside the window, so the file does
        /// not begin mid-line.
        /// </summary>
        private static long TruncateToTail(string path, long keepBytes)
        {
            long before = new FileInfo(path).Length;
            if (before <= keepBytes) return 0;

            byte[] tail = new byte[keepBytes];
            using (var read = new FileStream(path, FileMode.Open, FileAccess.Read))
            {
                read.Seek(-keepBytes, SeekOrigin.End);
                int got = read.Read(tail, 0, tail.Length);
                if (got < tail.Length) Array.Resize(ref tail, got);
            }

            int start = Array.IndexOf(tail, (byte)'\n');
            start = start < 0 || start + 1 >= tail.Length ? 0 : start + 1;

            string banner = $"[truncated by AgentEyes housekeeping on "
                          + $"{DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)}; "
                          + $"{before:N0} bytes became the last {tail.Length - start:N0}]\r\n";

            using (var write = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                byte[] head = System.Text.Encoding.UTF8.GetBytes(banner);
                write.Write(head, 0, head.Length);
                write.Write(tail, start, tail.Length - start);
            }

            return before - new FileInfo(path).Length;
        }

        /// <summary>
        /// Append what happened to the recording's manifest. Done for a refusal and a failure as well
        /// as a success, because "we looked at this and would not touch it" is the most useful line in
        /// the record and the easiest one to leave out.
        /// </summary>
        private static void Record(string dir, HousekeepingStep step, HousekeepingStepReport result)
        {
            try
            {
                ManifestStore.Update(dir, m => m.Housekeeping.Add(new Manifest.HousekeepingRecord
                {
                    Kind = result.Kind,
                    File = result.File,
                    Output = result.Output,
                    BytesReclaimed = result.BytesReclaimed,
                    WhenUtc = DateTime.UtcNow,
                    Outcome = result.Outcome,
                    Error = result.Error,
                    BitExact = step.Kind == HousekeepingKind.TranscodePreservedAudio ? result.BitExact : null,
                    SourceHash = step.Kind == HousekeepingKind.TranscodePreservedAudio ? result.SourceHash : null,
                    OutputHash = step.Kind == HousekeepingKind.TranscodePreservedAudio ? result.OutputHash : null,
                }));
            }
            catch (Exception ex)
            {
                // The action already happened. Losing its record is bad and is logged loudly, but it
                // must not turn one unwritable manifest into a failed pass for every other recording.
                Log.Error($"[Housekeeper] could not record {result.Kind} {result.File} in {dir}", ex);
            }
        }

        /// <summary>
        /// When a recording's age starts (issues #235, Review Gate on PR #236).
        ///
        /// A captured recording: <see cref="Manifest.CreatedUtc"/>, when it was recorded.
        ///
        /// An IMPORTED one: when it entered the library, NOT when the source file was made. Its
        /// CreatedUtc is the source file's date, so a talk recorded two years ago and imported today
        /// would otherwise be deleted on the next pass. <see cref="Manifest.ImportedUtc"/> when the
        /// import recorded it; for an import made before that field existed, the creation time of its
        /// manifest.json on disk - the moment the import wrote it. A copy of the folder only makes that
        /// time later, the direction that keeps.
        ///
        /// Null, with the reason, when no trustworthy date exists: no tier is applied to it.
        /// </summary>
        internal static DateTime? AgeBasisUtc(string dir, Manifest manifest, out string why)
        {
            why = "";
            const DateTimeStyles Utc = DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal;
            if (manifest.Imported)
            {
                if (!string.IsNullOrEmpty(manifest.ImportedUtc))
                {
                    if (DateTime.TryParse(manifest.ImportedUtc, CultureInfo.InvariantCulture, Utc, out DateTime imported)) return imported;
                    why = $"ImportedUtc is '{manifest.ImportedUtc}', which is not a date";
                    return null;
                }
                string file = Path.Combine(dir, ManifestStore.FileName);
                if (!File.Exists(file))
                {
                    why = "an imported recording with no ImportedUtc and no manifest.json to date it by";
                    return null;
                }
                return File.GetCreationTimeUtc(file);
            }

            if (DateTime.TryParse(manifest.CreatedUtc, CultureInfo.InvariantCulture, Utc, out DateTime created)) return created;
            why = $"CreatedUtc is '{manifest.CreatedUtc}', which is not a date";
            return null;
        }

        /// <summary>
        /// Read the manifest-named transcript and say whether its text is usable (issue #243). False
        /// when the manifest names none, the file is not on disk, or it holds no segment with text
        /// (<see cref="HousekeepingPlan.IsUsableTranscriptJson"/>). A read that fails is logged and
        /// answers false - the direction that KEEPS the recording's large
        /// files, the same way a file that cannot be sized is left out of the pass entirely.
        /// </summary>
        private static bool ReadTranscriptHasText(string dir, string name, Manifest manifest, IReadOnlyDictionary<string, long> files)
        {
            if (string.IsNullOrWhiteSpace(manifest.Transcript)) return false;
            if (!files.ContainsKey(manifest.Transcript!)) return false;

            try
            {
                return HousekeepingPlan.IsUsableTranscriptJson(File.ReadAllText(Path.Combine(dir, manifest.Transcript!)));
            }
            catch (Exception ex)
            {
                Log.Warn($"[Housekeeper] {name}: could not read the transcript {manifest.Transcript} - {ex.Message}; "
                       + "treating it as not usable, so its large files are kept");
                return false;
            }
        }

        /// <summary>One recording, read once.</summary>
        private sealed class LoadedRecording
        {
            public string Path { get; init; } = "";
            public string Name { get; init; } = "";
            public Manifest Manifest { get; init; } = new();
            public Dictionary<string, long> Files { get; init; } = new(StringComparer.OrdinalIgnoreCase);
            public int AgeDays { get; init; }

            /// <summary>True only when the manifest-named transcript was read and its text is usable
            /// (issue #243). The planner is told this; it never reads a file.</summary>
            public bool TranscriptHasText { get; init; }
        }

        /// <summary>
        /// Read one directory, or return null when it is not a recording this pass can reason about.
        ///
        /// A directory with no manifest is not a recording. A manifest whose CreatedUtc cannot be parsed
        /// has no age, and a tier keyed on age cannot be applied to it - so it is skipped and said so,
        /// rather than being given a guessed age. Guessing here would mean deleting an owner's preserved
        /// original on the strength of a date this code invented.
        /// </summary>
        private static LoadedRecording? Load(string dir, DateTime nowUtc)
        {
            string name = Path.GetFileName(dir);
            if (!File.Exists(Path.Combine(dir, ManifestStore.FileName))) return null;

            Manifest manifest;
            try
            {
                manifest = Manifest.Load(dir);
            }
            catch (Exception ex)
            {
                Log.Warn($"[Housekeeper] skipping {name}: its manifest could not be read - {ex.Message}");
                return null;
            }

            DateTime? basis = AgeBasisUtc(dir, manifest, out string why);
            if (basis is null)
            {
                Log.Warn($"[Housekeeper] skipping {name}: {why}, so this recording has no age to apply a tier to");
                return null;
            }
            DateTime created = basis.Value;

            var files = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(dir, path).Replace('\\', '/');
                try
                {
                    files[rel] = new FileInfo(path).Length;
                }
                catch (Exception ex)
                {
                    // A file whose size cannot be read is a file this pass will not act on: every step
                    // is keyed on a name present in this map, so omitting it removes it from
                    // consideration entirely, which is the safe direction.
                    Log.Warn($"[Housekeeper] {name}: could not size {rel} - {ex.Message}");
                }
            }

            return new LoadedRecording
            {
                Path = dir,
                Name = name,
                Manifest = manifest,
                Files = files,
                TranscriptHasText = ReadTranscriptHasText(dir, name, manifest, files),
                AgeDays = Math.Max(0, (int)(nowUtc - created).TotalDays),
            };
        }
    }
}
