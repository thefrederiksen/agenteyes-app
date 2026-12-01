using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using AgentEyes;
using AgentEyes.Setup.Engine;

namespace AgentEyes.App
{
    public partial class App : Application
    {
        private static readonly string CrashLog =
            Path.Combine(Path.GetTempPath(), "AgentEyes-crash.log");

        private Mutex? _mutex;
        private Config? _cfg;
        private RecordingService? _service;
        private RestServer? _rest;
        private RepairService? _repair;
        private TrayHost? _tray;
        private AlwaysOnController? _alwaysOn;
        /// <summary>Issue #98: the recording HUD's shown/hidden state, shared by the window and the tray.</summary>
        private readonly RecordingIndicator _indicator = new();
        private MainWindow? _window;
        private TestPanel? _tests;
        private KeyboardHook? _captureRegionHook;
        private KeyboardHook? _captureFullHook;
        /// <summary>The planned-stop channel the setup engine asks this process to quit through (issue #86).</summary>
        private IDisposable? _quitListener;

        /// <summary>Raised on the UI thread after a capture (shortcut or API) is saved, so the
        /// Capture gallery refreshes live (issue #64). Payload is the saved PNG path.</summary>
        internal event Action<string>? CaptureSaved;

        protected override void OnStartup(StartupEventArgs e)
        {
            // Issue #61: this type is ALSO constructed by the test suite, purely to reach the
            // brushes and styles in App.xaml - the preset editor's markup cannot be parsed without
            // them. WPF runs OnStartup when it does, and everything below then started up inside
            // the test runner: the single-instance lock, the tray icon, the control interface on
            // the live port, the repair and housekeeping timers, the update checker - against the
            // person's real configuration and real recordings. When their own copy was already
            // running it also put a modal "AgentEyes is already running" box on their screen, every
            // time the suite ran. None of what follows belongs to anybody but the application, so
            // when this is not the application, it does none of it.
            // Which assembly's entry point started this process - NOT what the file on disk is
            // called. The release is published as AgentEyesApp-win-x64.exe, so a file-name test
            // would make the downloaded release start and do nothing; the same for a renamed exe.
            var hostName = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
            var appName = typeof(App).Assembly.GetName().Name;
            if (!ApplicationHost.IsTheApplication(hostName, appName))
            {
                AgentEyes.Log.Info($"startup skipped: the AgentEyes application object was built inside "
                    + $"'{hostName}', which is not the application ('{appName}'). Nothing was started.");
                base.OnStartup(e);
                return;
            }

            // Single instance: only one process owns the tray + API port.
            _mutex = new Mutex(initiallyOwned: true, "AgentEyes-singleinstance", out bool created);
            if (!created)
            {
                // Issue #61: a refused second instance used to leave NOTHING in the log but the
                // "app exit" line from OnExit - indistinguishable from a normal shutdown - so weeks
                // of these popups could not be traced back to whatever kept launching them. Say so
                // explicitly, with the command line, BEFORE anything else happens.
                // The policy is asked for the host as well, not just the arguments: it is the
                // second line of defence for any OTHER program that builds this object. Reaching
                // here at all means the check above already said this process IS the application.
                var response = SecondInstancePolicy.Decide(e.Args, hostName, appName);
                AgentEyes.Log.Warn("second instance refused: another AgentEyes already holds the "
                    + $"single-instance lock. response={response}, host={hostName}, app={appName}, "
                    + $"commandLine={Environment.CommandLine}");

                // A modal box is only right when a person is sitting there waiting for a window. A
                // launch that asked to start hidden has nobody to tell, and a dialog it throws lands
                // on top of whatever the person is actually doing - and blocks until it is clicked.
                if (response == SecondInstanceResponse.TellThePerson)
                    MessageBox.Show("AgentEyes is already running (see the system tray).", "AgentEyes");

                Shutdown();
                return;
            }

            // Tray app: do not exit when the window closes.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            AppDomain.CurrentDomain.UnhandledException += (_, ev) => Log(ev.ExceptionObject as Exception, "AppDomain");
            DispatcherUnhandledException += OnDispatcherUnhandled;

            base.OnStartup(e);

            try
            {
                StorageMigration.Run();   // qa-record -> AgentEyes folders, one time
                _cfg = Config.Load();
                _service = new RecordingService();
                // Issue #33: a live preview feed is a second output on the recording's own ffmpeg, so
                // it has to be asked for BEFORE the recording starts. This carries the person's
                // persisted "show preview" choice into the first recording of the session; the HUD
                // updates it whenever they change their mind. Left false - the default - a recording
                // is byte-for-byte the recording it was before the feature existed (AC11).
                _service.PreviewArmed = _cfg.HudPreviewVisible;

                // Issue #151: the post-recording sequence is wired ONCE, here, so it is identical on
                // every stop path - including this process's normal shape, which is --tray with no
                // MainWindow at all. Every caller that stops a kept recording goes through
                // RecordingStop.Keep; nothing re-implements the sequence.
                PostRecordingPlugins.Configure(_cfg);

                if (_cfg.ApiEnabled)
                {
                    try { _rest = new RestServer(_service, _cfg.Port,
                            file => Dispatcher.BeginInvoke(() => CaptureSaved?.Invoke(file)),
                            () => _cfg!.CaptureSaveFolder); _rest.Start(); }
                    catch (Exception ex) { AgentEyes.Log.Error("REST start failed", ex); }
                }

                // Issue #142: the repair passes (missing titles, missing thumbnails) belong to the
                // APP, not to the window. The app is normally started with --tray and never builds
                // MainWindow, and recordings are driven through the REST API above just as often as
                // through the UI - a repair timer owned by the window did not exist in either case.
                _repair = new RepairService(() => _service!.IsRecording);

                // Issues #55, #56: housekeeping reads its settings FRESH on every pass, so changing
                // them in Settings takes effect at the next 15-minute tick rather than at the next
                // restart. This is an always-on app; a restart may be days away.
                _repair.HousekeepingSettings = () => _cfg!.HousekeepingSettings();
                _repair.Start();

                // The Control API is started above, before the RepairService exists, so it is handed
                // its housekeeping hooks here rather than in its constructor.
                if (_rest != null)
                {
                    _rest.HousekeepingSettings = () => _cfg!.HousekeepingSettings();
                    _rest.HousekeepingLastReport = () => _repair!.LastHousekeepingReport;
                    _rest.HousekeepingRunNow = () => _repair!.RunHousekeepingNowAsync("api");
                    _rest.HousekeepingPreviewNow = () =>
                    {
                        var preview = _cfg!.HousekeepingSettings();
                        preview.ReportOnly = true;
                        // An explicit request, like the Storage tab's Preview: it runs even with the
                        // automatic clean-up off, so the two previews agree (Review Gate on PR #236).
                        preview.Enabled = true;
                        return _repair!.RunHousekeepingNowAsync("api-preview", preview);
                    };
                }

                // Issue #66: always-on recording. One controller for the page, the tray and the API.
                _alwaysOn = new AlwaysOnController(_service, _cfg);
                if (_rest != null) _rest.AlwaysOn = _alwaysOn;

                // Issue #264: what makes a recordings-folder move or switch unsafe right now.
                var svcForBusy = _service;
                var aoForBusy = _alwaysOn;
                // StateUnderLock waits out a start in flight; the probe is only ever run off the UI thread.
                RecordingsFolderUi.BusyReason = () => RecordingsFolderUi.BusyReasonFor(
                    svcForBusy.StateUnderLock(), aoForBusy.IsOn, aoForBusy.Busy, PostRecording.IsBusy);
                ReportMissingRecordingsFolder();

                _tray = new TrayHost(_service, _cfg, ShowWindow, ShowTests, _alwaysOn, ShowAlwaysOn, _indicator, ShowTakes);
                if (_rest != null) _rest.ShowTakes = () => Dispatcher.BeginInvoke(ShowTakes);
                InstallCaptureHooks();

                // Issue #86: the setup engine (an update from the CLI, the wizard or this app's own
                // AutoUpdate) asks this process to quit through a named event instead of killing it -
                // CloseMainWindow never reached a tray app. The request takes the tray's own quit path,
                // so a recording in progress is stopped cleanly and always-on hands its open clip over.
                var tray = _tray;
                _quitListener = QuitRequest.Listen(() =>
                    Dispatcher.BeginInvoke(() => tray.QuitRequested("the setup engine asked for a planned stop")));

                // Auto-update (opt-out in Settings): on startup, quietly ask the public releases repo
                // for the latest version; if newer, hand the update to the setup CLI, which stops this
                // app, replaces the files and starts it again (issue #86) - or, while a recording session
                // is active, surface a single non-blocking tray balloon and wait. No modal nagging.
                UpdateChecker.UpdateWaiting = _tray.NotifyUpdateWaiting;
                UpdateChecker.InfoNotice = _tray.ShowInfo;
                // Issue #107: this process never serves from replaced files. Tell UpdateChecker how to see
                // an active session (so it defers the handover) and complete a deferred handover when a
                // recording session ends.
                UpdateChecker.SessionActive = IsSessionActive;
                _service.RecordingStopped += UpdateChecker.OnSessionEnded;
                // Issue #152: the capture ending is NOT the app going idle - the mux, the
                // transcription and the title run for minutes afterwards, and a restart fired into
                // that gap left the recording with raw media and no transcript. This is the honest
                // "nothing is in flight any more" signal, so a deferred restart waits for the WORK.
                PostRecording.WorkIdle += UpdateChecker.OnSessionEnded;
                if (_cfg.AutoUpdate) UpdateChecker.AutoCheckOnStartup();

                // Issue #61: the spelling of the hidden-start flags lives in LaunchArguments, so the
                // app and the auto-update restart cannot drift apart on what "start hidden" means.
                // It survives restarts: if it was on, it comes back on (in the background).
                _alwaysOn.RestoreOnStartup();

                bool startHidden = LaunchArguments.AsksForHiddenStart(e.Args);
                AgentEyes.Log.Info($"app started (hidden={startHidden}, api={(_rest != null ? _rest.Url : "off")})");

                // First-run / signed-out gate (issue #87): AgentEyes runs only on DevThrottle. With no
                // stored credential, prompt sign-in up front so transcription and AI work. If dismissed,
                // the app still runs but hosted features fail explicitly until the user signs in.
                if (!startHidden && !AgentEyes.DevThrottle.DevThrottleAccount.IsSignedIn)
                {
                    try { DevThrottleSignInWindow.Prompt(null); }
                    catch (Exception ex) { AgentEyes.Log.Error("DevThrottle sign-in gate failed", ex); }
                }

                if (!startHidden) ShowWindow();
            }
            catch (Exception ex)
            {
                Log(ex, "startup");
                MessageBox.Show("AgentEyes could not start. See the log:\n" + AgentEyes.Log.CurrentFile, "AgentEyes");
                Shutdown(1);
            }
        }

        /// <summary>
        /// Issue #107: true while a session would be destroyed by a restart. Read by the background
        /// update thread to DEFER an applied update's restart rather than truncate work in flight.
        /// Uses only thread-safe primitives (a volatile state string via
        /// <see cref="RecordingService.IsRecording"/>, an interlocked count via
        /// <see cref="PostRecording.IsBusy"/>) so it is safe off the UI thread.
        ///
        /// Issue #152 widened it from "recording" to "recording OR post-processing"
        /// (<see cref="SessionReadiness.IsBusy"/>): capture stops in a second, but the mux,
        /// transcription and title that follow it run for minutes, and a restart in that window
        /// stranded the recording.
        /// </summary>
        private bool IsSessionActive() =>
            SessionReadiness.IsBusy(_service?.IsRecording ?? false, PostRecording.IsBusy);

        // ---- capture (issue #64) ------------------------------------------

        /// <summary>
        /// Issue #264, AC10: a configured recordings folder that is missing at startup (unmounted drive,
        /// OneDrive not signed in) is logged and SHOWN, and recording is refused (RecordingGuard) - the
        /// folder is never created and the default is never used in its place.
        /// </summary>
        private void ReportMissingRecordingsFolder()
        {
            string? message = RecordingsFolderSetting.MissingFolderMessage();
            if (message == null)
            {
                AgentEyes.Log.Info($"[App] ReportMissingRecordingsFolder: recordings folder is {RecordingPaths.Root}");
                return;
            }
            AgentEyes.Log.Error("[App] ReportMissingRecordingsFolder: " + message);
            // After startup finishes, so the message never holds up the tray, the API or always-on restore.
            Dispatcher.BeginInvoke(() => MessageBox.Show(message, "AgentEyes - recordings folder missing",
                MessageBoxButton.OK, MessageBoxImage.Error));
        }

        /// <summary>Arm both capture shortcuts (region + full-screen). The WH_KEYBOARD_LL
        /// callback must stay fast, so the real capture work is queued
        /// to the next dispatcher frame with BeginInvoke (issue #35).</summary>
        private void InstallCaptureHooks()
        {
            _captureRegionHook = ArmCaptureHook(_cfg!.CaptureRegionTrigger, "region",
                () => Dispatcher.BeginInvoke(CaptureRegionInteractive));
            _captureFullHook = ArmCaptureHook(_cfg.CaptureFullTrigger, "full-screen",
                () => Dispatcher.BeginInvoke(() => CaptureFullScreenAndNotify(1)));
        }

        private static KeyboardHook? ArmCaptureHook(string trigger, string label, Action onActivated)
        {
            try
            {
                var hook = new KeyboardHook(TriggerSpec.Parse(trigger));
                hook.Activated += onActivated;
                hook.Install();
                AgentEyes.Log.Info($"capture {label} shortcut armed: {trigger}");
                return hook;
            }
            catch (Exception ex)
            {
                // No silent degradation: the user must know the shortcut is dead.
                AgentEyes.Log.Error($"capture {label} hook install failed", ex);
                MessageBox.Show($"The {label} capture shortcut could not be installed.\n\n"
                    + ex.Message + "\n\nSee the log: " + AgentEyes.Log.CurrentFile,
                    "AgentEyes", MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }
        }

        /// <summary>Live trigger change from the Capture view (issue #64): drop both hooks and
        /// re-arm from the saved config. No restart needed.</summary>
        internal void ReArmCaptureHooks()
        {
            try { _captureRegionHook?.Dispose(); } catch { }
            try { _captureFullHook?.Dispose(); } catch { }
            _captureRegionHook = null;
            _captureFullHook = null;
            InstallCaptureHooks();
        }

        /// <summary>Region snip: show the in-app overlay, and if the user completes a selection
        /// capture that rectangle (to clipboard + PNG). Esc cancels with no file written. Runs on
        /// the UI thread (overlay is WPF).</summary>
        internal void CaptureRegionInteractive()
        {
            try
            {
                AgentEyes.Log.Info("capture: region shortcut -> overlay");
                var rect = RegionOverlay.Select();
                if (rect == null)
                {
                    AgentEyes.Log.Info("capture: region cancelled (no file written)");
                    return;
                }
                var info = CaptureService.CaptureRegion(rect.Value, _cfg!.CaptureSaveFolder);
                CaptureSaved?.Invoke(info.File);
            }
            catch (Exception ex)
            {
                AgentEyes.Log.Error("capture region failed", ex);
                MessageBox.Show("The region capture failed.\n\n" + ex.Message, "AgentEyes");
            }
        }

        /// <summary>Full-screen snip of the given monitor (to clipboard + PNG).</summary>
        internal void CaptureFullScreenAndNotify(int screen)
        {
            try
            {
                var info = CaptureService.CaptureFullScreen(screen, _cfg!.CaptureSaveFolder);
                CaptureSaved?.Invoke(info.File);
            }
            catch (Exception ex)
            {
                AgentEyes.Log.Error("capture full-screen failed", ex);
                MessageBox.Show("The full-screen capture failed.\n\n" + ex.Message, "AgentEyes");
            }
        }

        private void ShowWindow()
        {
            if (_window == null)
            {
                _window = new MainWindow(_service!, _cfg!, ShowTests, _repair!, _alwaysOn, _indicator);
                _window.Closing += (_, ev) => { ev.Cancel = true; _window!.Hide(); };  // close = hide to tray
            }
            _window.Show();
            _window.WindowState = WindowState.Normal;
            _window.Activate();
        }

        /// <summary>The tray's "Always-on settings...": the main window, on the Always On page.</summary>
        private void ShowAlwaysOn()
        {
            ShowWindow();
            _window?.ShowAlwaysOnPage();
        }

        private TakesWindow? _takes;

        /// <summary>Issue #230: the Takes set-up window - one at a time, brought forward if open.</summary>
        private void ShowTakes()
        {
            try
            {
                AgentEyes.Log.Info("[App] ShowTakes");
                if (_takes == null)
                {
                    _takes = new TakesWindow(_service!);
                    _takes.Closed += (_, _) => _takes = null;
                }
                _takes.Show();
                if (_takes.WindowState == WindowState.Minimized) _takes.WindowState = WindowState.Normal;
                _takes.Activate();
            }
            catch (Exception ex)
            {
                AgentEyes.Log.Error("[App] ShowTakes FAILED", ex);
                MessageBox.Show("The Takes window could not be opened: " + ex.Message, "AgentEyes");
            }
        }

        private void ShowTests()
        {
            if (_tests == null)
            {
                _tests = new TestPanel(_service!);
                _tests.Closing += (_, ev) => { ev.Cancel = true; _tests!.Hide(); };  // keep state + any in-progress take
            }
            _tests.Show();
            _tests.WindowState = WindowState.Normal;
            _tests.Activate();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // Issue #152: say so when the process is going away with work still in flight, so the
            // next log makes sense. It is not a data loss any more - the recovery pass finishes an
            // interrupted recording on the next launch - and exit is deliberately NOT blocked on a
            // transcription that can take minutes.
            if (PostRecording.IsBusy)
            {
                AgentEyes.Log.Info($"app exit: {PostRecording.WorkInFlight} post-recording job(s) still in flight; "
                    + "they will be resumed by the recovery pass on the next start");
            }
            PostRecording.WorkIdle -= UpdateChecker.OnSessionEnded;
            try { _quitListener?.Dispose(); } catch { }

            try { _captureRegionHook?.Dispose(); } catch { }
            try { _captureFullHook?.Dispose(); } catch { }
            // Issue #66: finish the piece being written. Always-on stays enabled in config.json, so the
            // next start brings it back - and (issue #86) the clip being kept is handed over to that
            // start rather than closed here, so an update's restart does not split it.
            try { _tray?.ShowAlwaysOnExitWait(); }
            catch (Exception ex) { AgentEyes.Log.Error("app exit: showing the always-on exit wait failed", ex); }
            try { _alwaysOn?.ShutdownForExit(); }
            catch (Exception ex) { AgentEyes.Log.Error("app exit: stopping always-on failed", ex); }
            try { _alwaysOn?.Dispose(); } catch { }
            try { _repair?.Dispose(); } catch { }
            try { _rest?.Dispose(); } catch { }
            try { _tray?.Dispose(); } catch { }
            try { _mutex?.ReleaseMutex(); } catch { }
            try { _mutex?.Dispose(); } catch { }
            // The recording HUD saves its preview choices and its position WITHOUT blocking the UI
            // thread (issue #33), so a save made moments before exit may still be in flight. Bounded
            // on purpose: the writer is allowed to be stuck in a filesystem call, and exit is not.
            try { Config.FlushPendingSave(2000); }
            catch (Exception ex)
            {
                AgentEyes.Log.Warn($"app exit: flushing the config failed - {ex.Message}");
            }
            // The preview never waits for the log (issue #33; Review Gate round 2 on PR #39), so a
            // line said moments before exit may still be in the appender's hands. Bounded for the
            // same reason the config flush is: the appender is allowed to be stuck in a filesystem
            // call, and exit is not.
            if (!AgentEyes.Preview.PreviewLog.Settle(1000))
                AgentEyes.Log.Warn("app exit: the preview log appender still had lines in hand; "
                                   + "they were not waited out.");
            AgentEyes.Log.Info("app exit");
            base.OnExit(e);
        }

        private void OnDispatcherUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            Log(e.Exception, "Dispatcher");
            MessageBox.Show("Something went wrong - it has been logged and the app will keep running.\n\n"
                + e.Exception.Message + "\n\nLog: " + AgentEyes.Log.CurrentFile, "AgentEyes");
            e.Handled = true;
        }

        private static void Log(Exception? ex, string where)
        {
            AgentEyes.Log.Error($"unhandled ({where})", ex);
            try { File.WriteAllText(CrashLog, $"[{where}] {DateTime.Now:o}\n{ex}"); }
            catch { }
        }
    }
}
