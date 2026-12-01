using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentEyes.App
{
    /// <summary>
    /// The App side of the recordings-folder setting (issue #264): opening the folder without ever
    /// re-creating a missing configured one, and knowing whether the app is busy recording.
    /// </summary>
    internal static class RecordingsFolderUi
    {
        /// <summary>
        /// Why a move or a switch cannot run right now (a recording, always-on, or post-recording work
        /// is running), or null. Wired once at app start; null until then, which reads as "busy" so a
        /// dialog opened before the app finished starting can never move the folder under a recording.
        /// </summary>
        public static Func<string?>? BusyReason { get; set; }

        /// <summary>The busy reason now. Can block for as long as a recording start takes - call it off the UI thread.</summary>
        public static string? CurrentBusyReason()
        {
            var probe = BusyReason;
            if (probe == null) return "AgentEyes has not finished starting. Try again in a moment.";
            string? busy = probe();
            if (busy != null) return busy;
            // Issue #264 (review gate on PR #265): background work that writes the recordings folder -
            // a repair or housekeeping pass, a subtitle burn - holds it, and the move cannot begin until
            // it lets go. Shown here so the "Move recordings?" window says so before Move is pressed;
            // the move itself is refused atomically by RecordingGuard.TryBeginMove either way.
            var work = RecordingGuard.RootWork;
            return work.Count > 0 ? RecordingGuard.BusyRootMessage(work.Distinct().ToList()) : null;
        }

        /// <summary>The busy sentence for the app's state. Pure; unit-tested.</summary>
        public static string? BusyReasonFor(string recordingState, bool alwaysOnOn, bool alwaysOnBusy, bool postRecordingBusy)
        {
            if (recordingState != "idle")
                return "A recording is running. Stop it, then change the recordings folder.";
            if (alwaysOnOn || alwaysOnBusy)
                return "Always-on recording is running. Turn always-on off, then change the recordings folder.";
            if (postRecordingBusy)
                return "A recording is still being processed (transcription, title). Wait for it to finish, then change the recordings folder.";
            return null;
        }

        /// <summary>Open the recordings folder in Explorer. A missing configured folder is shown, never created.</summary>
        public static void Open(Window? owner)
        {
            Log.Info("[RecordingsFolderUi] Open");
            try
            {
                string root = RecordingsFolderSetting.PrepareToOpen();
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{root}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Log.Error("[RecordingsFolderUi] Open FAILED", ex);
                if (owner != null) MessageBox.Show(owner, ex.Message, "Recordings folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                else MessageBox.Show(ex.Message, "Recordings folder", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>
        /// "Switch without moving" (issue #264): change the setting, touch no file. Runs under the move
        /// guard with the busy check re-run inside it, exactly like a move, so no recording can start
        /// into the old folder between the check and the switch. Creates the chosen folder when it does
        /// not exist (the owner chose it; this is not the missing-folder case). Returns the refusal, or
        /// null when the folder switched. Blocks - call it off the UI thread.
        /// </summary>
        public static string? SwitchWithoutMoving(string from, string to)
        {
            Log.Info($"[RecordingsFolderUi] SwitchWithoutMoving: {from} -> {to}");
            // Issue #264: a switch excludes every background pass that writes the recordings folder,
            // exactly like a move - granted only when none holds it, and none can start until it ends.
            string? held = RecordingGuard.TryBeginMove(from, to, out var move);
            if (held != null)
            {
                Log.Info($"[RecordingsFolderUi] SwitchWithoutMoving: refused - {held}");
                return held;
            }
            using (move!)
            {
                string? busy = CurrentBusyReason();
                if (busy != null)
                {
                    Log.Info($"[RecordingsFolderUi] SwitchWithoutMoving: refused - {busy}");
                    return busy;
                }
                Directory.CreateDirectory(to);
                RecordingsFolderSetting.Set(SettingValueFor(to));
            }
            Log.Info($"[RecordingsFolderUi] SwitchWithoutMoving: done, root is {RecordingPaths.Root}");
            return null;
        }

        /// <summary>The setting value for a chosen folder: null when it IS the default (so the default keeps following Videos).</summary>
        public static string? SettingValueFor(string folder) =>
            RecordingsMover.SameFolder(folder, RecordingsFolderSetting.DefaultRoot) ? null : RecordingsFolderSetting.Normalize(folder);

        internal static T Res<T>(string key) => (T)Application.Current.FindResource(key);

        internal static TextBlock Line(string text, string brush = "DkText", double size = 12, double bottom = 4, string? automationId = null)
        {
            var t = new TextBlock
            {
                Text = text, Foreground = Res<Brush>(brush), FontSize = size,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, bottom),
            };
            if (automationId != null) AutomationProperties.SetAutomationId(t, automationId);
            return t;
        }
    }

    /// <summary>What the person chose in the "Move recordings?" window.</summary>
    internal enum RecordingsFolderChoice { Cancel, Move, Switch }

    /// <summary>
    /// "Move recordings?" (issue #264): From, To, the file count and size to move, a free-space check
    /// and a "nothing is recording" check, with Move recordings / Switch without moving / Cancel. A
    /// refusal replaces the Move button with the reason and the fix. Everything is measured off the
    /// UI thread; the window shows at once with "measuring...".
    /// </summary>
    internal sealed class MoveRecordingsWindow : Window
    {
        private readonly string _from;
        private readonly string _to;
        private readonly TextBlock _files;
        private readonly TextBlock _space;
        private readonly TextBlock _busy;
        private readonly TextBlock _refusal;
        private readonly Button _move;
        private readonly Button _switch;

        public RecordingsFolderChoice Choice { get; private set; } = RecordingsFolderChoice.Cancel;

        public MoveRecordingsWindow(string from, string to, bool isReset)
        {
            _from = from;
            _to = to;
            Log.Info($"[MoveRecordingsWindow] ctor: {from} -> {to} reset={isReset}");
            Title = "Move recordings?";
            Width = 640; SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            Background = RecordingsFolderUi.Res<Brush>("DkBg");
            FontFamily = new FontFamily("Segoe UI");
            SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
            AutomationProperties.SetAutomationId(this, "MoveRecordingsWindow");

            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(RecordingsFolderUi.Line(isReset ? "Reset the recordings folder to the default?" : "Move your recordings to the new folder?", size: 14, bottom: 12));
            panel.Children.Add(RecordingsFolderUi.Line("From:  " + from, automationId: "MoveFrom"));
            panel.Children.Add(RecordingsFolderUi.Line("To:      " + to, bottom: 10, automationId: "MoveTo"));
            _files = RecordingsFolderUi.Line("Recordings to move: measuring...", automationId: "MoveFiles");
            _space = RecordingsFolderUi.Line("Free space: measuring...", automationId: "MoveSpace");
            _busy = RecordingsFolderUi.Line("Nothing is recording: checking...", bottom: 10, automationId: "MoveBusy");
            _refusal = RecordingsFolderUi.Line("", brush: "DkAmber", bottom: 10, automationId: "MoveRefusal");
            _refusal.Visibility = Visibility.Collapsed;
            panel.Children.Add(_files);
            panel.Children.Add(_space);
            panel.Children.Add(_busy);
            panel.Children.Add(_refusal);
            panel.Children.Add(RecordingsFolderUi.Line(
                "Move copies every file, checks each one arrived whole, and only then deletes the old copy. "
                + "Switch without moving leaves the old recordings where they are; AgentEyes shows only the new folder.",
                brush: "DkDim", size: 11, bottom: 0));

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            _move = new Button { Content = "Move recordings", MinWidth = 130, Height = 30, IsEnabled = false, Style = RecordingsFolderUi.Res<Style>("DkPrimary") };
            _switch = new Button { Content = "Switch without moving", MinWidth = 160, Height = 30, IsEnabled = false, Margin = new Thickness(8, 0, 0, 0), Style = RecordingsFolderUi.Res<Style>("DkMini") };
            var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80, Height = 30, Margin = new Thickness(8, 0, 0, 0), Style = RecordingsFolderUi.Res<Style>("DkMini") };
            AutomationProperties.SetAutomationId(_move, "MoveRecordings");
            AutomationProperties.SetAutomationId(_switch, "MoveSwitchOnly");
            AutomationProperties.SetAutomationId(cancel, "MoveCancel");
            _move.Click += (_, _) => Finish(RecordingsFolderChoice.Move);
            _switch.Click += (_, _) => Finish(RecordingsFolderChoice.Switch);
            buttons.Children.Add(_move);
            buttons.Children.Add(_switch);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);
            Content = panel;

            Loaded += async (_, _) => await MeasureAsync();
        }

        private void Finish(RecordingsFolderChoice choice)
        {
            Log.Info($"[MoveRecordingsWindow] Finish: {choice}");
            Choice = choice;
            DialogResult = true;
            Close();
        }

        private async Task MeasureAsync()
        {
            Log.Info("[MoveRecordingsWindow] MeasureAsync: start");
            try
            {
                string? busy = await Task.Run(RecordingsFolderUi.CurrentBusyReason);
                _busy.Text = busy == null ? "Nothing is recording: OK" : "Nothing is recording: NO - " + busy;

                var m = await Task.Run(() =>
                {
                    string? nested = RecordingsMover.NestingRefusal(_from, _to);
                    if (nested != null) return (Plan: (RecordingsMovePlan?)null, Free: 0L, Nested: nested, Writable: (string?)null);
                    string? writable = RecordingsMover.WritableRefusal(_to);
                    var plan = RecordingsMover.Plan(_from, _to);
                    long free = writable == null ? RecordingsMover.FreeBytes(_to) : 0;
                    return (Plan: (RecordingsMovePlan?)plan, Free: free, Nested: (string?)null, Writable: writable);
                });
                string? conflictRefusal = m.Plan == null ? null : RecordingsMover.ConflictRefusal(m.Plan);

                string? spaceRefusal = null;
                if (m.Plan != null)
                {
                    _files.Text = $"Recordings to move: {m.Plan.FileCount} file(s), {RecordingsMover.Gb(m.Plan.TotalBytes)}"
                                + (m.Plan.BytesToCopy != m.Plan.TotalBytes ? $" ({RecordingsMover.Gb(m.Plan.BytesToCopy)} still to copy)" : "");
                    if (m.Writable == null)
                    {
                        spaceRefusal = RecordingsMover.SpaceRefusal(m.Plan.BytesToCopy, m.Free);
                        _space.Text = $"Free space: {RecordingsMover.Gb(m.Free)} free, {RecordingsMover.Gb(m.Plan.BytesToCopy)} needed - "
                                    + (spaceRefusal == null ? "OK" : "NOT ENOUGH");
                    }
                    else _space.Text = "Free space: not measured (the folder cannot be written to)";
                }
                else
                {
                    _files.Text = "Recordings to move: not measured";
                    _space.Text = "Free space: not measured";
                }

                // Busy, nesting and an unwritable folder refuse both actions; files already in the new
                // folder and too little space refuse only the move (switching moves nothing).
                string? hardRefusal = busy ?? m.Nested ?? m.Writable;
                string? refusal = hardRefusal ?? conflictRefusal ?? spaceRefusal;
                if (refusal != null)
                {
                    _refusal.Text = refusal;
                    _refusal.Visibility = Visibility.Visible;
                    _move.Visibility = Visibility.Collapsed;
                    Log.Info($"[MoveRecordingsWindow] MeasureAsync: move refused - {refusal}");
                }
                else _move.IsEnabled = true;
                if (hardRefusal != null) _switch.Visibility = Visibility.Collapsed;
                else _switch.IsEnabled = true;
                Log.Info("[MoveRecordingsWindow] MeasureAsync: done");
            }
            catch (Exception ex)
            {
                Log.Error("[MoveRecordingsWindow] MeasureAsync FAILED", ex);
                _refusal.Text = "The move could not be prepared: " + ex.Message;
                _refusal.Visibility = Visibility.Visible;
                _move.Visibility = Visibility.Collapsed;
                _switch.Visibility = Visibility.Collapsed;
            }
        }
    }

    /// <summary>
    /// The move itself, with progress (files and GB done of total, the current file) and Cancel
    /// (issue #264). Recording is refused for as long as this window runs the move. A cancelled or
    /// failed move leaves the setting on the old folder and deletes nothing.
    /// </summary>
    internal sealed class MoveProgressWindow : Window
    {
        private readonly string _from;
        private readonly string _to;
        private readonly ProgressBar _bar;
        private readonly TextBlock _counts;
        private readonly TextBlock _current;
        private readonly Button _cancel;
        private readonly CancellationTokenSource _cts = new();
        private bool _running;
        private volatile bool _committed;   // the setting has switched; set on the worker thread inside the commit

        /// <summary>The finished move, or null when it was cancelled or failed.</summary>
        public RecordingsMoveResult? Result { get; private set; }

        /// <summary>Why the move did not finish, or null when it did.</summary>
        public string? Failure { get; private set; }

        public MoveProgressWindow(string from, string to)
        {
            _from = from;
            _to = to;
            Log.Info($"[MoveProgressWindow] ctor: {from} -> {to}");
            Title = "Moving recordings";
            Width = 600; SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            Background = RecordingsFolderUi.Res<Brush>("DkBg");
            FontFamily = new FontFamily("Segoe UI");
            SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
            AutomationProperties.SetAutomationId(this, "MoveProgressWindow");

            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(RecordingsFolderUi.Line($"Moving recordings to {to}", size: 13, bottom: 10));
            _bar = new ProgressBar { Height = 8, Minimum = 0, Maximum = 1000, Margin = new Thickness(0, 0, 0, 8) };
            AutomationProperties.SetAutomationId(_bar, "MoveProgressBar");
            panel.Children.Add(_bar);
            _counts = RecordingsFolderUi.Line("Preparing...", automationId: "MoveProgressCounts");
            _current = RecordingsFolderUi.Line("", brush: "DkDim", size: 11, bottom: 0, automationId: "MoveProgressFile");
            panel.Children.Add(_counts);
            panel.Children.Add(_current);
            panel.Children.Add(RecordingsFolderUi.Line("Recording is paused for AgentEyes until the move finishes. Cancel keeps everything in the old folder.",
                brush: "DkDim", size: 11, bottom: 0));

            _cancel = new Button { Content = "Cancel", MinWidth = 90, Height = 30, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Style = RecordingsFolderUi.Res<Style>("DkMini") };
            AutomationProperties.SetAutomationId(_cancel, "MoveProgressCancel");
            _cancel.Click += (_, _) => RequestCancel();
            panel.Children.Add(_cancel);
            Content = panel;

            // Closing the window with the title-bar X is a cancel, never an abandoned move.
            Closing += (_, e) =>
            {
                if (!_running) return;
                e.Cancel = true;
                RequestCancel();
            };
            Loaded += async (_, _) => await RunAsync();
        }

        private void RequestCancel()
        {
            Log.Info("[MoveProgressWindow] RequestCancel");
            if (_committed)
            {
                // Checked synchronously against the worker's flag, not a queued progress report: once the
                // folder has switched, the old copies are removed and a cancel would only lie.
                _cancel.IsEnabled = false;
                _counts.Text = "Too late to cancel: every file is verified in the new folder and the folder has switched. Removing the old copies...";
                Log.Info("[MoveProgressWindow] RequestCancel: refused, the move already switched the folder");
                return;
            }
            if (_cts.IsCancellationRequested) return;
            _cts.Cancel();
            _cancel.IsEnabled = false;
            _counts.Text = "Cancelling...";
        }

        private async Task RunAsync()
        {
            Log.Info("[MoveProgressWindow] RunAsync: start");
            _running = true;
            // The guard goes up BEFORE the busy check: a start after this line is refused, and a start
            // before it shows up in the busy check, so no recording can slip in between. The guard is
            // also the exclusion against background work in the folder (review gate on PR #265): it is
            // granted only when no repair, housekeeping, post-recording or always-on work holds the
            // root, and none can take it until the move ends - for the move's whole duration.
            IDisposable? move = null;
            try
            {
                try
                {
                    string? held = RecordingGuard.TryBeginMove(_from, _to, out move);
                    if (held != null) throw new RecordingsMoveException(held);

                    string? busy = await Task.Run(RecordingsFolderUi.CurrentBusyReason);
                    if (busy != null) throw new RecordingsMoveException(busy);

                    var progress = new Progress<RecordingsMoveProgress>(ShowProgress);
                    string? value = RecordingsFolderUi.SettingValueFor(_to);
                    Result = await Task.Run(() => RecordingsMover.RunAsync(_from, _to, () =>
                    {
                        // A cancel that arrived during the last copy is honoured here, before the switch.
                        _cts.Token.ThrowIfCancellationRequested();
                        RecordingsFolderSetting.Set(value);
                        _committed = true;
                    }, progress, _cts.Token));
                    Log.Info("[MoveProgressWindow] RunAsync: finished");
                }
                catch (OperationCanceledException)
                {
                    Failure = "The move was cancelled. Nothing was deleted and the recordings folder was not changed. "
                            + "Run the move again to finish it; files already copied are not copied twice.";
                    Log.Info("[MoveProgressWindow] RunAsync: cancelled");
                }
                catch (Exception ex)
                {
                    Failure = ex is RecordingsMoveException
                        ? ex.Message
                        : $"The move failed: {ex.Message} The recordings folder is now {RecordingPaths.Root}. See the log for the details.";
                    Log.Error("[MoveProgressWindow] RunAsync FAILED", ex);
                }
            }
            finally
            {
                move?.Dispose();
            }
            _running = false;
            DialogResult = Result != null;
            Close();
        }

        private void ShowProgress(RecordingsMoveProgress p)
        {
            double fraction = p.TotalBytes > 0 ? (double)p.BytesDone / p.TotalBytes : p.FileCount > 0 ? (double)p.FilesDone / p.FileCount : 1;
            _bar.Value = Math.Clamp(fraction, 0, 1) * 1000;
            _counts.Text = p.Phase == "deleting"
                ? $"Removing the old copies: {p.FilesDone} of {p.FileCount} files"
                : $"Copying: {p.FilesDone} of {p.FileCount} files, {RecordingsMover.Gb(p.BytesDone)} of {RecordingsMover.Gb(p.TotalBytes)}";
            _current.Text = p.CurrentFile ?? "";
            if (p.Phase == "deleting") _cancel.IsEnabled = false;   // the switch has happened; deletion runs to its end
        }
    }
}
