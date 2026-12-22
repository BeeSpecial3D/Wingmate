using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Wingmate.Core;
using WF = System.Windows.Forms;

namespace Wingmate
{
    public partial class App : Application
    {
        public const string SupportUrl = "https://ko-fi.com/beespecial3d";
        public const string ProjectUrl = "https://github.com/BeeSpecial3D/Wingmate";
        public const string ReleasesUrl = "https://github.com/BeeSpecial3D/Wingmate/releases";

        /// <summary>Fills a version label: the version part (e.g. "v1.0.7") becomes a link to the version history on GitHub,
        /// in the label's own colour (hand cursor, underline on hover, tooltip "Version history"); prefix and suffix stay plain.</summary>
        public static void SetVersionLink(System.Windows.Controls.TextBlock tb, string version, string prefix = "", string suffix = "")
        {
            tb.Inlines.Clear();
            if (prefix.Length > 0) tb.Inlines.Add(new System.Windows.Documents.Run(prefix));
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(version))
            {
                Cursor = System.Windows.Input.Cursors.Hand, ToolTip = "Version history", Focusable = false, TextDecorations = null,
            };
            link.SetBinding(System.Windows.Documents.TextElement.ForegroundProperty,
                new System.Windows.Data.Binding(nameof(System.Windows.Controls.TextBlock.Foreground)) { Source = tb }); // keeps the label's colour
            link.MouseEnter += (s, e) => link.TextDecorations = System.Windows.TextDecorations.Underline;
            link.MouseLeave += (s, e) => link.TextDecorations = null;
            link.Click += (s, e) => OpenUrl(ReleasesUrl);
            tb.Inlines.Add(link);
            if (suffix.Length > 0) tb.Inlines.Add(new System.Windows.Documents.Run(suffix));
        }
        public static AppSettings Settings { get; private set; } = new();
        /// <summary>Every character's checklist (checklist.json). Loaded once at startup.</summary>
        public static ChecklistBook Book { get; private set; } = ChecklistBook.CreateNew();
        public static ScheduleProvider Schedule { get; } = new();
        /// <summary>Free Aion 2 coupon codes (bundled list, updated from GitHub when online).</summary>
        public static CouponProvider Codes { get; } = new();
        public static new App Current => (App)Application.Current;

        /// <summary>Monotonic start mark (Stopwatch), taken when the App type is first touched at process start.</summary>
        private static readonly long StartStamp = Stopwatch.GetTimestamp();
        /// <summary>How long Wingmate has been running this session (unaffected by clock changes or sleep adjustments).</summary>
        public static TimeSpan Uptime => Stopwatch.GetElapsedTime(StartStamp);
        static App() { } // explicit static ctor: StartStamp is taken before Main runs, not lazily on first use

        private Mutex? _mutex;
        private EventWaitHandle? _showSignal;
        private WF.NotifyIcon? _tray;
        private WF.ToolStripMenuItem? _trayAbyss, _trayMute, _trayClick, _trayClickList;
        private Hotkey? _hotkey;
        /// <summary>Shown in Settings when the hotkey could not be registered.</summary>
        public string HotkeyNote { get; private set; } = "";
        private LauncherWindow? _launcher;
        private AbyssWindow? _abyss;
        private ChecklistWindow? _checklist;
        private SettingsWindow? _settings;
        private bool _abyssActive, _checklistActive; // shown or tucked in the tray (only × makes them inactive)
        private WF.ToolStripMenuItem? _trayChecklist;
        private DispatcherTimer? _onlineTimer;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            if (UpdatePrompt.IsPreview(e.Args)) { RunUpdatePreview(); return; } // separate, read-only: no mutex, tray, saving or downloads
            _mutex = new Mutex(true, @"Local\Wingmate_BeeSpecial3D_v1", out bool first);
            _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Wingmate_BeeSpecial3D_Show");
            if (!first) { _showSignal.Set(); Shutdown(); return; } // already running: bring up its launcher

            DispatcherUnhandledException += (s, a) => { Log.Write("Unhandled: " + a.Exception); a.Handled = true; };
            var t = new Thread(() =>
            {
                while (_showSignal.WaitOne()) Dispatcher.BeginInvoke(new Action(ShowLauncher));
            }) { IsBackground = true };
            t.Start();

            foreach (var th in Th.Set.All) // each theme's default warning colour ("#AARRGGBB" -> "#RRGGBB")
                if (th.Colors.TryGetValue("warn", out var w) && w.Length == 9) AppSettings.ThemeWarnDefaults[th.Id] = "#" + w[3..];
            Settings = AppSettings.Load();
            Th.Apply(Settings.Theme); // unknown or missing = Current (Default)
            if (Settings.Theme != Th.Current.Id) // e.g. a theme id from a newer version: carry its saved opacity over to the theme actually used
            {
                var old = (Settings.Theme ?? "").Trim().ToLowerInvariant();
                if (Settings.ThemeOpacity.TryGetValue(old, out var v) && !Settings.ThemeOpacity.ContainsKey(Th.Current.Id)) Settings.ThemeOpacity[Th.Current.Id] = v;
                if (Settings.ThemeWarnColor.TryGetValue(old, out var wc) && !Settings.ThemeWarnColor.ContainsKey(Th.Current.Id)) Settings.ThemeWarnColor[Th.Current.Id] = wc;
                Settings.Theme = Th.Current.Id;
            }
            Voice.Volume = Settings.Volume;
            LoadBook();
            AppSettings.Saved += OnSettingsSaved;
            try { Schedule.LoadLocal(); }
            catch (Exception ex) { Log.Write(ex.ToString()); ConfirmDialog.Info(null, "Wingmate", ex.Message); Shutdown(); return; }
            _ = Schedule.RefreshOnlineAsync();
            Codes.LoadLocal(); // never throws: a bad or missing list just means no code pop-up
            Codes.Changed += () => Dispatcher.BeginInvoke(new Action(MaybeShowNewCodes), DispatcherPriority.ApplicationIdle);
            _ = Codes.RefreshOnlineAsync();
            _onlineTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
            _onlineTimer.Tick += async (s, a) => { await Schedule.RefreshOnlineAsync(); await Codes.RefreshOnlineAsync(); };
            _onlineTimer.Start();

            CreateTray();
            try { _hotkey = new Hotkey(); _hotkey.Pressed += ToggleBothClickThrough; ApplyHotkey(); }
            catch (Exception ex) { Log.Write("hotkey: " + ex.Message); }
            OpenStartupWindows();
            if (!Settings.WelcomeShown) Dispatcher.BeginInvoke(new Action(() => ShowWelcome()), DispatcherPriority.ApplicationIdle); // once (new users and updaters)
            Dispatcher.BeginInvoke(new Action(MaybeShowNewCodes), DispatcherPriority.ApplicationIdle); // after the welcome guide, if that shows
            if (!Release.DataIsSeparateFromInstall(AppSettings.Dir, AppContext.BaseDirectory))
                Log.Write("warning: data folder and program folder overlap: " + AppContext.BaseDirectory);
            Updates.Changed += OnUpdatesChanged;
            RefreshUpdateUi();
            Updates.Start();
        }

        // ------------------------------------------------------------ updates (Velopack, GitHub Releases)
        public Updater Updates { get; } = new();
        private WF.ToolStripMenuItem? _trayUpdate;
        private readonly UpdatePrompt _updatePrompt = new();
        private UpdatePopup? _updatePopup;

        /// <summary>A new version was found (or downloaded): refresh the link/tray, and pop up once per version per session.</summary>
        private void OnUpdatesChanged()
        {
            RefreshUpdateUi();
            if (Updates.Available != null && !Exiting && _updatePrompt.ShouldShow(Updates.AvailableVersion)) ShowUpdatePopup(false);
        }

        /// <summary>Launcher link and tray item while an update is available or downloaded; clicking them updates.</summary>
        private void RefreshUpdateUi()
        {
            bool offer = Updates.HasOffer;
            string v = Updates.OfferVersion;
            if (_trayUpdate != null) { _trayUpdate.Visible = offer; _trayUpdate.Text = Updates.Ready != null ? $"Restart to update (v{v})" : $"Update to v{v}"; }
            _launcher?.SetUpdateOffer(offer ? v : null, Updates.Ready != null);
        }

        /// <summary>The "Wingmate X is available" pop-up; startNow = straight to downloading (launcher link / tray).</summary>
        public void ShowUpdatePopup(bool startNow)
        {
            if (Exiting || !Updates.HasOffer) return;
            if (_updatePopup == null)
            {
                _updatePopup = new UpdatePopup(_launcher, Updates.OfferVersion, Updates.CurrentVersion,
                    (progress, cancel) => Updates.DownloadAsync(progress, cancel), RestartToUpdate, preview: false);
                _updatePopup.Closed += (s, a) => _updatePopup = null;
                _updatePopup.Show();
            }
            else { if (_updatePopup.WindowState == WindowState.Minimized) _updatePopup.WindowState = WindowState.Normal; _updatePopup.Topmost = false; _updatePopup.Topmost = true; }
            if (startNow) _updatePopup.StartNow();
        }

        /// <summary>Saves everything, hands over to Velopack's updater and quits; the updater restarts Wingmate.
        /// The data folder is separate from the program folder, so lists and settings stay exactly as saved here.</summary>
        /// <summary>Launcher "Update available" link / tray item: (re)opens the same Update now / Later pop-up; it never downloads
        /// or restarts by itself. Update now in the pop-up downloads (with progress) and restarts as usual.</summary>
        public void UpdateFromLink()
        {
            ShowUpdatePopup(startNow: false); // not limited by the once-per-version auto pop-up rule
        }

        public bool RestartToUpdate()
        {
            if (Exiting || Updates.Ready == null) return false;
            try { _checklist?.CommitActiveEdit(); SaveBook(); Settings.Save(); } catch { }
            if (!Updates.ApplyAndRestart()) return false;
            ExitApp();
            return true;
        }

        /// <summary>--preview-update-popup: shows the pop-up with sample text in the saved theme, then exits. Reads settings
        /// only (never saves), takes no single-instance lock (works next to the running app), downloads and installs nothing.</summary>
        private void RunUpdatePreview()
        {
            try
            {
                foreach (var th in Th.Set.All)
                    if (th.Colors.TryGetValue("warn", out var w) && w.Length == 9) AppSettings.ThemeWarnDefaults[th.Id] = "#" + w[3..];
                Settings = AppSettings.Load(); // in memory only
                Th.Apply(Settings.Theme);
                var p = new UpdatePopup(null, UpdatePrompt.PreviewNew, UpdatePrompt.PreviewCurrent, null, null, preview: true);
                p.Closed += (s, a) => Shutdown();
                p.Show();
            }
            catch (Exception ex) { Log.Write("update preview: " + ex.Message); Shutdown(); }
        }

        private void CreateTray()
        {
            _tray = new WF.NotifyIcon { Text = "Wingmate", Visible = true };
            try
            {
                using var st = GetResourceStream(new Uri("pack://application:,,,/Assets/wingmate.ico")).Stream;
                _tray.Icon = new System.Drawing.Icon(st, WF.SystemInformation.SmallIconSize); // crisp 16 px frame
            }
            catch { _tray.Icon = System.Drawing.SystemIcons.Application; }
            var m = new WF.ContextMenuStrip();
            _trayUpdate = new WF.ToolStripMenuItem("Update", null, (s, a) => UpdateFromLink()) { Visible = false };
            m.Items.Add(_trayUpdate);
            m.Items.Add("Open launcher", null, (s, a) => ShowLauncher());
            _trayAbyss = new WF.ToolStripMenuItem("Abyss alerts", null, (s, a) => ToggleAbyss());
            m.Items.Add(_trayAbyss);
            _trayChecklist = new WF.ToolStripMenuItem("Checklist", null, (s, a) => ToggleChecklist());
            m.Items.Add(_trayChecklist);
            m.Items.Add(new WF.ToolStripSeparator());
            _trayMute = new WF.ToolStripMenuItem("Mute voice", null, (s, a) => SetMuted(!Settings.Muted));
            m.Items.Add(_trayMute);
            m.Items.Add("Test alert", null, (s, a) => TestAlert());
            _trayClick = new WF.ToolStripMenuItem("Alert window lock", null, (s, a) => _abyss?.SetClickThrough(!_abyss.ClickThrough));
            m.Items.Add(_trayClick);
            _trayClickList = new WF.ToolStripMenuItem("Checklist window lock", null, (s, a) => _checklist?.SetClickThrough(!_checklist.ClickThrough));
            m.Items.Add(_trayClickList);
            m.Items.Add(new WF.ToolStripSeparator());
            m.Items.Add("Send feedback", null, (s, a) => OpenFeedback());
            m.Items.Add("Exit Wingmate", null, (s, a) => ExitApp());
            m.Opening += (s, a) =>
            {
                _trayAbyss.Checked = AbyssOpen;
                _trayChecklist.Checked = ChecklistOpen;
                _trayChecklist.Enabled = !Book.NeedsName || ChecklistOpen;
                _trayChecklist.Text = Book.NeedsName ? "Checklist (enter your character name first)" : "Checklist";
                _trayMute.Checked = Settings.Muted;
                _trayClick.Enabled = _abyss != null && _abyss.IsVisible;
                _trayClick.Checked = _abyss?.ClickThrough == true;
                _trayClickList.Enabled = _checklist != null && _checklist.IsVisible;
                _trayClickList.Checked = _checklist?.ClickThrough == true;
            };
            _tray.ContextMenuStrip = m;
            _tray.MouseClick += (s, a) => { if (a.Button == WF.MouseButtons.Left) ShowLauncher(); };
        }

        public void ShowLauncher()
        {
            if (_launcher == null)
            {
                _launcher = new LauncherWindow();
                _launcher.Closed += (s, a) =>
                {
                    _launcher = null;
                    CloseColorTools(rememberForMenu: false);
                    MaybeQuit();
                };
                // the launcher is the Wingmate menu: when it goes away (Menu again, its own hide button), Settings and the
                // colour tools go with it; a picker that is open counts as Cancel
                _launcher.IsVisibleChanged += (s, a) =>
                {
                    if (Exiting) return;
                    if (a.NewValue is false) CloseColorTools(rememberForMenu: true);
                    else if (_menuCompanions.Pending.Count > 0) Dispatcher.BeginInvoke(new Action(ReopenMenuCompanions), DispatcherPriority.Loaded);
                };
                _launcher.SetUpdateOffer(Updates.HasOffer ? Updates.OfferVersion : null, Updates.Ready != null);
            }
            _launcher.Show();
            if (_launcher.WindowState == WindowState.Minimized) _launcher.WindowState = WindowState.Normal;
            _launcher.Topmost = true; // stays on top like the overlays; its dialogs are owned + topmost and menus are popups, so they stay above it
            _launcher.Activate();
        }

        /// <summary>The Menu button on the alerts and checklist windows: opens the launcher (the Wingmate menu), or hides it
        /// if it is already showing (hiding, like its own hide button, so the app never quits from here).</summary>
        public void ToggleLauncherFromMenu()
        {
            if (_launcher != null && _launcher.IsVisible && _launcher.WindowState != WindowState.Minimized) _launcher.Hide();
            else ShowLauncher();
        }

        private readonly MenuCompanions _menuCompanions = new();
        private bool _closingWithMenu;

        /// <summary>Closes Settings, the Custom colors window and an open colour picker (as Cancel: its live preview is undone).
        /// When the launcher only hid, the windows that were open are remembered and come back when it shows again
        /// (the picker never does).</summary>
        private void CloseColorTools(bool rememberForMenu)
        {
            var open = new System.Collections.Generic.List<string>();
            if (_settings != null && _settings.IsVisible) open.Add("settings");
            if (_customColors != null && _customColors.IsVisible) open.Add("customcolors");
            if (rememberForMenu) _menuCompanions.Hidden(open);
            _closingWithMenu = true;
            try
            {
                ColorPickerDialog.CancelOpen();
                CustomAlertWindow.CancelOpen();
                _customColors?.Close();
                _settings?.Close();
            }
            finally { _closingWithMenu = false; }
        }

        /// <summary>Launcher showing again: Settings / Custom colors that closed with it reopen at their remembered positions.</summary>
        private void ReopenMenuCompanions()
        {
            foreach (var name in _menuCompanions.Shown())
            {
                if (name == "settings" && _settings == null) ToggleSettings();
                else if (name == "customcolors" && _customColors == null && Th.Current.Id == CustomTheme.Id) OpenCustomColors();
            }
        }

        // ------------------------------------------------------------ settings (one source of truth: App.Settings)
        // ------------------------------------------------------------ characters (each has its own checklists)
        private static void LoadBook()
        {
            var legacy = string.IsNullOrWhiteSpace(Settings.ChecklistTitle) ? "Wingmate" : Settings.ChecklistTitle.Trim(); // the old window title
            Book = ChecklistBook.Load(ChecklistState.DefaultPath, legacy);
            if (Book.Migrated) { SaveBook(); Log.Write("checklist migration: saved in the new per-character format"); }
            else if (Book.ListsUpdated) { SaveBook(); Log.Write("checklist: one-time list update applied (new weeklies, Events list)"); }
            if (Book.ReadOnly) Log.Write("checklist: running without saving because checklist.json could not be read safely");
        }

        public static void SaveBook() => Book.Save(ChecklistState.DefaultPath);

        private void CharacterChanged()
        {
            SaveBook();
            _checklist?.LoadCharacter();
            _launcher?.RefreshCharacter();
            _settings?.Refresh();
        }

        private void BeforeCharacterChange() { _checklist?.CommitActiveEdit(); }

        public void CycleCharacter() { BeforeCharacterChange(); Book.Next(); CharacterChanged(); }
        public void SelectCharacter(string id) { BeforeCharacterChange(); if (Book.Select(id)) CharacterChanged(); }
        public void AddCharacter() { BeforeCharacterChange(); Book.Add(); CharacterChanged(); }

        public void RemoveCharacter(string id, Window? owner)
        {
            var c = Book.Characters.FirstOrDefault(x => x.Id == id);
            if (c == null || Book.Characters.Count <= 1) return;
            if (!ConfirmDialog.Ask(owner, $"Remove {c.Name}?", $"Remove {c.Name} and all of their checklists? This can't be undone.", "Remove", ConfirmKind.Danger)) return;
            BeforeCharacterChange();
            if (Book.Remove(id)) CharacterChanged();
        }

        /// <summary>Rename = edit the checklist title (shows the checklist if needed).</summary>
        public void RenameCharacter()
        {
            ShowChecklist();
            _checklist?.Dispatcher.BeginInvoke(new Action(() => _checklist?.StartTitleEdit()), DispatcherPriority.Loaded);
        }

        /// <summary>Sets the current character's class (only the class: name, lists and progress stay) and saves.</summary>
        public void SetCharacterClass(string? characterClass)
        {
            if (Book.ReadOnly || !Book.SetClass(Book.Current.Id, characterClass)) return;
            SaveBook();
            Log.Write("character class set");
            _launcher?.RefreshCharacter();
        }

        /// <summary>Guide: opens the current character's class page on AION 2 Global Guides in the default browser. With no
        /// name yet the launcher asks for the name first (like the checklist); with no class it asks for the class first.</summary>
        public void OpenClassGuide()
        {
            if (Book.NeedsName) { ShowLauncher(); _launcher?.FocusNameBox(); return; }
            if (!CharacterClasses.IsKnown(Book.Current.Class)) { ShowLauncher(); _launcher?.AskClassForGuide(); return; }
            OpenUrl(CharacterClasses.GuideUrlFor(Book.Current.Class));
        }

        public void CharacterRenamed(bool entered = false) { _launcher?.RefreshCharacter(); if (entered) TestEgg.MaybeRun(Book.Current.Name); }

        public void ToggleSettings()
        {
            if (_settings != null && _settings.IsVisible) { _settings.Close(); return; }
            if (_settings == null)
            {
                _settings = new SettingsWindow(_launcher);
                _settings.Closed += (s, a) => { _settings = null; if (!_closingWithMenu) _menuCompanions.Touched("settings"); };
                _menuCompanions.Touched("settings"); // opened by the user (or reopened): no longer waiting for the launcher
            }
            _settings.Show();
            _settings.Activate();
        }

        public void RefreshSettingsWindow() => _settings?.Refresh();

        /// <summary>Every save re-applies the look everywhere and syncs the Settings window and launcher.</summary>
        private void OnSettingsSaved()
        {
            Voice.Volume = Settings.Volume;
            ApplyLook();
            _launcher?.SyncFromSettings();
            _settings?.Refresh();
            _customColors?.Refresh();
        }

        public void ApplyLook()
        {
            double op = Settings.WindowOpacity; // one value for all windows, saved per theme
            if (_launcher != null) { _launcher.Opacity = op; _launcher.ApplyMinWidth(); FontScaler.Apply(_launcher); }
            if (_abyss != null) { _abyss.Opacity = op; FontScaler.Apply(_abyss); _abyss.ApplyWarnColor(); }
            if (_checklist != null) { _checklist.Opacity = op; FontScaler.Apply(_checklist); }
            if (_settings != null) FontScaler.Apply(_settings);
            if (_customColors != null) FontScaler.Apply(_customColors);
            if (_updatePopup != null) _updatePopup.ApplyFontScale();
            if (_codesPopup != null) _codesPopup.ApplyFontScale();
        }

        public void SetFontScale(double k) { Settings.FontScale = k; Settings.Save(); }

        /// <summary>Opacity of all windows for the active theme (40-100%). Saving applies it everywhere.</summary>
        public void SetOpacity(double v) { Settings.SetOpacity(v); Settings.Save(); }

        /// <summary>Switches the theme live everywhere and saves it.</summary>
        public void SetTheme(string id)
        {
            Th.Apply(id);
            Settings.Theme = Th.Current.Id;
            Settings.Save(); // ApplyLook (via Saved) switches every window to this theme's own opacity
            _abyss?.ThemeChanged();
            _checklist?.ThemeChanged();
            _launcher?.RefreshState();
        }

        // ------------------------------------------------------------ Custom theme
        /// <summary>"Start from current theme": Custom becomes a copy of the active theme, then switches to it.</summary>
        public void StartCustomFromCurrent()
        {
            if (Th.Current.Id == CustomTheme.Id) { OpenCustomColors(); return; }
            Settings.StartCustomFrom(Th.Current);
            SetTheme(CustomTheme.Id);
            OpenCustomColors();
        }

        private CustomColorsWindow? _customColors;

        /// <summary>The Custom colors window (one at a time). Switches to Custom first, since every edit applies to it.</summary>
        public void OpenCustomColors()
        {
            if (!Settings.HasCustomTheme) return;
            if (Th.Current.Id != CustomTheme.Id) SetTheme(CustomTheme.Id);
            if (_customColors == null)
            {
                _customColors = new CustomColorsWindow((Window?)_settings ?? _launcher);
                _customColors.Closed += (s, a) => { _customColors = null; _settings?.Refresh(); if (!_closingWithMenu) _menuCompanions.Touched("customcolors"); };
                _menuCompanions.Touched("customcolors");
            }
            _customColors.Show();
            _customColors.Activate();
            _settings?.Refresh();
        }

        public bool CustomColorsOpen => _customColors != null;

        private WelcomeWindow? _welcome;

        /// <summary>The welcome guide (one at a time). The first time it opens counts as seen, so it never comes back on its own.</summary>
        public void ShowWelcome(int page = 0)
        {
            if (Exiting) return;
            if (_welcome == null)
            {
                _welcome = new WelcomeWindow((Window?)_settings ?? _launcher);
                _welcome.Closed += (s, a) =>
                {
                    _welcome = null;
                    if (_codesAfterWelcome) { _codesAfterWelcome = false; Dispatcher.BeginInvoke(new Action(MaybeShowNewCodes), DispatcherPriority.ApplicationIdle); }
                };
            }
            _welcome.ShowPage(page);
            _welcome.Show();
            _welcome.Activate();
            if (!Settings.WelcomeShown) { Settings.WelcomeShown = true; Settings.Save(); }
        }

        // ------------------------------------------------------------ free codes
        private CouponPopup? _codesPopup;
        private bool _codesAfterWelcome;

        /// <summary>Shows the pop-up when a code the user hasn't closed is still working. The pop-up lists every code that
        /// works right now, not only the new one. Expired codes never appear. Waits for the welcome guide to close.
        /// Closing the pop-up (Got it or ×) remembers the codes it listed, so they don't come back on their own until a new one does.</summary>
        public void MaybeShowNewCodes()
        {
            if (Exiting || _codesPopup != null) return;
            if (_welcome != null) { _codesAfterWelcome = true; return; }
            var codes = Core.Coupons.Popup(Codes.Current, Settings.DismissedCoupons, DateTime.UtcNow);
            if (codes.Count > 0) ShowCodesPopup(codes, fromSettings: false);
        }

        /// <summary>Settings' "Show free codes": every code that still works (seen or not), or a short "none right now".</summary>
        public void ShowCurrentCodes()
        {
            if (Exiting) return;
            _codesPopup?.Close();
            ShowCodesPopup(Core.Coupons.Active(Codes.Current, DateTime.UtcNow), fromSettings: true);
        }

        public int CurrentCodeCount => Core.Coupons.Active(Codes.Current, DateTime.UtcNow).Count;

        private void ShowCodesPopup(System.Collections.Generic.IReadOnlyList<CouponCode> codes, bool fromSettings)
        {
            var anchor = fromSettings ? (Window?)_settings ?? _launcher : _launcher;
            var p = new CouponPopup(anchor, codes, fromSettings);
            p.Closed += (s, a) =>
            {
                if (_codesPopup == p) _codesPopup = null;
                Settings.DismissedCoupons ??= new();
                if (Core.Coupons.Remember(Settings.DismissedCoupons, p.ShownIds)) Settings.Save();
            };
            _codesPopup = p;
            p.Show();
        }

        /// <summary>Settings' "Edit custom colors…": closes the Custom colors window if it is open (its position is saved
        /// on close), otherwise opens it.</summary>
        public void ToggleCustomColors()
        {
            if (_customColors != null) _customColors.Close();
            else OpenCustomColors();
        }

        /// <summary>Changes one Custom colour and repaints everything live (switches to Custom if needed).</summary>
        public void SetCustomColor(string key, string hex)
        {
            Settings.SetCustomColor(key, hex);
            SetTheme(CustomTheme.Id);
        }

        /// <summary>Colour picker live preview: repaints every window with the colour, in memory only (nothing saved).</summary>
        public void PreviewColor(string key, string hex)
        {
            if (Th.Current.Id != CustomTheme.Id) return; // the picker only edits the Custom theme, which is active while it is open
            Settings.SetPreview(key, hex);
            RepaintLive();
        }

        /// <summary>Ends a live preview: back to the saved colours everywhere (OK then saves the picked one as usual).</summary>
        public void EndPreview()
        {
            if (!Settings.HasPreview) return;
            Settings.ClearPreview();
            RepaintLive();
        }

        private void RepaintLive()
        {
            Th.Apply(Th.Current.Id);
            _abyss?.ThemeChanged(); _abyss?.ApplyWarnColor();
            _checklist?.ThemeChanged();
            _launcher?.RefreshState();
            _settings?.Refresh();
            _customColors?.Refresh();
        }

        /// <summary>One Custom colour back to its start theme's colour.</summary>
        public void ResetCustomColor(string key)
        {
            Settings.CustomColors?.Remove(key);
            SetTheme(CustomTheme.Id);
        }

        // ------------------------------------------------------------ copy a list to other characters
        /// <summary>Copies a list of the current character into the given characters (unchecked, merged by name, no duplicates).</summary>
        public string CopyListTo(ChecklistSection sec, System.Collections.Generic.IEnumerable<string> characterIds)
        {
            int added = 0, skipped = 0, targets = 0;
            string lastName = "";
            foreach (var id in characterIds.Distinct())
            {
                var c = Book.Characters.FirstOrDefault(x => x.Id == id);
                if (c == null || c == Book.Current) continue;
                var r = ListCopy.CopyInto(sec, c);
                added += r.Added; skipped += r.Skipped; targets++; lastName = c.Name;
            }
            if (targets == 0) return "";
            SaveBook();
            string who = targets == 1 ? lastName : $"{targets} characters";
            string what = added == 0 ? "nothing new" : added == 1 ? "1 item" : $"{added} items";
            return $"Copied \"{sec.Name}\" to {who}: {what}" + (skipped > 0 ? $", {skipped} already there" : "");
        }

        // ------------------------------------------------------------ quitting
        /// <summary>True while the app shuts down (windows may close for real).</summary>
        public bool Exiting { get; private set; }

        /// <summary>Launcher ×: "Quit Wingmate?" (unless turned off with "Don't ask again"), then quit everything.</summary>
        public void RequestQuit(Window? owner)
        {
            if (Exiting) return;
            if (Settings.AskBeforeQuit)
            {
                bool ok = ConfirmDialog.AskWithCheck(owner, "Quit Wingmate?", "Your alerts will stop.", "Quit", ConfirmKind.Danger, "Don't ask again", out bool dontAsk);
                if (!ok) return;
                if (dontAsk) { Settings.AskBeforeQuit = false; Settings.Save(); }
            }
            RememberOpenWindows(); // saved by ExitApp
            ExitApp();
        }

        public void ResetAllPositions()
        {
            if (_abyss != null) _abyss.ResetLayout(); else { Settings.Left = null; Settings.Top = null; Settings.Width = 520; }
            if (_checklist != null) _checklist.ResetLayout(); else { Settings.ChecklistLeft = null; Settings.ChecklistTop = null; Settings.ChecklistWidth = 340; Settings.ChecklistHeight = null; }
            Settings.LauncherWidth = null; Settings.LauncherHeight = null;
            if (_launcher != null)
            {
                _launcher.ResetSize();
                var wa = SystemParameters.WorkArea;
                _launcher.Left = wa.Left + (wa.Width - _launcher.ActualWidth) / 2;
                _launcher.Top = wa.Top + (wa.Height - _launcher.ActualHeight) / 2;
                Settings.LauncherLeft = Math.Round(_launcher.Left); Settings.LauncherTop = Math.Round(_launcher.Top);
            }
            else { Settings.LauncherLeft = null; Settings.LauncherTop = null; }
            if (_settings != null) _settings.ResetPosition(); else { Settings.SettingsLeft = null; Settings.SettingsTop = null; }
            if (_customColors != null) _customColors.ResetPosition(); else { Settings.CustomColorsLeft = null; Settings.CustomColorsTop = null; }
            Settings.ColorPickerLeft = null; Settings.ColorPickerTop = null; // the picker is modal, so never open here
            Settings.Save();
        }

        public int HiddenSectionCount =>
            Book.Current.Sections.Count(x => x.Hidden);

        public void ShowHiddenSections()
        {
            if (_checklist != null) { _checklist.ShowHiddenSections(); return; }
            foreach (var x in Book.Current.Sections) x.Hidden = false;
            SaveBook();
        }

        /// <summary>"Reset all lists…": confirm, then uncheck everything (items kept, hidden sections shown). Never celebrates.</summary>
        public void ResetAllLists(Window? owner)
        {
            if (!ConfirmDialog.Ask(owner, "Reset all lists?",
                    "Uncheck every item in every list? Your items stay; only the checkmarks are cleared.", "Reset all", ConfirmKind.Primary)) return;
            if (_checklist != null) { _checklist.ResetAllLists(); return; }
            Book.Current.ResetAll();
            SaveBook();
        }

        public void PreviewCelebration() => _checklist?.PreviewCelebration();
        public bool CanPreviewCelebration => ChecklistOpen && _checklist!.CanPreview;
        /// <summary>Padlock tooltip: the padlock toggles both ways; the hotkey (if on), tray and Settings are the alternatives.</summary>
        public static string LockTip(bool locked, string window)
        {
            var s = Settings;
            string hk = s.HotkeyEnabled ? Hotkey.Describe(s.HotkeyModifiers, s.HotkeyKey) + ", " : "";
            return locked
                ? $"Locked: clicks pass through the {window} window to the game. Click to unlock (or use {hk}the tray icon or Settings)."
                : $"Unlocked. Click to lock the {window} window so clicks pass through to the game (or use {hk}the tray icon or Settings).";
        }

        public bool? AbyssClickThrough => _abyss != null && _abyss.IsVisible ? _abyss.ClickThrough : null;
        public void SetAbyssClickThrough(bool on) => _abyss?.SetClickThrough(on);
        public bool? ChecklistClickThrough => _checklist != null && _checklist.IsVisible ? _checklist.ClickThrough : null;
        public void SetChecklistClickThrough(bool on) => _checklist?.SetClickThrough(on);

        /// <summary>Hotkey: if the open windows differ or are off, turn click-through on for both; if both on, turn both off.</summary>
        public void ToggleBothClickThrough()
        {
            var open = new System.Collections.Generic.List<bool>();
            if (AbyssOpen) open.Add(_abyss!.ClickThrough);
            if (ChecklistOpen) open.Add(_checklist!.ClickThrough);
            if (open.Count == 0) return;
            bool on = !open.All(x => x);
            if (AbyssOpen) _abyss!.SetClickThrough(on);
            if (ChecklistOpen) _checklist!.SetClickThrough(on);
        }

        /// <summary>(Re)registers the hotkey from the settings. Returns false if Windows refused it.</summary>
        public bool ApplyHotkey()
        {
            if (_hotkey == null) { HotkeyNote = Settings.HotkeyEnabled ? "Hotkeys are unavailable." : ""; return false; }
            int m = Settings.HotkeyModifiers, k = Settings.HotkeyKey;
            if (Settings.HotkeyEnabled && Hotkey.IsReserved(m, k)) { _hotkey.Clear(); HotkeyNote = "That combo is used by your other overlay. Pick another."; return false; }
            bool ok = _hotkey.Set(Settings.HotkeyEnabled, m, k);
            HotkeyNote = ok ? "" : $"{Hotkey.Describe(m, k)} is already in use by another app. Pick another.";
            _abyss?.RefreshBadges(); _checklist?.RefreshBadges(); // padlock tooltips name the hotkey
            return ok;
        }

        /// <summary>Pauses the hotkey while the user types a new combo in Settings.</summary>
        public void SuspendHotkey() => _hotkey?.Clear();

        public void TestAlert() { ShowAbyss(); _abyss?.TestAlert(); }

        public bool AbyssOpen => _abyss != null && _abyss.IsVisible;
        public bool ChecklistOpen => _checklist != null && _checklist.IsVisible;

        /// <summary>Quit only when every window was closed with × (a launcher or window hidden in the tray still counts as open).</summary>
        private void MaybeQuit() { if (_launcher == null && !_abyssActive && !_checklistActive) ExitApp(); }

        private void EnsureLauncherIfNothingShown() { if (_launcher == null && !AbyssOpen && !ChecklistOpen) ShowLauncher(); }

        public void ShowAbyss()
        {
            if (_abyss == null)
            {
                _abyss = new AbyssWindow();
                _abyss.IsVisibleChanged += (s, a) => _launcher?.RefreshState();
            }
            _abyssActive = true;
            _abyss.Show();
        }

        /// <summary>Launcher/tray toggle off.</summary>
        public void HideAbyss() { _abyss?.Hide(); _abyssActive = false; EnsureLauncherIfNothingShown(); }
        /// <summary>The window's – button: tuck into the tray.</summary>
        /// <summary>The window's × button.</summary>
        public void CloseAbyss() { _abyss?.Hide(); _abyssActive = false; MaybeQuit(); }
        public void ToggleAbyss() { if (AbyssOpen) HideAbyss(); else ShowAbyss(); }

        public void ShowChecklist()
        {
            if (Book.NeedsName) // first run: the checklist waits for a character name (entered in the launcher)
            {
                ShowLauncher();
                _launcher?.FocusNameBox();
                return;
            }
            if (_checklist == null)
            {
                _checklist = new ChecklistWindow();
                _checklist.IsVisibleChanged += (s, a) => _launcher?.RefreshState();
            }
            _checklistActive = true;
            _checklist.Show();
        }

        public void HideChecklist() { _checklist?.Hide(); _checklistActive = false; EnsureLauncherIfNothingShown(); }
        public void CloseChecklist() { _checklist?.Hide(); _checklistActive = false; MaybeQuit(); }
        public void ToggleChecklist() { if (ChecklistOpen) HideChecklist(); else ShowChecklist(); }

        public void SetMuted(bool on)
        {
            Settings.Muted = on;
            if (on) Voice.Stop();
            Settings.Save();
            _abyss?.RefreshBadges();
            _checklist?.RefreshBadges();
            _settings?.Refresh();
        }

        public void RegionChanged() { Settings.Save(); _abyss?.RegionChanged(); _checklist?.CheckResets(true); }

        public static void OpenSupport() => OpenUrl(SupportUrl);

        /// <summary>Opens a new email to BeeSpecial3D support.</summary>
        public static void OpenSupportEmail() => OpenUrl(Feedback.SupportMailtoUrl);

        /// <summary>Send feedback: a new GitHub issue prefilled with the app, schedule and Windows versions.</summary>
        public static void OpenFeedback()
        {
            var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            string app = v == null ? "" : $"{v.Major}.{v.Minor}.{v.Build}";
            string sched = "";
            try { sched = Schedule.Current.Version; } catch { }
            OpenUrl(Feedback.IssueUrl(app, sched, Environment.OSVersion.Version.ToString()));
        }

        public static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Write("open url: " + ex.Message); }
        }

        /// <summary>Startup: the windows that were open when Wingmate was last closed with the launcher's × (each at its
        /// saved position, brought on-screen), or just the launcher on first run. Never starts with nothing visible.</summary>
        private void OpenStartupWindows()
        {
            var open = Settings.StartupWindows;
            if (open == null) { ShowLauncher(); return; }
            if (open.Contains("alerts")) ShowAbyss();
            if (open.Contains("checklist")) { if (Book.NeedsName) _checklistSkipped = true; else ShowChecklist(); } // reopens once named
            if (open.Contains("launcher") || (!AbyssOpen && !ChecklistOpen)) ShowLauncher();
            if (open.Contains("settings")) ToggleSettings();
            if (open.Contains("customcolors") && Th.Current.Id == CustomTheme.Id) OpenCustomColors(); // never switches the theme at startup
        }

        private bool _checklistSkipped;

        /// <summary>First run: the name from the launcher's name box becomes the placeholder character's name (renamed in place,
        /// lists and progress kept). Unlocks the checklist; reopens it if the window restore skipped it. False for an empty name.</summary>
        public bool SaveFirstName(string? name, string? characterClass = null)
        {
            if (!Book.SetFirstName(name, characterClass)) return false;
            SaveBook();
            Log.Write("first character name saved");
            _checklist?.LoadCharacter();
            _launcher?.RefreshCharacter();
            _settings?.Refresh();
            if (_checklistSkipped) { _checklistSkipped = false; ShowChecklist(); }
            TestEgg.MaybeRun(Book.Current.Name);
            return true;
        }

        /// <summary>Remembers which windows are open (the launcher's × quit), for the next start.</summary>
        private void RememberOpenWindows()
        {
            var list = new System.Collections.Generic.List<string>();
            if (_launcher != null && _launcher.IsVisible) list.Add("launcher");
            if (AbyssOpen) list.Add("alerts");
            if (ChecklistOpen || (_checklistSkipped && Book.NeedsName)) list.Add("checklist"); // skipped for a missing name: still wanted
            if (_settings != null && _settings.IsVisible) list.Add("settings");
            if (_customColors != null && _customColors.IsVisible) list.Add("customcolors");
            Settings.OpenAtExit = _menuCompanions.WithPending(list); // closed only because the launcher is hidden: still open
        }

        public void ExitApp()
        {
            if (Exiting) return;
            Exiting = true;
            try { _checklist?.CommitActiveEdit(); } catch { }
            try { _abyss?.SaveLayout(); } catch { }
            try { _checklist?.SaveLayout(); } catch { }
            try { SaveBook(); } catch { }
            Settings.Save();
            Voice.Stop();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
            try { _hotkey?.Dispose(); } catch { }
            Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            try { _mutex?.ReleaseMutex(); } catch { }
            base.OnExit(e);
        }
    }
}
