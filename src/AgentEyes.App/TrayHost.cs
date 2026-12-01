using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;
using AgentEyes;
using AgentEyes.AlwaysOn;

namespace AgentEyes.App
{
    /// <summary>
    /// System-tray presence: a NotifyIcon with quick actions that drive the shared RecordingService.
    /// The app lives here even when the window is hidden.
    /// </summary>
    internal sealed class TrayHost : IDisposable
    {
        private readonly WinForms.NotifyIcon _icon;
        private readonly WinForms.ContextMenuStrip _menu;
        private readonly RecordingService _svc;
        private readonly Config _cfg;
        private readonly Action _showWindow;
        private readonly Action _showTests;
        private readonly Action? _showTakes;
        private readonly AlwaysOnController? _alwaysOn;
        private readonly Action _showAlwaysOn;
        private readonly RecordingIndicator _indicator;

        /// <summary>Issue #98: the dot follows a normal recording from ANY start path (window, tray,
        /// REST API). RecordingService raises nothing on start and nothing on a failed stop, so the
        /// tray reads IsRecording once a second - the dot never claims a recording that has ended.</summary>
        private readonly System.Windows.Threading.DispatcherTimer _recordingPoll =
            new() { Interval = TimeSpan.FromSeconds(1) };
        private bool _lastRecording;
        private WinForms.ToolStripMenuItem _showIndicatorItem = null!;

        // Issue #66: the tray icon carries always-on's state as a dot on its corner. Built once.
        private readonly Drawing.Icon _iconOff;
        private readonly Drawing.Icon _iconListening;
        private readonly Drawing.Icon _iconKeeping;
        private readonly Drawing.Icon _iconPaused;
        private WinForms.ToolStripMenuItem _alwaysOnPauseItem = null!;
        private WinForms.ToolStripSeparator _alwaysOnSeparator = null!;

        private WinForms.ToolStripMenuItem _statusItem = null!;
        private WinForms.ToolStripMenuItem _recordItem = null!;
        private WinForms.ToolStripMenuItem _installUpdateItem = null!;
        /// <summary>The version waiting to be installed (issue #86), or null when none waits.</summary>
        private string? _waitingVersion;

        /// <summary>Quit was clicked while a recording was in progress and the post-recording
        /// sequence is still finishing. UI thread only.</summary>
        private bool _quitting;

        /// <summary>Shutdown has already been requested. UI thread only.</summary>
        private bool _shuttingDown;
        private bool _exitWait;
        private string? _shownStartError;

        public TrayHost(RecordingService svc, Config cfg, Action showWindow, Action showTests,
            AlwaysOnController? alwaysOn = null, Action? showAlwaysOn = null, RecordingIndicator? indicator = null,
            Action? showTakes = null)
        {
            _svc = svc; _cfg = cfg; _showWindow = showWindow; _showTests = showTests;
            _showTakes = showTakes;
            _alwaysOn = alwaysOn;
            _indicator = indicator ?? new RecordingIndicator();
            _showAlwaysOn = showAlwaysOn ?? showWindow;

            _iconOff = AppIcon();
            _iconListening = TrayDot.Compose(_iconOff, TrayDot.Red, centre: null);
            _iconKeeping = TrayDot.Compose(_iconOff, TrayDot.Red, centre: Drawing.Color.White);
            _iconPaused = TrayDot.Compose(_iconOff, TrayDot.Grey, centre: null);

            _menu = BuildMenu();
            _icon = new WinForms.NotifyIcon
            {
                Icon = _iconOff,
                Text = "AgentEyes",
                Visible = true,
                ContextMenuStrip = _menu,
            };
            // Single left-click opens the window (issue #12); DoubleClick kept for users who still double-click.
            _icon.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) _showWindow(); };
            _icon.DoubleClick += (_, _) => _showWindow();
            _icon.BalloonTipClicked += (_, _) => InstallUpdateNow();
            _menu.Opening += (_, _) => RefreshMenu();

            if (_alwaysOn != null)
            {
                // Changed arrives on a background thread; the icon belongs to the UI thread.
                _alwaysOn.Changed += () =>
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshIcon));
            }
            // Issue #98: the indicator's Changed is raised on the UI thread (a HUD click or this menu).
            _indicator.Changed += RefreshIcon;
            _recordingPoll.Tick += (_, _) => RefreshIcon();
            _recordingPoll.Start();
            RefreshIcon();
        }

        /// <summary>
        /// Put the recording state on the tray icon and its tooltip. Issue #98: a normal recording in
        /// progress = solid red dot, whatever always-on is doing, and the tooltip says so (and whether
        /// its indicator is hidden). Otherwise issue #66's always-on dot: solid red = listening, red
        /// with a white centre = keeping a clip, grey = paused (or retrying a failed capture - the dot
        /// never claims a recording that is not happening), no dot = off. UI thread.
        /// </summary>
        private void RefreshIcon()
        {
            // Once exit has begun the icon says "writing the clip, then quitting"; nothing overwrites it.
            if (_quitting || _shuttingDown || _exitWait) return;
            bool recording = _svc.IsRecording;
            var s = _alwaysOn?.Status();
            var kind = TrayDot.Choose(recording, s?.State);
            var icon = kind switch
            {
                // A normal recording reuses always-on's solid red: red means "recording" on this icon.
                TrayIconKind.Recording or TrayIconKind.Listening => _iconListening,
                TrayIconKind.Keeping => _iconKeeping,
                TrayIconKind.Paused => _iconPaused,
                _ => _iconOff,
            };
            if (!ReferenceEquals(icon, _icon.Icon) || recording != _lastRecording)
                Log.Info($"[TrayHost] RefreshIcon: tray dot -> {kind} (recording={recording}, indicatorHidden={_indicator.IsHidden})");
            _lastRecording = recording;
            _icon.Icon = icon;
            if (recording)
            {
                _icon.Text = TrayDot.RecordingTooltip(_svc.Status().ElapsedSeconds, _indicator.IsHidden);
                return;
            }
            if (_alwaysOn == null || s == null)
            {
                _icon.Text = "AgentEyes";
                return;
            }
            string text = TrayDot.Tooltip(s);
            // A start that failed - above all a restore at app start, where nobody is looking at the
            // page - is said on the tray, once per reason, not only in the log (review of PR 69).
            string? err = _alwaysOn.LastStartError;
            if (s.State == AlwaysOnState.Off && err != null)
            {
                text = "AgentEyes: always-on did not start - " + err;
                if (text.Length > TrayDot.MaxTooltip) text = text.Substring(0, TrayDot.MaxTooltip - 3) + "...";
                if (err != _shownStartError)
                {
                    _shownStartError = err;
                    Log.Warn($"[TrayHost] RefreshIcon: telling the user always-on did not start: {err}");
                    _icon.ShowBalloonTip(10000, "Always-on did not start", err, WinForms.ToolTipIcon.Warning);
                }
            }
            _icon.Text = text;
        }

        /// <summary>
        /// Exit is about to wait for always-on to write the clip it was keeping (seconds). Keep the icon
        /// up and say so, whatever route the exit took - Quit, an update restart, the end of the Windows
        /// session. App.OnExit calls it; the icon goes when the tray is disposed. UI thread. Idempotent.
        /// </summary>
        public void ShowAlwaysOnExitWait()
        {
            if (_alwaysOn?.IsOn != true) return;
            _exitWait = true;
            Log.Info("[TrayHost] ShowAlwaysOnExitWait: the icon stays up while the always-on clip is written");
            _icon.Icon = _iconKeeping;
            _icon.Text = "AgentEyes: writing the always-on clip, then quitting";
            _icon.Visible = true;
        }

        /// <summary>A newer release is available but a recording session is in progress, so the update
        /// waits (issue #107). Show a single non-blocking balloon and reveal a tray item; the update is
        /// installed when the session ends, or now when the balloon or the item is clicked (issue #86:
        /// the setup engine stops this app, replaces the files and starts it again). UI thread.</summary>
        public void NotifyUpdateWaiting(string version)
        {
            _waitingVersion = version;
            _installUpdateItem.Text = $"Install update v{version} now (restarts AgentEyes)";
            _installUpdateItem.Visible = true;
            _icon.ShowBalloonTip(8000, "AgentEyes update ready",
                $"v{version} will be installed when the current recording finishes. Click here to install it now - AgentEyes restarts.",
                WinForms.ToolTipIcon.Info);
        }

        /// <summary>A non-blocking informational balloon (e.g. "you are up to date"). UI thread.</summary>
        public void ShowInfo(string title, string text) =>
            _icon.ShowBalloonTip(6000, title, text, WinForms.ToolTipIcon.Info);

        private void InstallUpdateNow()
        {
            if (_waitingVersion == null) return;
            Log.Info($"[TrayHost] InstallUpdateNow: v{_waitingVersion}");
            _waitingVersion = null;
            _installUpdateItem.Visible = false;
            UpdateChecker.InstallNow();
        }

        /// <summary>The exe's embedded icon (the product icon); generic app icon if extraction fails.</summary>
        private static System.Drawing.Icon AppIcon()
        {
            try
            {
                string? exe = Environment.ProcessPath;
                if (exe != null) return System.Drawing.Icon.ExtractAssociatedIcon(exe) ?? System.Drawing.SystemIcons.Application;
            }
            catch { }
            return System.Drawing.SystemIcons.Application;
        }

        private WinForms.ContextMenuStrip BuildMenu()
        {
            var menu = new WinForms.ContextMenuStrip();
            _statusItem = new WinForms.ToolStripMenuItem("Status: idle") { Enabled = false };
            menu.Items.Add(_statusItem);
            menu.Items.Add(new WinForms.ToolStripSeparator());

            // Issue #98: offered only while a recording's HUD is hidden by the person.
            _showIndicatorItem = new WinForms.ToolStripMenuItem("Show recording indicator", null,
                (_, _) => Safe(_indicator.Show)) { Visible = false };
            menu.Items.Add(_showIndicatorItem);

            menu.Items.Add(new WinForms.ToolStripMenuItem("Show window", null, (_, _) => _showWindow()));
            if (_showTakes != null)
                menu.Items.Add(new WinForms.ToolStripMenuItem("Takes...", null, (_, _) => _showTakes()));
            menu.Items.Add(new WinForms.ToolStripMenuItem("Tests...", null, (_, _) => _showTests()));
            menu.Items.Add(new WinForms.ToolStripMenuItem("Quick screenshot", null, (_, _) => Safe(() => _svc.Screenshot(PrimaryScreen(), null))));

            _recordItem = new WinForms.ToolStripMenuItem("Start recording", null, (_, _) => ToggleRecord());
            menu.Items.Add(_recordItem);

            // Issue #66: always-on's own items.
            _alwaysOnSeparator = new WinForms.ToolStripSeparator();
            menu.Items.Add(_alwaysOnSeparator);
            _alwaysOnPauseItem = new WinForms.ToolStripMenuItem("Pause always-on", null, (_, _) => ToggleAlwaysOnPause());
            menu.Items.Add(_alwaysOnPauseItem);
            menu.Items.Add(new WinForms.ToolStripMenuItem("Open clips folder", null, (_, _) => OpenClipsFolder()));
            menu.Items.Add(new WinForms.ToolStripMenuItem("Always-on settings...", null, (_, _) => _showAlwaysOn()));

            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add(new WinForms.ToolStripMenuItem("Open recordings folder", null, (_, _) => OpenFolder()));
            menu.Items.Add(new WinForms.ToolStripMenuItem("Check for updates", null, (_, _) => UpdateChecker.CheckAndPrompt()));

            _installUpdateItem = new WinForms.ToolStripMenuItem("Install update now", null, (_, _) => InstallUpdateNow()) { Visible = false };
            menu.Items.Add(_installUpdateItem);

            var login = new WinForms.ToolStripMenuItem("Run at login") { Checked = Autostart.IsEnabled(), CheckOnClick = true };
            login.CheckedChanged += (_, _) => Safe(() => { Autostart.Set(login.Checked); _cfg.RunAtLogin = login.Checked; _cfg.Save(); });
            menu.Items.Add(login);

            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add(new WinForms.ToolStripMenuItem("Quit", null, (_, _) => Quit()));
            return menu;
        }

        private void RefreshMenu()
        {
            if (_quitting)
            {
                // Quit is waiting on the post-recording sequence (issue #151). Say so rather than
                // reporting "idle", which reads as "nothing is happening, it has hung".
                _statusItem.Text = "Finishing the recording before closing...";
                _recordItem.Enabled = false;
                return;
            }

            _showIndicatorItem.Visible = _indicator.CanShow;

            var s = _svc.Status();
            _statusItem.Text = s.State == "recording"
                ? $"Recording {(int)s.ElapsedSeconds / 60:D2}:{(int)s.ElapsedSeconds % 60:D2}  ({s.Mode})"
                : "Status: idle";
            _recordItem.Text = _svc.IsRecording ? "Stop recording" : $"Start recording ({LastPreset()?.Name ?? "no preset"})";

            // Pause/Resume only means something while always-on is on.
            string ao = _alwaysOn?.State ?? AlwaysOnState.Off;
            _alwaysOnPauseItem.Visible = ao != AlwaysOnState.Off;
            _alwaysOnPauseItem.Text = ao == AlwaysOnState.Paused ? "Resume always-on" : "Pause always-on";
            _alwaysOnPauseItem.Enabled = !(ao == AlwaysOnState.Paused && _svc.IsRecording);
        }

        /// <summary>Pause or resume always-on by hand. A hand pause stays until Resume; only a pause
        /// for a normal recording resumes by itself.</summary>
        private void ToggleAlwaysOnPause()
        {
            if (_alwaysOn == null) return;
            var task = _alwaysOn.State == AlwaysOnState.Paused
                ? _alwaysOn.ResumeAsync()
                : _alwaysOn.PauseAsync(AlwaysOnController.PausedByHand);
            task.ContinueWith(t =>
            {
                if (t.IsFaulted) Log.Error("[TrayHost] ToggleAlwaysOnPause FAILED", t.Exception);
            }, System.Threading.Tasks.TaskScheduler.Default);
        }

        // Quick-record from the tray uses the last-used preset (or the first one).
        private void ToggleRecord()
        {
            if (_svc.IsRecording) { StopInBackground(); return; }
            var preset = LastPreset();
            if (preset == null) { Safe(() => _svc.Screenshot(PrimaryScreen(), null)); return; }
            Safe(() =>
            {
                PresetCapture.Start(_svc, preset, _cfg);
                _cfg.LastUsedPresetId = preset.Id;
                _cfg.Save();
            });
        }

        private CapturePreset? LastPreset()
        {
            var presets = PresetStore.Load();
            return presets.FirstOrDefault(p => p.Id == _cfg.LastUsedPresetId) ?? presets.FirstOrDefault();
        }

        /// <summary>
        /// Stop a recording from the tray. The tray is the PRIMARY stop control - the app normally
        /// runs with --tray and never builds MainWindow - so this must produce exactly what a
        /// window-stopped or API-stopped recording produces. It used to call a bare
        /// <c>_svc.Stop()</c> and leave the recording as raw media with no mixed audio, no
        /// thumbnail, no transcript and no title (issue #151); it now goes through the one shared
        /// stop operation like every other keeping caller.
        /// </summary>
        private void StopInBackground()
        {
            // The directory is read BEFORE the stop: a failed stop leaves the service with no
            // session, and this is the only way left to name the recording (issue #153). The generic
            // Safe() wrapper is deliberately not used here - a lost recording must be logged as a
            // lost recording, not as "tray action".
            string? dir = _svc.Status().Dir;
            System.Threading.Tasks.Task.Run(() =>
            {
                try { RecordingStop.Keep(_svc); }
                catch (Exception ex) { Log.Error($"[TrayHost] stopping the recording FAILED (dir={dir ?? "(unknown)"})", ex); }
            });
        }

        private static int PrimaryScreen()
        {
            foreach (var m in Monitors.All()) if (m.Primary) return m.Index;
            return 1;
        }

        private void OpenFolder() => RecordingsFolderUi.Open(null);

        /// <summary>
        /// "Open clips folder". A missing configured recordings folder is refused, not created (issue
        /// #264, AC10) - and the refusal is SHOWN, not only logged, like "Open recordings folder".
        /// </summary>
        private void OpenClipsFolder()
        {
            Log.Info("[TrayHost] OpenClipsFolder");
            try { _alwaysOn?.OpenClipsFolder(); }
            catch (Exception ex)
            {
                Log.Error("[TrayHost] OpenClipsFolder FAILED", ex);
                System.Windows.MessageBox.Show(ex.Message, "Clips folder", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }
        }

        private static void Safe(Action a)
        {
            try { a(); } catch (Exception ex) { Log.Error("tray action", ex); }
        }

        /// <summary>
        /// Quit with a recording in progress used to call a bare <c>_svc.Stop()</c> inside an EMPTY
        /// catch: the recording was left as raw media with no post-processing, and if the stop threw
        /// nothing was written anywhere (issue #151). Now it stops through the one shared operation,
        /// finishes the post-recording sequence BEFORE the process exits - killing it mid-mux is
        /// exactly how a recording ends up as raw media - and logs any failure with the recording
        /// directory instead of swallowing it.
        ///
        /// UI thread. Feedback is immediate (a balloon and the tray status line); the waiting is
        /// done on a background task so the menu click never blocks.
        /// </summary>
        private void Quit()
        {
            if (_quitting)
            {
                // Clicked again while the sequence is running: the user is asking to go NOW.
                Log.Info("[TrayHost] Quit: clicked again while finishing - shutting down immediately");
                ShutdownNow();
                return;
            }
            if (!_svc.IsRecording) { ShutdownNow(); return; }

            _quitting = true;
            string? dir = _svc.Status().Dir;
            Log.Info($"[TrayHost] Quit: a recording is in progress (dir={dir ?? "(unknown)"}); finishing it before exit");
            _statusItem.Text = "Finishing the recording...";
            _icon.Text = "AgentEyes - finishing the recording";
            ShowInfo("AgentEyes is closing",
                "Finishing the recording (mixing, transcript, title) before it exits.");

            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var stopped = RecordingStop.Keep(_svc);
                    stopped.PostProcessing.GetAwaiter().GetResult();
                    Log.Info($"[TrayHost] Quit: post-recording finished for {stopped.Result.Dir}");
                }
                catch (Exception ex)
                {
                    Log.Error($"[TrayHost] Quit: stopping the recording FAILED (dir={dir ?? "(unknown)"})", ex);
                }
                finally
                {
                    // The user can click Quit a second time and shut the app down before this
                    // finishes, so the application may already be gone.
                    var app = System.Windows.Application.Current;
                    if (app != null) app.Dispatcher.BeginInvoke(new Action(ShutdownNow));
                    else Log.Info("[TrayHost] Quit: the app had already shut down");
                }
            });
        }

        /// <summary>
        /// A planned stop asked for from outside (issue #86): the setup engine is about to replace the
        /// files and start the app again, and asked this process to leave through <see cref="QuitRequest"/>
        /// instead of being killed. The engine waits a bounded time and then force-stops whatever is left,
        /// so the exit must be quick: a recording in progress is stopped and KEPT (its raw files and
        /// manifest are on disk within seconds), but the post-recording work that follows - mux,
        /// transcript, title - is not awaited here as the tray's own Quit does; App.OnExit logs it as
        /// in flight and the recovery pass finishes it on the very next start, which the engine's relaunch
        /// triggers (issue #152). Always-on then hands its open clip over in App.OnExit. UI thread.
        /// </summary>
        internal void QuitRequested(string why)
        {
            Log.Info($"[TrayHost] QuitRequested: {why}");
            if (_shuttingDown)
            {
                Log.Info("[TrayHost] QuitRequested: shutdown is already under way");
                return;
            }
            if (!_svc.IsRecording) { ShutdownNow(); return; }

            _quitting = true;
            string? dir = _svc.Status().Dir;
            Log.Info($"[TrayHost] QuitRequested: a recording is in progress (dir={dir ?? "(unknown)"}); keeping it, then exiting - "
                     + "its post-recording work resumes at the next start");
            _statusItem.Text = "Stopping the recording for a restart...";
            _icon.Text = "AgentEyes - stopping the recording for a restart";
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var stopped = RecordingStop.Keep(_svc);
                    Log.Info($"[TrayHost] QuitRequested: recording kept ({stopped.Result.Dir}); its post-recording work is left to the next start");
                }
                catch (Exception ex)
                {
                    Log.Error($"[TrayHost] QuitRequested: stopping the recording FAILED (dir={dir ?? "(unknown)"})", ex);
                }
                finally
                {
                    var app = System.Windows.Application.Current;
                    if (app != null) app.Dispatcher.BeginInvoke(new Action(ShutdownNow));
                    else Log.Info("[TrayHost] QuitRequested: the app had already shut down");
                }
            });
        }

        /// <summary>Take the tray icon down and end the process. UI thread. Idempotent: a forced
        /// second Quit and the finishing task's completion can both reach it.</summary>
        private void ShutdownNow()
        {
            if (_shuttingDown) return;
            _shuttingDown = true;
            Log.Info("[TrayHost] ShutdownNow: quitting");
            // With always-on on, exit waits for it to write its clip: the icon stays up and says so
            // (ShowAlwaysOnExitWait, from App.OnExit). Otherwise it goes now.
            if (_alwaysOn?.IsOn != true) _icon.Visible = false;
            System.Windows.Application.Current.Shutdown();
        }

        public void Dispose()
        {
            _recordingPoll.Stop();
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
            _iconListening.Dispose();
            _iconKeeping.Dispose();
            _iconPaused.Dispose();
            _iconOff.Dispose();
        }
    }
}
