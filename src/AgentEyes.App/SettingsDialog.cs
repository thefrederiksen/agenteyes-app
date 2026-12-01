using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using AgentEyes.DevThrottle;
using AgentEyes.Housekeeping;

namespace AgentEyes.App
{
    /// <summary>
    /// App settings, grouped into tabs: General (login + REST API), Storage (housekeeping ages,
    /// issue #235), Account (DevThrottle), Plugins. Capture settings live in presets. AgentEyes runs 100% on DevThrottle
    /// (issue #88) - there is no third-party AI-provider tab.
    /// </summary>
    internal sealed class SettingsDialog : Window
    {
        private readonly Config _cfg;
        private readonly CheckBox _api;
        private readonly TextBox _port;
        private readonly CheckBox _login;
        private readonly CheckBox _autoUpdate;

        // Storage tab (issue #235): the two housekeeping ages and the on-demand passes.
        private readonly RepairService? _repair;
        private readonly CheckBox _hkEnabled;
        private readonly TextBox _largeDays;
        private readonly TextBox _deleteDays;
        private readonly TextBlock _diskUse;
        private readonly TextBlock _lastCleanup;
        private readonly Button _preview;
        private readonly Button _cleanNow;
        private readonly TextBox _hkResult;
        private readonly TabItem _storageTab;
        private TabControl? _tabs;

        // Storage tab, "Recordings folder" block (issue #264).
        private readonly TextBox _recFolder;
        private readonly TextBlock _recFolderStats;
        private readonly TextBlock _recFolderError;
        private readonly Button _recChange;
        private readonly Button _recReset;

        // DevThrottle Account tab (issue #87): AgentEyes runs 100% on DevThrottle.
        private readonly TextBlock _dtStatus;
        private readonly TextBlock _dtKeyLine;
        private readonly TextBlock _dtCreditsLine;
        private readonly Button _dtSignIn;
        private readonly Button _dtReconnect;
        private readonly Button _dtAddCredits;
        private readonly Button _dtSignOut;

        private const double FieldWidth = 620;

        private static T Res<T>(string key) => (T)Application.Current.FindResource(key);

        /// <param name="initialTab">Header of the tab to select on open ("General", "Account",
        /// "Plugins"). Null selects the first tab. The rail's account indicator passes "Account"
        /// so a not-signed-in user reaches Sign in with one click (issue #129).</param>
        /// <param name="repair">The repair service, for the Storage tab's Preview and Clean up now
        /// (issue #235). Null disables those two buttons and says why.</param>
        internal SettingsDialog(Config cfg, string? initialTab = null, RepairService? repair = null)
        {
            _cfg = cfg;
            _repair = repair;
            Log.Info($"[SettingsDialog] ctor: initialTab={initialTab ?? "(none)"}, repair={(repair is null ? "none" : "wired")}");
            Title = "Settings";
            Width = 800; SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            Background = Res<Brush>("DkBg");
            FontFamily = new FontFamily("Segoe UI");
            SourceInitialized += (_, _) => DarkTitleBar.Apply(this);

            // ---- General tab ----
            var general = new StackPanel();

            _login = new CheckBox { Content = "Run at login", IsChecked = Autostart.IsEnabled(), Margin = new Thickness(0, 0, 0, 12), Style = Res<Style>("DkCheck") };
            general.Children.Add(_login);

            _autoUpdate = new CheckBox { Content = "Automatically check for updates on startup", IsChecked = cfg.AutoUpdate, Margin = new Thickness(0, 0, 0, 12), Style = Res<Style>("DkCheck") };
            general.Children.Add(_autoUpdate);

            _api = new CheckBox { Content = "REST control API enabled", IsChecked = cfg.ApiEnabled, Margin = new Thickness(0, 0, 0, 8), Style = Res<Style>("DkCheck") };
            general.Children.Add(_api);

            var portRow = new StackPanel { Orientation = Orientation.Horizontal };
            portRow.Children.Add(new TextBlock { Text = "API port", VerticalAlignment = VerticalAlignment.Center, Width = 70, Foreground = Res<Brush>("DkText") });
            _port = new TextBox { Text = cfg.Port.ToString(), Width = 90, Height = 28, Style = Res<Style>("DkTextBox") };
            portRow.Children.Add(_port);
            general.Children.Add(portRow);

            general.Children.Add(Note("API and port changes take effect after restarting AgentEyes."));

            // ---- Storage tab (issue #235): how long recordings keep their large files ----
            var storage = new StackPanel();

            // Issue #264: the "Recordings folder" block, at the top of the tab.
            storage.Children.Add(new TextBlock { Text = "Recordings folder", Foreground = Res<Brush>("DkText"), FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 2) });
            storage.Children.Add(Note("Where AgentEyes saves recordings. Choose a OneDrive folder to share them with every agent that can read your OneDrive.", topMargin: 0));
            var folderRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 4) };
            _recFolder = new TextBox { IsReadOnly = true, Width = 440, Height = 28, Style = Res<Style>("DkTextBox") };
            AutomationProperties.SetAutomationId(_recFolder, "StorageRecordingsFolder");
            AutomationProperties.SetName(_recFolder, "Recordings folder");
            _recChange = new Button { Content = "Change...", MinWidth = 90, Height = 28, Margin = new Thickness(8, 0, 0, 0), Style = Res<Style>("DkPrimary") };
            var recOpen = new Button { Content = "Open folder", MinWidth = 100, Height = 28, Margin = new Thickness(8, 0, 0, 0), Style = Res<Style>("DkMini") };
            AutomationProperties.SetAutomationId(_recChange, "StorageRecordingsChange");
            AutomationProperties.SetAutomationId(recOpen, "StorageRecordingsOpen");
            _recChange.Click += OnRecordingsChange;
            recOpen.Click += (_, _) => RecordingsFolderUi.Open(this);
            folderRow.Children.Add(_recFolder);
            folderRow.Children.Add(_recChange);
            folderRow.Children.Add(recOpen);
            storage.Children.Add(folderRow);
            var statsRow = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
            _recReset = new Button { Content = "Reset to default", Style = Res<Style>("DkLink"), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAutomationId(_recReset, "StorageRecordingsReset");
            _recReset.Click += OnRecordingsReset;
            DockPanel.SetDock(_recReset, Dock.Right);
            statsRow.Children.Add(_recReset);
            _recFolderStats = new TextBlock { Text = "measuring...", Foreground = Res<Brush>("DkDim"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAutomationId(_recFolderStats, "StorageRecordingsStats");
            statsRow.Children.Add(_recFolderStats);
            storage.Children.Add(statsRow);
            _recFolderError = new TextBlock { Foreground = Brushes.IndianRed, FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(_recFolderError, "StorageRecordingsError");
            storage.Children.Add(_recFolderError);
            storage.Children.Add(new Border { Height = 1, Background = Res<Brush>("DkBorder"), Margin = new Thickness(0, 10, 0, 12) });
            if (cfg.LoadError is not null || cfg.HousekeepingUpgradeNote is not null)
            {
                var notice = new TextBlock
                {
                    Text = cfg.LoadError ?? cfg.HousekeepingUpgradeNote,
                    Foreground = cfg.LoadError is not null ? Brushes.IndianRed : Res<Brush>("DkDim"),
                    FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
                };
                AutomationProperties.SetAutomationId(notice, "StorageNotice");
                storage.Children.Add(notice);
            }
            _hkEnabled = new CheckBox
            {
                Content = "Automatically clean up old recordings",
                IsChecked = cfg.HousekeepingEnabled,
                Margin = new Thickness(0, 0, 0, 10),
                Style = Res<Style>("DkCheck"),
            };
            AutomationProperties.SetAutomationId(_hkEnabled, "StorageAutoCleanup");
            storage.Children.Add(_hkEnabled);

            _largeDays = DaysRow(storage, "Delete video, audio and screenshots after",
                cfg.HousekeepingKeepVideoDays, "StorageLargeFileDays");
            _deleteDays = DaysRow(storage, "Delete the whole recording, transcript included, after",
                cfg.HousekeepingDeleteRecordingDays, "StorageDeleteRecordingDays");

            var keepLine = Note("Recordings marked Keep are never cleaned. 0 days means never. After the first age a "
                + "recording keeps its transcript, title, summary and thumbnail.", topMargin: 4);
            AutomationProperties.SetAutomationId(keepLine, "StorageKeepNote");
            storage.Children.Add(keepLine);

            // Which capture folders the large-file age sweeps (Review Gate on PR #236): only
            // AgentEyes_*.png captures, and never the Windows Screenshots folder.
            string folders;
            try { folders = string.Join("; ", cfg.CaptureCleanupFolders()); }
            catch (Exception ex) { folders = "(could not be resolved: " + ex.Message + ")"; Log.Error("[SettingsDialog] CaptureCleanupFolders", ex); }
            var capLine = Note("AgentEyes_*.png captures older than the first age are also deleted from: " + folders
                + ". The Windows Screenshots folder is never touched.", topMargin: 4);
            AutomationProperties.SetAutomationId(capLine, "StorageCaptureFolders");
            storage.Children.Add(capLine);

            _diskUse = new TextBlock { Text = "Disk use: measuring...", Foreground = Res<Brush>("DkText"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 2) };
            AutomationProperties.SetAutomationId(_diskUse, "StorageDiskUse");
            storage.Children.Add(_diskUse);
            _lastCleanup = new TextBlock { Foreground = Res<Brush>("DkDim"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            AutomationProperties.SetAutomationId(_lastCleanup, "StorageLastCleanup");
            storage.Children.Add(_lastCleanup);

            var hkButtons = new StackPanel { Orientation = Orientation.Horizontal };
            _preview = new Button { Content = "Preview what will be deleted", MinWidth = 190, Height = 30, Margin = new Thickness(0, 0, 8, 0), Style = Res<Style>("DkMini") };
            _cleanNow = new Button { Content = "Clean up now", MinWidth = 120, Height = 30, Style = Res<Style>("DkPrimary") };
            AutomationProperties.SetAutomationId(_preview, "StoragePreview");
            AutomationProperties.SetAutomationId(_cleanNow, "StorageCleanNow");
            _preview.Click += OnStoragePreview;
            _cleanNow.Click += OnStorageCleanNow;
            hkButtons.Children.Add(_preview);
            hkButtons.Children.Add(_cleanNow);
            storage.Children.Add(hkButtons);

            _hkResult = new TextBox
            {
                IsReadOnly = true, Height = 92, Margin = new Thickness(0, 8, 0, 0),
                TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas"), FontSize = 11,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Style = Res<Style>("DkTextBox"),
                Text = "",
            };
            AutomationProperties.SetAutomationId(_hkResult, "StorageResult");
            storage.Children.Add(_hkResult);

            if (_repair is null)
            {
                _preview.IsEnabled = false;
                _cleanNow.IsEnabled = false;
                _hkResult.Text = "Open Settings from the main window to preview or clean up now.";
            }

            ShowLastCleanup(_repair?.LastHousekeepingReport);
            ShowRecordingsFolder();
            Loaded += async (_, _) =>
            {
                await RefreshRecordingsFolderStatsAsync();
                await RefreshDiskUseAsync();
            };

            // ---- Account tab (issue #87): AgentEyes runs 100% on DevThrottle ----
            var account = new StackPanel();
            account.Children.Add(new TextBlock
            {
                Text = "AgentEyes runs on your DevThrottle account. Transcription, titles and translation run on "
                     + "DevThrottle-hosted models and are included with your DevThrottle subscription. "
                     + "Companion deliverables are paid usage and draw down your DevThrottle credits. There is "
                     + "no other provider - one account, one path.",
                Foreground = Res<Brush>("DkDim"), FontSize = 12, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 16),
            });

            _dtStatus = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            account.Children.Add(_dtStatus);
            _dtKeyLine = new TextBlock { Foreground = Res<Brush>("DkDim"), FontSize = 11, Margin = new Thickness(0, 0, 0, 16) };
            account.Children.Add(_dtKeyLine);
            _dtCreditsLine = new TextBlock { Foreground = Res<Brush>("DkDim"), FontSize = 13, Margin = new Thickness(0, 0, 0, 16) };
            account.Children.Add(_dtCreditsLine);

            var dtButtons = new StackPanel { Orientation = Orientation.Horizontal };
            _dtSignIn = new Button { Content = "Sign in", MinWidth = 110, Height = 30, Style = Res<Style>("DkPrimary") };
            _dtReconnect = new Button { Content = "Reconnect", MinWidth = 110, Height = 30, Margin = new Thickness(0, 0, 8, 0), Style = Res<Style>("DkMini") };
            _dtAddCredits = new Button { Content = "Add credits", MinWidth = 110, Height = 30, Margin = new Thickness(0, 0, 8, 0), Style = Res<Style>("DkPrimary") };
            _dtSignOut = new Button { Content = "Sign out", MinWidth = 110, Height = 30, Style = Res<Style>("DkMini") };
            _dtSignIn.Click += OnDtSignIn;
            _dtReconnect.Click += OnDtReconnect;
            _dtAddCredits.Click += (_, _) => OpenCreditsPage();
            _dtSignOut.Click += OnDtSignOut;
            dtButtons.Children.Add(_dtSignIn);
            dtButtons.Children.Add(_dtReconnect);
            dtButtons.Children.Add(_dtAddCredits);
            dtButtons.Children.Add(_dtSignOut);
            account.Children.Add(dtButtons);

            account.Children.Add(Note("Keys are created and revoked at devthrottle.com; AgentEyes stores only the "
                + "one this machine uses, encrypted with Windows DPAPI. Add credits at devthrottle.com.", topMargin: 16));

            RefreshDtStatus();

            // ---- Plugins tab (issue #61): managed in a dedicated Plugin Manager window ----
            var plugins = new StackPanel();
            plugins.Children.Add(Note("Plugins turn a finished recording into something else - documentation, "
                + "a QA report, meeting notes. Install (from a file or the catalog), enable, configure, and remove "
                + "them in the Plugin Manager.", topMargin: 0));
            var manageBtn = new Button
            {
                Content = "Manage plugins...", MinWidth = 150, Height = 30,
                Margin = new Thickness(0, 14, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
                Style = Res<Style>("DkPrimary"),
            };
            manageBtn.Click += (_, _) => new PluginManagerWindow(_cfg) { Owner = this }.ShowDialog();
            plugins.Children.Add(manageBtn);

            // ---- tabs + buttons ----
            // Tab order (issue #88, #235): General, Storage, Account, Plugins
            var tabs = new TabControl { Style = Res<Style>("DkTab"), Height = 540 };
            _tabs = tabs;
            _storageTab = Tab("Storage", storage);
            tabs.Items.Add(Tab("General", general));
            tabs.Items.Add(_storageTab);
            tabs.Items.Add(Tab("Account", account));
            tabs.Items.Add(Tab("Plugins", plugins));

            if (!string.IsNullOrWhiteSpace(initialTab))
            {
                foreach (TabItem t in tabs.Items)
                {
                    if (!string.Equals(t.Header as string, initialTab, StringComparison.OrdinalIgnoreCase)) continue;
                    tabs.SelectedItem = t;
                    break;
                }
            }

            var root = new StackPanel { Margin = new Thickness(18) };
            root.Children.Add(tabs);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 16, 0, 0),
            };
            var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 80, Style = Res<Style>("DkPrimary") };
            var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80, Margin = new Thickness(8, 0, 0, 0), Style = Res<Style>("DkMini") };
            ok.Click += OnOk;
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            root.Children.Add(buttons);

            Content = root;
        }

        private void OnOk(object sender, RoutedEventArgs e)
        {
            // Issue #235 AC3: the Storage ages are checked BEFORE anything is applied, so a refusal
            // leaves the config exactly as it was.
            if (!TryReadAges(out int largeDays, out int deleteDays, out string? invalid))
            {
                Log.Info($"[SettingsDialog] OnOk: refused - {invalid}");
                if (_tabs is not null) _tabs.SelectedItem = _storageTab;
                MessageBox.Show(this, invalid, "Storage settings", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _cfg.HousekeepingEnabled = _hkEnabled.IsChecked == true;
            _cfg.HousekeepingKeepVideoDays = largeDays;
            _cfg.HousekeepingDeleteRecordingDays = deleteDays;
            Log.Info($"[SettingsDialog] OnOk: housekeeping enabled={_cfg.HousekeepingEnabled}, "
                   + $"largeFileDays={largeDays}, deleteRecordingDays={deleteDays}");

            bool login = _login.IsChecked == true;
            if (login != Autostart.IsEnabled()) Autostart.Set(login);
            _cfg.RunAtLogin = login;
            _cfg.AutoUpdate = _autoUpdate.IsChecked == true;
            _cfg.ApiEnabled = _api.IsChecked == true;
            if (int.TryParse(_port.Text.Trim(), out int port) && port is > 0 and < 65536) _cfg.Port = port;

            _cfg.Save();
            DialogResult = true;
            Close();
        }

        // ---- Recordings folder block (issue #264) ----

        private void ShowRecordingsFolder()
        {
            _recFolder.Text = RecordingPaths.Root;
            _recFolder.ToolTip = RecordingPaths.Root;
            _recReset.IsEnabled = RecordingsFolderSetting.IsConfigured;
            string? missing = RecordingsFolderSetting.MissingFolderMessage();
            _recFolderError.Text = missing ?? "";
            _recFolderError.Visibility = missing is null ? Visibility.Collapsed : Visibility.Visible;
        }

        private async Task RefreshRecordingsFolderStatsAsync()
        {
            try
            {
                _recFolderStats.Text = "measuring...";
                string root = RecordingPaths.Root;
                var (files, bytes) = await Task.Run(() => RecordingsMover.Measure(root));
                _recFolderStats.Text = Directory.Exists(root)
                    ? $"{files} file(s), {RecordingsMover.Gb(bytes)}"
                    : "The folder does not exist yet.";
            }
            catch (Exception ex)
            {
                Log.Error("[SettingsDialog] RefreshRecordingsFolderStatsAsync FAILED", ex);
                _recFolderStats.Text = "could not be measured - " + ex.Message;
            }
        }

        private async void OnRecordingsChange(object sender, RoutedEventArgs e)
        {
            try
            {
                Log.Info("[SettingsDialog] OnRecordingsChange");
                var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Choose the recordings folder" };
                string current = RecordingPaths.Root;
                if (Directory.Exists(current)) dlg.InitialDirectory = current;
                if (dlg.ShowDialog(this) != true) { Log.Info("[SettingsDialog] OnRecordingsChange: picker cancelled"); return; }
                if (RecordingsMover.SameFolder(dlg.FolderName, current))
                {
                    Log.Info("[SettingsDialog] OnRecordingsChange: picked the current folder - nothing to do");
                    return;
                }
                await ChangeRecordingsFolderAsync(dlg.FolderName, isReset: false);
            }
            catch (Exception ex)
            {
                Log.Error("[SettingsDialog] OnRecordingsChange FAILED", ex);
                MessageBox.Show(this, "The recordings folder could not be changed: " + ex.Message, "Recordings folder", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void OnRecordingsReset(object sender, RoutedEventArgs e)
        {
            try
            {
                Log.Info("[SettingsDialog] OnRecordingsReset");
                string target = RecordingsFolderSetting.DefaultRoot;
                if (RecordingsMover.SameFolder(target, RecordingPaths.Root))
                {
                    // The chosen folder IS the default path: clear the setting, nothing moves.
                    RecordingsFolderSetting.Set(null);
                    ShowRecordingsFolder();
                    return;
                }
                await ChangeRecordingsFolderAsync(target, isReset: true);
            }
            catch (Exception ex)
            {
                Log.Error("[SettingsDialog] OnRecordingsReset FAILED", ex);
                MessageBox.Show(this, "The recordings folder could not be reset: " + ex.Message, "Recordings folder", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        /// <summary>The shared Move / Switch / Cancel flow for Change... and Reset to default.</summary>
        private async Task ChangeRecordingsFolderAsync(string target, bool isReset)
        {
            string from = RecordingPaths.Root;
            Log.Info($"[SettingsDialog] ChangeRecordingsFolderAsync: {from} -> {target} reset={isReset}");
            var ask = new MoveRecordingsWindow(from, target, isReset) { Owner = this };
            ask.ShowDialog();
            switch (ask.Choice)
            {
                case RecordingsFolderChoice.Move:
                {
                    var run = new MoveProgressWindow(from, target) { Owner = this };
                    run.ShowDialog();
                    if (run.Result is { } r)
                    {
                        string msg = $"Moved {r.Copied + r.AlreadyPresent} file(s) to {RecordingPaths.Root}.";
                        if (r.Leftovers.Count > 0)
                            msg += $"\n\n{r.Leftovers.Count} file(s) could not be removed from the old folder and are still there "
                                 + "(listed in the log):\n" + string.Join("\n", r.Leftovers.Take(5)) + (r.Leftovers.Count > 5 ? "\n..." : "");
                        MessageBox.Show(this, msg, "Recordings moved", MessageBoxButton.OK, r.Leftovers.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
                    }
                    else
                    {
                        MessageBox.Show(this, run.Failure ?? "The move did not finish.", "Recordings not moved", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                    break;
                }
                case RecordingsFolderChoice.Switch:
                {
                    // Re-checked at the moment of the switch, under the move guard: the window's check may be minutes old.
                    string? refused = await Task.Run(() => RecordingsFolderUi.SwitchWithoutMoving(from, target));
                    if (refused != null)
                        MessageBox.Show(this, refused, "Recordings folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                    else
                        Log.Info($"[SettingsDialog] ChangeRecordingsFolderAsync: switched without moving to {RecordingPaths.Root}");
                    break;
                }
                default:
                    Log.Info("[SettingsDialog] ChangeRecordingsFolderAsync: cancelled");
                    break;
            }
            ShowRecordingsFolder();
            await RefreshRecordingsFolderStatsAsync();
            await RefreshDiskUseAsync();
        }

        // ---- Storage tab helpers (issue #235) ----

        /// <summary>
        /// Read and validate the two ages as typed. Whole numbers only; the pair must pass
        /// <see cref="HousekeepingSettings.ValidateAges"/>. False with the message to show otherwise.
        /// </summary>
        private bool TryReadAges(out int largeDays, out int deleteDays, out string? invalid)
        {
            deleteDays = 0;
            if (!int.TryParse(_largeDays.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out largeDays))
            {
                invalid = "Enter a whole number of days for video, audio and screenshots (0 = never).";
                return false;
            }
            if (!int.TryParse(_deleteDays.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out deleteDays))
            {
                invalid = "Enter a whole number of days for the whole recording (0 = never).";
                return false;
            }
            invalid = HousekeepingSettings.ValidateAges(largeDays, deleteDays);
            return invalid is null;
        }

        /// <summary>The settings a Preview or Clean up now runs with: the config, with the ages on screen.
        /// Resolves the known folders (a shell call), so it runs off the UI thread.</summary>
        private HousekeepingSettings OnDemandSettings(int largeDays, int deleteDays, bool reportOnly)
        {
            var settings = _cfg.HousekeepingSettings();
            // A button press is an explicit request, so it runs even with the automatic clean-up off.
            settings.Enabled = true;
            settings.ReportOnly = reportOnly;
            settings.KeepVideoDays = largeDays;
            settings.PreservedOriginalDays = largeDays;
            settings.DeleteRecordingDays = deleteDays;
            return settings;
        }

        private async void OnStoragePreview(object sender, RoutedEventArgs e)
        {
            try
            {
                await RunOnDemandAsync(reportOnly: true);
            }
            catch (Exception ex)
            {
                Log.Error("[SettingsDialog] OnStoragePreview FAILED", ex);
                _hkResult.Text = "Preview failed: " + ex.Message;
                SetStorageBusy(false);
            }
        }

        private async void OnStorageCleanNow(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!TryReadAges(out int largeDays, out int deleteDays, out string? invalid))
                {
                    MessageBox.Show(this, invalid, "Storage settings", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                string what = (largeDays > 0 ? $"video, audio and screenshots older than {largeDays} day(s)" : "no large files")
                    + (deleteDays > 0 ? $", and whole recordings older than {deleteDays} day(s)" : "");
                var answer = MessageBox.Show(this,
                    $"Delete {what} now? Recordings marked Keep are skipped. This cannot be undone.",
                    "Clean up now", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes)
                {
                    Log.Info("[SettingsDialog] OnStorageCleanNow: cancelled at the confirmation");
                    return;
                }
                await RunOnDemandAsync(reportOnly: false);
            }
            catch (Exception ex)
            {
                Log.Error("[SettingsDialog] OnStorageCleanNow FAILED", ex);
                _hkResult.Text = "Clean up failed: " + ex.Message;
                SetStorageBusy(false);
            }
        }

        private async Task RunOnDemandAsync(bool reportOnly)
        {
            if (_repair is null) return;
            if (!TryReadAges(out int largeDays, out int deleteDays, out string? invalid))
            {
                _hkResult.Text = invalid ?? "";
                return;
            }

            Log.Info($"[SettingsDialog] RunOnDemandAsync: reportOnly={reportOnly}, largeFileDays={largeDays}, deleteRecordingDays={deleteDays}");
            SetStorageBusy(true);
            _hkResult.Text = reportOnly ? "Working out what would be deleted..." : "Cleaning up...";

            var settings = await Task.Run(() => OnDemandSettings(largeDays, deleteDays, reportOnly));
            var report = await _repair.RunHousekeepingNowAsync(reportOnly ? "settings-preview" : "settings-cleanup", settings);

            _hkResult.Text = FormatReport(report);
            if (!reportOnly) ShowLastCleanup(report);
            SetStorageBusy(false);
            Log.Info($"[SettingsDialog] RunOnDemandAsync: done - {report.Summary()}");
            await RefreshDiskUseAsync();
        }

        private void SetStorageBusy(bool busy)
        {
            _preview.IsEnabled = !busy && _repair is not null;
            _cleanNow.IsEnabled = !busy && _repair is not null;
        }

        /// <summary>The report as lines a person can read: the summary, then one line per action.</summary>
        internal static string FormatReport(HousekeepingReport report)
        {
            var sb = new StringBuilder();
            sb.AppendLine((report.ReportOnly ? "PREVIEW - nothing was changed. " : "") + report.Summary());
            foreach (var r in report.Recordings)
            {
                if (r.Skipped is not null) { sb.AppendLine($"{r.Recording}: skipped - {r.Skipped}"); continue; }
                foreach (var st in r.Steps)
                    sb.AppendLine($"{r.Recording} ({r.AgeDays} d): {st.Kind} {(st.File.Length == 0 ? "(whole folder)" : st.File)} {Mb(st.Bytes)} [{st.Outcome}]"
                                  + (st.Error is null ? "" : $" - {st.Error}"));
            }
            foreach (var c in report.Captures)
            {
                if (c.Skipped is not null) { sb.AppendLine($"captures in {c.Recording}: skipped - {c.Skipped}"); continue; }
                foreach (var st in c.Steps)
                    sb.AppendLine($"captures in {c.Recording}: {st.Kind} {st.File} {Mb(st.Bytes)} [{st.Outcome}]"
                                  + (st.Error is null ? "" : $" - {st.Error}"));
            }
            return sb.ToString().TrimEnd();
        }

        private static string Mb(long bytes) => (bytes / 1024.0 / 1024.0).ToString("N1", CultureInfo.InvariantCulture) + " MB";

        private void ShowLastCleanup(HousekeepingReport? report)
        {
            if (report is null || report.ReportOnly || report.NotRun is not null)
            {
                _lastCleanup.Text = report?.NotRun is not null
                    ? "Last clean-up did not run: " + report.NotRun
                    : "No clean-up has run since AgentEyes started.";
                return;
            }
            _lastCleanup.Text = $"Last clean-up {report.FinishedUtc.ToLocalTime():yyyy-MM-dd HH:mm}: reclaimed {Mb(report.BytesReclaimed)}";
        }

        private async Task RefreshDiskUseAsync()
        {
            try
            {
                _diskUse.Text = "Disk use: measuring...";
                var result = await Task.Run(() => HousekeepingFootprint.Measure(RecordingPaths.Root));
                _diskUse.Text = $"Disk use: {result.Recordings} recording(s) - large files {Gb(result.LargeBytes)}, "
                              + $"text {Mb(result.TextBytes)}";
            }
            catch (Exception ex)
            {
                Log.Error("[SettingsDialog] RefreshDiskUseAsync FAILED", ex);
                _diskUse.Text = "Disk use: could not be measured - " + ex.Message;
            }
        }

        private static string Gb(long bytes) => (bytes / 1024.0 / 1024.0 / 1024.0).ToString("N2", CultureInfo.InvariantCulture) + " GB";

        private static TextBox DaysRow(Panel host, string label, int value, string automationId)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Width = 340, Foreground = Res<Brush>("DkText") });
            var box = new TextBox { Text = value.ToString(CultureInfo.InvariantCulture), Width = 70, Height = 28, Style = Res<Style>("DkTextBox") };
            AutomationProperties.SetAutomationId(box, automationId);
            AutomationProperties.SetName(box, label);
            row.Children.Add(box);
            row.Children.Add(new TextBlock { Text = "days", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Foreground = Res<Brush>("DkDim") });
            host.Children.Add(row);
            return box;
        }

        // ---- DevThrottle Account tab helpers (issue #87) ----

        private void RefreshDtStatus()
        {
            var cred = DevThrottleAccount.Load();
            bool signedIn = cred?.ApiKey is { Length: > 0 };
            if (signedIn)
            {
                _dtStatus.Text = "Connected" + (string.IsNullOrWhiteSpace(cred!.Email) ? "" : " as " + cred.Email);
                _dtStatus.Foreground = new SolidColorBrush(Color.FromRgb(0x4e, 0xc9, 0x6a)); // green
                _dtKeyLine.Text = "Key: " + MaskKey(cred.ApiKey);
                _dtCreditsLine.Text = "Credits: loading...";
                _ = RefreshDtCreditsAsync();
            }
            else
            {
                _dtStatus.Text = "Not signed in - sign in to enable transcription and AI.";
                _dtStatus.Foreground = new SolidColorBrush(Color.FromRgb(0xd8, 0xa6, 0x57)); // amber
                _dtKeyLine.Text = "";
                _dtCreditsLine.Text = "";
            }
            _dtSignIn.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
            _dtReconnect.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
            _dtAddCredits.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
            _dtSignOut.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        }

        private async Task RefreshDtCreditsAsync()
        {
            try
            {
                var credits = await DevThrottleClient.GetCreditsAsync();
                ShowCredits(credits);
            }
            catch (DevThrottleException ex) when (ex.Status == 401)
            {
                _dtCreditsLine.Text = "Credits: reconnect to refresh your account balance.";
                _dtCreditsLine.Foreground = new SolidColorBrush(Color.FromRgb(0xd8, 0xa6, 0x57));
            }
            catch (Exception ex)
            {
                _dtCreditsLine.Text = "Credits: unavailable (" + ex.Message + ")";
                _dtCreditsLine.Foreground = new SolidColorBrush(Color.FromRgb(0xd8, 0xa6, 0x57));
            }
        }

        internal void RefreshDevThrottleCredits(DevThrottleCredits credits)
        {
            Dispatcher.BeginInvoke(() => ShowCredits(credits));
        }

        private void ShowCredits(DevThrottleCredits credits)
        {
            _dtCreditsLine.Text = "Credits: " + FormatMicros(credits.BalanceMicros);
            _dtCreditsLine.Foreground = credits.BalanceMicros <= 0
                ? new SolidColorBrush(Color.FromRgb(0xd8, 0xa6, 0x57))
                : Res<Brush>("DkDim");
        }

        private static string FormatMicros(long micros)
        {
            decimal dollars = micros / 1_000_000m;
            return dollars.ToString("$0.00", CultureInfo.InvariantCulture);
        }

        private static void OpenCreditsPage()
        {
            Process.Start(new ProcessStartInfo(DevThrottleAccount.CreditsUrl) { UseShellExecute = true });
        }

        private static string MaskKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return "";
            string tail = key.Length >= 4 ? key.Substring(key.Length - 4) : key;
            int first = key.IndexOf('_');
            int second = first >= 0 ? key.IndexOf('_', first + 1) : -1;
            string prefix = second > 0 ? key.Substring(0, second + 1)
                          : first > 0 ? key.Substring(0, first + 1) : "";
            return prefix + "..." + tail;
        }

        // Each of these three CHANGES the stored credential, so the app-wide indicator is
        // re-read here (issue #129). Deliberately not inside RefreshDtStatus() - that also runs
        // when the dialog merely opens, and refreshing there would clear a live 401 and make a
        // stale key look signed in again.

        private void OnDtSignIn(object sender, RoutedEventArgs e)
        {
            if (!DevThrottleSignInWindow.Prompt(this)) return;
            RefreshDtStatus();
            AccountState.Refresh();
        }

        private void OnDtReconnect(object sender, RoutedEventArgs e)
        {
            if (!DevThrottleSignInWindow.Prompt(this, reconnect: true)) return;
            RefreshDtStatus();
            AccountState.Refresh();
        }

        private void OnDtSignOut(object sender, RoutedEventArgs e)
        {
            DevThrottleAccount.Clear();
            RefreshDtStatus();
            AccountState.Refresh();
        }

        private static TabItem Tab(string header, UIElement content) =>
            new TabItem { Header = header, Content = content, Style = Res<Style>("DkTabItem") };

        private static TextBlock Note(string text, double topMargin = 8) => new TextBlock
        {
            Text = text,
            Foreground = Res<Brush>("DkDim"), FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, topMargin, 0, 0),
        };

        private static ComboBox LabeledCombo(Panel host, string label, string[] items, int selected)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Width = 70, Foreground = Res<Brush>("DkText") });
            var combo = new ComboBox { Width = FieldWidth, Height = 30, Style = Res<Style>("DkCombo") };
            foreach (var it in items) combo.Items.Add(it);
            combo.SelectedIndex = selected;
            row.Children.Add(combo);
            host.Children.Add(row);
            return combo;
        }
    }
}
