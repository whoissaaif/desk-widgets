using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

namespace DeskWidgets
{
    // The main app window, laid out like Apple's web apps (design/apple-design.md §2.9, §17): a quiet
    // sidebar (categories, then Installed), a Large Title page header, and a grid of cards per
    // category. Drag a card onto the desktop (or double-click it) to add that widget. The window only
    // exists while open, so it costs nothing the rest of the time.
    sealed class LibraryWindow : Form
    {
        const string InstalledPage = "@installed", ExplorePage = "@explore", SettingsPage = "@settings";

        sealed class Section
        {
            public WidgetCategory Category;
            public SectionHeader Header;
            public List<WidgetCard> Cards = new List<WidgetCard>();
        }

        readonly SmoothPanel content;
        readonly Panel sidebar;
        readonly PageHeader header;
        readonly PillButton installButton;
        readonly EmptyState noneInstalled, exploreState;
        readonly PillButton uploadButton;
        readonly List<ExploreCard> exploreCards = new List<ExploreCard>();
        TextField exploreSearch;
        PillButton exploreSort;
        ExploreSort exploreSortBy = ExploreSort.Newest;
        readonly List<PluginRow> updates = new List<PluginRow>();
        bool exploreLoading;
        readonly List<Section> sections = new List<Section>();
        readonly List<WidgetCard> installedCards = new List<WidgetCard>();
        readonly List<PluginRow> turnedOff = new List<PluginRow>();
        readonly List<SidebarItem> nav = new List<SidebarItem>();
        readonly SidebarItem settings, collapse;
        // The sidebar narrows to a rail of icons (design/apple-design.md 17.3). Its text labels are
        // real controls, so they are hidden for the rail; the rows just lose their text.
        bool collapsed;
        Anim sidebarAnim;
        Label navTitle;
        readonly List<Label> navLabels = new List<Label>();
        static int SidebarWide { get { return Px(260); } }
        static int SidebarNarrow { get { return Px(58); } }
        SidebarItem startupToggle, highPriorityToggle, pixelShiftToggle;
        Label settingsAppearanceLabel, settingsBackupLabel;
        Label settingsArrangeLabel, settingsProfilesLabel;
        SidebarItem arrangeCorner;
        PillButton tidyNow, shuffleNow;
        // One row per profile, rebuilt whenever the list changes.
        readonly List<SidebarItem> profileItems = new List<SidebarItem>();
        PillButton profileNew, profileDuplicate, profileRename, profileDelete;
        PillButton backupExport, backupRestore;
        SidebarItem[] themeItems;
        Label updateLabel, updateStatus;
        PillButton updateInstall;
        RefreshButton updateRefresh;
        PillButton uninstallButton;
        string page; // category id, InstalledPage, SettingsPage, or null for all widgets

        public LibraryWindow()
        {
            Text = "Desk Widgets";
            Icon = App.AppIcon;
            BackColor = Theme.WindowBg;
            ForeColor = Theme.Label;
            Font = Theme.Footnote;
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(Px(980), Px(640));
            MinimumSize = new Size(Px(640), Px(420));

            content = new SmoothPanel { Dock = DockStyle.Fill, BackColor = Theme.WindowBg };
            content.HandleCreated += delegate { Theme.ApplyToScrollbars(content.Handle); };
            header = new PageHeader();
            content.Controls.Add(header);
            installButton = new PillButton("Install from File…", ButtonStyle.Tinted);
            installButton.Click += delegate { App.InstallFromFile(); };
            content.Controls.Add(installButton);
            noneInstalled = new EmptyState("No Installed Widgets", "Widgets you install from a file appear here.");
            content.Controls.Add(noneInstalled);
            uploadButton = new PillButton("Publish a Widget ↗", ButtonStyle.Tinted);
            uploadButton.Click += delegate { App.PublishWidget(); };
            content.Controls.Add(uploadButton);
            exploreState = new EmptyState("", "");
            content.Controls.Add(exploreState);
            BuildExploreControls();
            BuildCards();
            content.Resize += delegate { LayoutContent(); };

            collapsed = App.Current.SidebarCollapsed;
            sidebar = new Panel { Dock = DockStyle.Left, Width = collapsed ? SidebarNarrow : SidebarWide, BackColor = Theme.SidebarBg };
            // Top right of the sidebar, which is also where the rail's icons sit once it is narrow.
            collapse = new SidebarItem('\uE700', "");
            collapse.SetBounds(sidebar.Width - Px(12) - Px(34), Px(18), Px(34), Px(34));
            collapse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            collapse.Click += delegate { ToggleSidebar(); };
            sidebar.Controls.Add(collapse);
            BuildNav();
            settings = new SidebarItem('', "Settings");
            settings.SetBounds(Px(12), sidebar.Height - Px(50), sidebar.Width - Px(24), Px(34));
            settings.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            settings.Click += delegate { ShowPage(SettingsPage); };
            sidebar.Controls.Add(settings);
            BuildSettingsControls();

            Controls.Add(content);
            Controls.Add(sidebar);
            App.Current.WidgetsChanged += OnWidgetsChanged;
            WidgetRegistry.Changed += OnRegistryChanged;
            Theme.Changed += OnThemeChanged;
            ShowPage(null);
        }

        static int Px(float v) { return WidgetWindow.Px(v); }

        public void OpenSettings() { ShowPage(SettingsPage); }

        // ---- building ----

        // Cards per category, the Installed page's cards and its list of turned-off widgets.
        // A widget whose preview crashes gets no card.
        void BuildCards()
        {
            Func<WidgetType, WidgetCard> card = t =>
            {
                Bitmap preview = t.Snapshot();
                if (preview == null) return null;
                var c = new WidgetCard(t, preview);
                content.Controls.Add(c);
                return c;
            };
            foreach (var cat in WidgetRegistry.Categories)
            {
                var sec = new Section { Category = cat };
                foreach (var t in WidgetRegistry.InCategory(cat.Id))
                {
                    var c = card(t);
                    if (c != null) sec.Cards.Add(c);
                }
                if (sec.Cards.Count == 0) continue;
                sec.Header = new SectionHeader(cat.Name, cat.Description);
                string id = cat.Id;
                sec.Header.Click += delegate { ShowPage(id); };
                content.Controls.Add(sec.Header);
                sections.Add(sec);
            }
            foreach (var p in Plugins.Installed)
            {
                if (p.Type != null)
                {
                    var c = card(p.Type);
                    if (c != null) installedCards.Add(c);
                    if (p.UpdateVersion > p.Version)
                    {
                        var update = new PluginRow(p, true);
                        content.Controls.Add(update);
                        updates.Add(update);
                    }
                }
                else
                {
                    var row = new PluginRow(p, false);
                    content.Controls.Add(row);
                    turnedOff.Add(row);
                }
            }
        }

        void ClearCards()
        {
            var old = new List<Control>();
            foreach (var sec in sections) { old.Add(sec.Header); old.AddRange(sec.Cards.Cast<Control>()); }
            old.AddRange(installedCards.Cast<Control>());
            old.AddRange(turnedOff.Cast<Control>());
            old.AddRange(updates.Cast<Control>());
            foreach (var c in old) { content.Controls.Remove(c); c.Dispose(); }
            sections.Clear();
            installedCards.Clear();
            turnedOff.Clear();
            updates.Clear();
        }

        void BuildNav()
        {
            foreach (var c in sidebar.Controls.Cast<Control>().Where(c => c != settings && c != collapse).ToArray()) { sidebar.Controls.Remove(c); c.Dispose(); }
            nav.Clear();
            navLabels.Clear();
            navTitle = new Label { Text = "Desk Widgets", Font = Theme.Title3, ForeColor = Theme.Label, AutoSize = true, Location = new Point(Px(24), Px(22)), Visible = !collapsed };
            sidebar.Controls.Add(navTitle);
            int y = Px(72);
            AddNav('', "All Widgets", null, ref y);
            y += Px(12);
            AddGroupLabel("Categories", ref y);
            foreach (var sec in sections) AddNav(sec.Category.Glyph, sec.Category.Name, sec.Category.Id, ref y);
            y += Px(12);
            AddGroupLabel("Community", ref y);
            AddNav('\uE774', "Explore", ExplorePage, ref y);
            AddNav('', "Installed", InstalledPage, ref y);
        }

        void AddGroupLabel(string text, ref int y)
        {
            var l = new Label { Text = text, Font = Theme.CaptionEmphasized, ForeColor = Theme.Label2, AutoSize = true, Location = new Point(Px(24), y), Visible = !collapsed };
            sidebar.Controls.Add(l);
            navLabels.Add(l);
            y += Px(24);
        }

        void AddNav(char glyph, string text, string target, ref int y)
        {
            var item = new SidebarItem(glyph, text) { Tag = target };
            item.SetBounds(Px(12), y, sidebar.Width - Px(24), Px(34));
            item.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            item.Click += delegate
            {
                string t = (string)item.Tag;
                if (page == null && t != null && t != InstalledPage && t != ExplorePage && t != SettingsPage)
                {
                    var sec = sections.FirstOrDefault(s => s.Category.Id == t);
                    if (sec != null && sec.Header != null && sec.Header.Visible)
                    {
                        content.ScrollTo(sec.Header.Top - Px(12));
                        return;
                    }
                }
                ShowPage(t);
            };
            sidebar.Controls.Add(item);
            nav.Add(item);
            y += Px(36);
        }

        // Wide <-> rail. The labels go before it narrows and come back once it is wide again, so
        // they are never seen cut in half; the rows' own text gives way as the width does.
        void ToggleSidebar()
        {
            collapsed = !collapsed;
            App.Current.SidebarCollapsed = collapsed;
            if (collapsed) ShowNavLabels(false);
            if (sidebarAnim != null) sidebarAnim.Cancel();
            int to = collapsed ? SidebarNarrow : SidebarWide;
            sidebarAnim = Anim.Run(sidebar.Width, to, 180, delegate(float v) { sidebar.Width = (int)Math.Round(v); }, delegate
            {
                sidebarAnim = null;
                sidebar.Width = to;
                ShowNavLabels(!collapsed);
            });
        }

        void ShowNavLabels(bool show)
        {
            if (navTitle != null) navTitle.Visible = show;
            foreach (var l in navLabels) l.Visible = show;
        }

        void ShowPage(string target) { ShowPage(target, true); }

        // navigating: someone picked this page. Going to a page starts at its top and slides in;
        // being handed the same page again does neither. Installing a widget rebuilds the cards and
        // shows the page afresh, and that used to throw away where you were -- so installing a
        // second widget from the same row meant scrolling back down to find it.
        void ShowPage(string target, bool navigating)
        {
            page = target;
            foreach (var item in nav)
            {
                item.Selected = (string)item.Tag == target;
                item.Invalidate();
            }
            settings.Selected = target == SettingsPage;
            settings.Invalidate();
            var cat = sections.Select(s => s.Category).FirstOrDefault(c => c.Id == target);
            if (target == SettingsPage)
                header.Set("Settings", "");
            else if (target == ExplorePage)
            {
                header.Set("Explore", "Reviewed widgets from the community. Drag one onto your desktop, or choose Get.");
                // Only when someone comes here. Installing a widget shows this page again to
                // rebuild the cards, and that used to reload the whole list every time.
                if (navigating || exploreCards.Count == 0) LoadExplore();
            }
            else if (target == InstalledPage)
                header.Set("Installed", "Widgets you installed. Drag one onto your desktop to use it.");
            else if (cat != null)
                header.Set(cat.Name, cat.Description + ". Drag a widget onto your desktop, or double-click to add it.");
            else
                header.Set("All Widgets", "Drag a widget onto your desktop, or double-click to add it.");
            if (navigating)
            {
                content.ScrollToTop();
                content.SlideIn();
            }
            LayoutContent();
        }

        // ---- layout: header, then wrapping grids of cards ----

        void LayoutContent()
        {
            int pad = Px(32), gap = Px(20);
            int width = Math.Max(Px(200), content.ClientSize.Width - pad * 2);
            int y = Px(28);
            content.SuspendLayout();
            bool installed = page == InstalledPage, explore = page == ExplorePage, settingsOpen = page == SettingsPage;

            PillButton action = installed ? installButton : explore ? uploadButton : null;
            header.Width = width - (action != null ? action.Width + gap : 0);
            header.Location = new Point(pad, y);
            installButton.Visible = installed;
            uploadButton.Visible = explore;
            if (action != null) action.Location = new Point(pad + width - action.Width, y + Px(6));
            y += header.Height + Px(24);

            // Settings page controls.
            startupToggle.Visible = settingsOpen;
            highPriorityToggle.Visible = settingsOpen;
            pixelShiftToggle.Visible = settingsOpen;
            settingsAppearanceLabel.Visible = settingsOpen;
            settingsBackupLabel.Visible = settingsOpen;
            backupExport.Visible = settingsOpen;
            backupRestore.Visible = settingsOpen;
            updateLabel.Visible = settingsOpen;
            updateRefresh.Visible = settingsOpen && !App.IsPackaged;
            updateStatus.Visible = settingsOpen && updateStatus.Visible;
            updateInstall.Visible = settingsOpen && updateInstall.Visible;
            uninstallButton.Visible = settingsOpen;
            settingsArrangeLabel.Visible = settingsOpen;
            arrangeCorner.Visible = settingsOpen;
            tidyNow.Visible = settingsOpen;
            shuffleNow.Visible = settingsOpen;
            settingsProfilesLabel.Visible = settingsOpen;
            profileNew.Visible = settingsOpen;
            profileDuplicate.Visible = settingsOpen;
            profileRename.Visible = settingsOpen;
            profileDelete.Visible = settingsOpen && profileItems.Count > 1;
            foreach (var row in profileItems) row.Visible = settingsOpen;
            foreach (var t in themeItems) t.Visible = settingsOpen;
            if (settingsOpen) y = LayoutSettings(pad, width, y);

            // Search and sort sit between the title and the grid, and only on Explore. They stay
            // hidden until there is a list to narrow.
            bool exploreTools = explore && exploreCards.Count > 0;
            exploreSearch.Visible = exploreTools;
            exploreSort.Visible = exploreTools;
            List<ExploreCard> shown = explore ? VisibleExploreCards() : new List<ExploreCard>();
            foreach (var card in exploreCards) card.Visible = explore && shown.Contains(card);
            if (exploreTools)
            {
                exploreSort.Location = new Point(pad + width - exploreSort.Width, y);
                exploreSearch.SetBounds(pad, y, width - exploreSort.Width - gap, exploreSearch.Height);
                y += Math.Max(exploreSearch.Height, exploreSort.Height) + Px(20);
            }
            exploreState.Visible = explore && shown.Count == 0;
            if (exploreState.Visible)
            {
                exploreState.SetBounds(pad, y + Px(80), width, exploreState.Height);
                y += Px(80) + exploreState.Height;
            }
            if (explore) y = Grid(shown, pad, width, y) + Px(32);

            foreach (var sec in sections)
            {
                bool show = page == null || sec.Category.Id == page;
                sec.Header.Visible = show && page == null;
                foreach (var card in sec.Cards) card.Visible = show;
                if (!show) continue;
                if (page == null)
                {
                    sec.Header.SetBounds(pad, y, width, sec.Header.Height);
                    y += sec.Header.Height + Px(12);
                }
                y = Grid(sec.Cards, pad, width, y) + Px(32);
            }

            foreach (var card in installedCards) card.Visible = installed;
            foreach (var row in turnedOff) row.Visible = installed;
            foreach (var row in updates) row.Visible = installed;
            noneInstalled.Visible = installed && installedCards.Count == 0 && turnedOff.Count == 0;
            if (noneInstalled.Visible)
            {
                noneInstalled.SetBounds(pad, y + Px(80), width, noneInstalled.Height);
                y += Px(80) + noneInstalled.Height;
            }
            if (installed)
            {
                y = Group(updates, pad, width, y);
                if (installedCards.Count > 0) y = Grid(installedCards, pad, width, y) + Px(32);
                y = Group(turnedOff, pad, width, y);
            }
            content.ContentHeight = y + Px(32);
            content.ResumeLayout();
        }

        // Cards flow left to right and wrap; medium widgets have double-width cards.
        int Grid<T>(List<T> cards, int pad, int width, int y) where T : Control
        {
            if (cards.Count == 0) return y;
            int gap = Px(20), x = pad, h = cards[0].Height;
            foreach (var card in cards)
            {
                if (x > pad && x + card.Width > pad + width) { x = pad; y += h + gap; }
                card.Location = new Point(x, y);
                x += card.Width + gap;
            }
            return y + h;
        }

        // Rows stacked into one grouped inset list.
        int Group(List<PluginRow> rows, int pad, int width, int y)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].First = i == 0;
                rows[i].Last = i == rows.Count - 1;
                rows[i].SetBounds(pad, y, width, rows[i].Height);
                y += rows[i].Height;
            }
            return rows.Count > 0 ? y + Px(32) : y;
        }

        // ---- Settings page ----

        void BuildSettingsControls()
        {
            startupToggle = new SidebarItem('', "Start with Windows") { Toggle = true, On = App.StartWithWindows, Subtitle = "Launch quietly when you sign in" };
            startupToggle.Click += delegate
            {
                bool on = !startupToggle.On;
                try { App.StartWithWindows = on; }
                catch (Exception) { }
                startupToggle.On = App.StartWithWindows;
                startupToggle.Invalidate();
            };
            content.Controls.Add(startupToggle);

            highPriorityToggle = new SidebarItem('', "High Priority") { Toggle = true, On = App.Current.HighPriority, Subtitle = "Start faster at login and raise CPU priority" };
            highPriorityToggle.Click += delegate
            {
                App.Current.HighPriority = !App.Current.HighPriority;
                highPriorityToggle.On = App.Current.HighPriority;
                highPriorityToggle.Invalidate();
            };
            content.Controls.Add(highPriorityToggle);

            pixelShiftToggle = new SidebarItem('', "OLED Pixel Shift") { Toggle = true, On = App.Current.PixelShift, Subtitle = "Move widgets a few pixels to prevent burn-in" };
            pixelShiftToggle.Click += delegate
            {
                App.Current.PixelShift = !App.Current.PixelShift;
                pixelShiftToggle.On = App.Current.PixelShift;
                pixelShiftToggle.Invalidate();
            };
            content.Controls.Add(pixelShiftToggle);

            settingsAppearanceLabel = new Label { Text = "Appearance", Font = Theme.CaptionEmphasized, ForeColor = Theme.Label2, AutoSize = true };
            content.Controls.Add(settingsAppearanceLabel);

            string[] labels = { "System", "Light", "Dark" };
            string[] subtitles = { "Follows your Windows theme", "Always light", "Always dark" };
            AppTheme[] values = { AppTheme.System, AppTheme.Light, AppTheme.Dark };
            themeItems = new SidebarItem[labels.Length];
            for (int i = 0; i < labels.Length; i++)
            {
                int idx = i;
                bool active = App.Current.AppThemeChoice == values[i];
                var item = new SidebarItem(active ? '' : '\0', labels[i]) { Selected = active, Subtitle = subtitles[i] };
                item.Click += delegate
                {
                    App.Current.AppThemeChoice = values[idx];
                    for (int j = 0; j < themeItems.Length; j++)
                    {
                        bool on = j == idx;
                        themeItems[j].Selected = on;
                        themeItems[j].Glyph = on ? '' : '\0';
                        themeItems[j].Invalidate();
                    }
                };
                content.Controls.Add(item);
                themeItems[i] = item;
            }

            settingsArrangeLabel = new Label { Text = "Arrange", Font = Theme.CaptionEmphasized, ForeColor = Theme.Label2, AutoSize = true };
            content.Controls.Add(settingsArrangeLabel);

            arrangeCorner = new SidebarItem('\0', "Widget Area") { Subtitle = AreaSubtitle() };
            arrangeCorner.Click += delegate
            {
                var menu = new PopupMenu();
                menu.Add("Draw Area on Desktop…", delegate
                {
                    WindowState = FormWindowState.Minimized; // the area is drawn on the desktop
                    Arrange.EnterAndSetArea();
                });
                if (Screen.AllScreens.Any(WidgetArea.IsCustom))
                    menu.Add("Use Whole Screen", delegate
                    {
                        foreach (var s in Screen.AllScreens) WidgetArea.Clear(s);
                        arrangeCorner.Subtitle = AreaSubtitle();
                        arrangeCorner.Invalidate();
                    });
                menu.Show(Cursor.Position);
            };
            content.Controls.Add(arrangeCorner);

            tidyNow = new PillButton("Tidy Up Now", ButtonStyle.Grey);
            tidyNow.Click += delegate { WidgetLayout.TidyAll(false); };
            content.Controls.Add(tidyNow);

            shuffleNow = new PillButton("Shuffle", ButtonStyle.Grey);
            shuffleNow.Click += delegate { WidgetLayout.TidyAll(true); };
            content.Controls.Add(shuffleNow);

            settingsProfilesLabel = new Label { Text = "Profiles", Font = Theme.CaptionEmphasized, ForeColor = Theme.Label2, AutoSize = true };
            content.Controls.Add(settingsProfilesLabel);

            profileNew = new PillButton("New Profile…", ButtonStyle.Grey);
            profileNew.Click += delegate { NewProfile(false); };
            content.Controls.Add(profileNew);

            profileDuplicate = new PillButton("Duplicate", ButtonStyle.Grey);
            profileDuplicate.Click += delegate { NewProfile(true); };
            content.Controls.Add(profileDuplicate);

            profileRename = new PillButton("Rename…", ButtonStyle.Grey);
            profileRename.Click += delegate { RenameProfile(); };
            content.Controls.Add(profileRename);

            profileDelete = new PillButton("Delete", ButtonStyle.Destructive);
            profileDelete.Click += delegate { DeleteProfile(); };
            content.Controls.Add(profileDelete);

            RebuildProfileRows();

            updateLabel = new Label { Text = App.IsPackaged ? "Updates come from the Microsoft Store" : "Check for Updates",
                Font = Theme.Body, ForeColor = Theme.Label, AutoSize = true };
            content.Controls.Add(updateLabel);

            updateStatus = new Label { Font = Theme.Footnote, ForeColor = Theme.Label2, AutoSize = true, Visible = false };
            content.Controls.Add(updateStatus);

            updateInstall = new PillButton("Install", ButtonStyle.Primary) { Visible = false };
            updateInstall.Click += delegate { AppUpdater.PromptInstall(); };
            content.Controls.Add(updateInstall);

            updateRefresh = new RefreshButton();
            updateRefresh.Click += delegate
            {
                if (updateRefresh.Spinning) return;
                updateStatus.Visible = false;
                updateInstall.Visible = false;
                updateRefresh.StartSpin();
                AppUpdater.CheckManual(delegate(bool found)
                {
                    updateRefresh.StopSpin();
                    Color targetColor = found ? Theme.Label : Color.FromArgb(52, 199, 89);
                    updateStatus.Text = found ? "Update available" : "Up to date";
                    updateStatus.ForeColor = content.BackColor;
                    updateStatus.Visible = true;
                    Anim.Run(0f, 1f, 200, delegate(float v)
                    {
                        if (!IsDisposed) updateStatus.ForeColor = Theme.Blend(content.BackColor, targetColor, v);
                    });
                    updateInstall.Visible = found;
                    LayoutContent();
                });
            };
            content.Controls.Add(updateRefresh);

            settingsBackupLabel = new Label { Text = "Backup", Font = Theme.CaptionEmphasized, ForeColor = Theme.Label2, AutoSize = true };
            content.Controls.Add(settingsBackupLabel);

            backupExport = new PillButton("Export Backup…", ButtonStyle.Grey);
            backupExport.Click += delegate { Backup.Export(); };
            content.Controls.Add(backupExport);

            backupRestore = new PillButton("Restore from Backup…", ButtonStyle.Grey);
            backupRestore.Click += delegate { Backup.Import(); };
            content.Controls.Add(backupRestore);

            uninstallButton = new PillButton("Uninstall Desk Widgets", ButtonStyle.Destructive);
            uninstallButton.Click += delegate { App.Current.UninstallApp(); };
            content.Controls.Add(uninstallButton);
        }

        static string AreaSubtitle()
        {
            int set = Screen.AllScreens.Count(WidgetArea.IsCustom);
            if (set == 0) return "Tidy Up uses the whole screen";
            if (Screen.AllScreens.Length == 1) return "Tidy Up stays inside the area you drew";
            return "Drawn on " + set + " of " + Screen.AllScreens.Length + " screens";
        }

        // ---- Profiles ----

        // The rows are the list, so they are thrown away and made again whenever it changes.
        void RebuildProfileRows()
        {
            foreach (var row in profileItems) { content.Controls.Remove(row); row.Dispose(); }
            profileItems.Clear();

            string active = Profiles.Active;
            foreach (string name in Profiles.Names)
            {
                string n = name;
                bool on = n == active;
                int count = CountInProfile(n);
                var row = new SidebarItem(on ? '' : '\0', n)
                {
                    Selected = on,
                    Subtitle = count == 1 ? "1 widget" : count + " widgets"
                };
                row.Click += delegate
                {
                    if (n == Profiles.Active) return;
                    Profiles.SwitchTo(n);
                    RebuildProfileRows();
                    LayoutContent();
                };
                content.Controls.Add(row);
                profileItems.Add(row);
            }
            // Nothing to delete while there is only one profile; hidden rather than dimmed (§17.4).
            if (profileDelete != null) profileDelete.Visible = page == SettingsPage && profileItems.Count > 1;
        }

        static int CountInProfile(string name)
        {
            if (App.Current == null) return 0;
            return App.Current.Store.Sections.Count(s => s.Type.Length > 0 && Profiles.Of(s) == name);
        }

        void NewProfile(bool copyCurrent)
        {
            string hint = copyCurrent
                ? "The widgets on your desktop now are copied into the new profile."
                : "A new profile starts with an empty desktop. Your current one is kept.";
            string suggestion = copyCurrent ? NextCopyName() : NextNewName();

            while (true)
            {
                string[] answer = InputDialog.Ask(copyCurrent ? "Duplicate Profile" : "New Profile", hint,
                    new[] { new InputDialog.Field { Label = "Name", Value = suggestion } }, "Create");
                if (answer == null) return;
                string name = answer[0].Trim();
                string problem = Profiles.Validate(name);
                if (problem != null) { AlertDialog.Show("Can't Use That Name", problem); suggestion = name; continue; }
                if (copyCurrent) Profiles.Duplicate(name); else Profiles.Create(name);
                RebuildProfileRows();
                LayoutContent();
                Toast.Show("Switched to " + name, copyCurrent ? "A copy of your desktop." : "An empty desktop to fill.");
                return;
            }
        }

        static string NextNewName()
        {
            for (int i = 2; ; i++)
            {
                string candidate = "Profile " + i;
                if (!Profiles.Exists(candidate)) return candidate;
            }
        }

        static string NextCopyName()
        {
            string baseName = Profiles.Active + " Copy";
            if (!Profiles.Exists(baseName)) return baseName;
            for (int i = 2; ; i++)
                if (!Profiles.Exists(baseName + " " + i)) return baseName + " " + i;
        }

        void RenameProfile()
        {
            string from = Profiles.Active;
            while (true)
            {
                string[] answer = InputDialog.Ask("Rename Profile", "The widgets in it don't change.",
                    new[] { new InputDialog.Field { Label = "Name", Value = from } }, "Rename");
                if (answer == null) return;
                string to = answer[0].Trim();
                if (to == from) return;
                string problem = Profiles.Validate(to);
                if (problem != null) { AlertDialog.Show("Can't Use That Name", problem); continue; }
                Profiles.Rename(from, to);
                RebuildProfileRows();
                LayoutContent();
                return;
            }
        }

        void DeleteProfile()
        {
            string name = Profiles.Active;
            if (Profiles.Names.Count < 2) return;
            int count = CountInProfile(name);
            string what = count == 0 ? "It has no widgets in it."
                : count == 1 ? "Its widget and its settings will be removed."
                : "Its " + count + " widgets and their settings will be removed.";
            if (!AlertDialog.Confirm("Delete “" + name + "”?", what, "Delete")) return;
            Profiles.Delete(name);
            RebuildProfileRows();
            LayoutContent();
        }

        int LayoutSettings(int pad, int width, int y)
        {
            int rowW = Math.Min(width, Px(500));

            startupToggle.SetBounds(pad, y, rowW, Px(52));
            y += Px(52);
            highPriorityToggle.SetBounds(pad, y, rowW, Px(52));
            y += Px(52);
            pixelShiftToggle.SetBounds(pad, y, rowW, Px(52));
            y += Px(52) + Px(24);

            settingsAppearanceLabel.Location = new Point(pad, y);
            y += settingsAppearanceLabel.Height + Px(8);
            for (int i = 0; i < themeItems.Length; i++)
            {
                themeItems[i].SetBounds(pad, y, rowW, Px(46));
                y += Px(46);
            }
            y += Px(24);

            settingsArrangeLabel.Location = new Point(pad, y);
            y += settingsArrangeLabel.Height + Px(8);
            arrangeCorner.SetBounds(pad, y, rowW, Px(52));
            y += Px(52) + Px(12);
            tidyNow.Location = new Point(pad, y);
            shuffleNow.Location = new Point(tidyNow.Right + Px(8), y);
            y += tidyNow.Height + Px(24);

            settingsProfilesLabel.Location = new Point(pad, y);
            y += settingsProfilesLabel.Height + Px(8);
            foreach (var row in profileItems)
            {
                row.SetBounds(pad, y, rowW, Px(46));
                y += Px(46);
            }
            y += Px(12);
            profileNew.Location = new Point(pad, y);
            profileDuplicate.Location = new Point(profileNew.Right + Px(8), y);
            profileRename.Location = new Point(profileDuplicate.Right + Px(8), y);
            profileDelete.Location = new Point(profileRename.Right + Px(8), y);
            y += profileNew.Height + Px(24);

            int midY = y + (Px(32) - updateLabel.Height) / 2;
            updateLabel.Location = new Point(pad, midY);
            updateRefresh.Location = new Point(pad + rowW - updateRefresh.Width, y);
            int right = updateRefresh.Left - Px(8);
            if (updateInstall.Visible)
            {
                updateInstall.Location = new Point(right - updateInstall.Width, y + (Px(32) - updateInstall.Height) / 2);
                right = updateInstall.Left - Px(8);
            }
            if (updateStatus.Visible)
                updateStatus.Location = new Point(right - updateStatus.PreferredWidth, midY);
            y += Px(44) + Px(12);

            settingsBackupLabel.Location = new Point(pad, y);
            y += settingsBackupLabel.Height + Px(8);
            backupExport.Location = new Point(pad, y);
            backupRestore.Location = new Point(backupExport.Right + Px(8), y);
            y += backupExport.Height + Px(24);

            uninstallButton.Location = new Point(pad, y);
            y += uninstallButton.Height + Px(16);

            return y;
        }

        // ---- Explore: search and sort ----

        // Newest is the order the gallery already lists them in, so it costs nothing and stays the
        // default. Name rearranges the list the app is already holding: all of Explore arrives in
        // one file, so there is nothing more to ask for and no paging.
        enum ExploreSort { Newest, Name }

        static string SortName(ExploreSort s)
        {
            switch (s)
            {
                case ExploreSort.Name: return "Name";
                default: return "Newest";
            }
        }

        void BuildExploreControls()
        {
            exploreSearch = new TextField("", false) { Placeholder = "Search widgets" };
            exploreSearch.Box.TextChanged += delegate { LayoutContent(); };
            content.Controls.Add(exploreSearch);

            // Sized from its longest label so choosing a shorter one never shifts the row. The
            // chevron is U+25BE and not a Fluent icon glyph: this button paints with Theme.Button,
            // the text font, which has no icon glyphs and would draw a blank box instead.
            exploreSort = new PillButton(SortName(ExploreSort.Newest) + "  ▾", ButtonStyle.Grey);
            exploreSort.Text = SortName(exploreSortBy) + "  ▾";
            exploreSort.Click += delegate { ShowSortMenu(); };
            content.Controls.Add(exploreSort);
        }

        void ShowSortMenu()
        {
            var menu = new PopupMenu();
            foreach (ExploreSort option in new[] { ExploreSort.Newest, ExploreSort.Name })
            {
                ExploreSort chosen = option; // captured per item, not once for the whole loop
                menu.AddChoice(SortName(chosen), exploreSortBy == chosen, delegate
                {
                    exploreSortBy = chosen;
                    exploreSort.Text = SortName(chosen) + "  ▾";
                    exploreSort.Invalidate();
                    LayoutContent();
                });
            }
            menu.Show(exploreSort.PointToScreen(new Point(0, exploreSort.Height + Px(4))));
        }

        // The cards to show, in order: search narrows, sort arranges.
        List<ExploreCard> VisibleExploreCards()
        {
            string q = exploreSearch.Box.Text.Trim();
            IEnumerable<ExploreCard> cards = exploreCards.Where(c => c.Matches(q));
            if (exploreSortBy == ExploreSort.Name)
                cards = cards.OrderBy(c => c.Listing.Name, StringComparer.CurrentCultureIgnoreCase);
            return cards.ToList();
        }

        // ---- Explore ----

        static string ExploreKey(Community.Listing l) { return l.Id + "_" + l.Version; }

        // Explore keeps what it has. The cards come from the kept list first (Community.KeptExplore),
        // and the gallery is asked only when that copy has gone stale. Whatever comes back is merged
        // into the cards already up, so nothing blinks and the page stays where it was scrolled to.
        void LoadExplore()
        {
            if (!Community.Configured)
            {
                exploreState.Set("Explore Isn’t Connected Yet", "Community widgets appear here once the gallery is online.");
                return;
            }
            if (exploreLoading) return;
            bool empty = exploreCards.Count == 0;
            if (!empty && Community.ExploreFresh) return;
            exploreLoading = true;
            if (empty) exploreState.Set("Loading…", "");
            // Cards that already show their picture keep it: only the rest are read or downloaded.
            var pictured = new HashSet<string>(exploreCards.Where(c => c.HasPreview).Select(c => ExploreKey(c.Listing)));
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                if (empty)
                {
                    List<Community.Listing> kept = Community.KeptExplore();
                    if (kept != null && kept.Count > 0)
                    {
                        var pictures = Community.FetchPreviews(kept, true);
                        foreach (var l in kept) if (pictures[l] != null) pictured.Add(ExploreKey(l));
                        // A fresh list means the gallery has nothing newer to say, so it isn't asked
                        // again. Pictures are cached on their own, though: the ones the disk didn't
                        // have are still fetched, or a download that failed once would leave those
                        // cards saying "No Preview" for as long as the app ran.
                        bool fresh = Community.ExploreFresh;
                        List<Community.Listing> missing = fresh
                            ? kept.Where(l => !pictured.Contains(ExploreKey(l))).ToList() : null;
                        bool settled = fresh && missing.Count == 0;
                        App.RunOnUi(delegate { ShowExplore(kept, pictures, settled); });
                        if (settled) return;
                        if (fresh)
                        {
                            var late = new Dictionary<Community.Listing, Bitmap>();
                            try { late = Community.FetchPreviews(missing, false); }
                            catch (Exception) { }
                            App.RunOnUi(delegate { ShowExplore(kept, late, true); });
                            return;
                        }
                    }
                }
                List<Community.Listing> list = null;
                var previews = new Dictionary<Community.Listing, Bitmap>();
                try
                {
                    list = Community.Explore();
                    previews = Community.FetchPreviews(list.Where(l => !pictured.Contains(ExploreKey(l))).ToList(), false);
                    Community.PrunePreviews(list);
                }
                catch (Exception) { list = null; }
                App.RunOnUi(delegate { ShowExplore(list, previews, true); });
            });
        }

        // Puts a list on the page by changing as little as possible: a card whose widget and
        // version are still listed stays, new ones are added, and the ones
        // no longer listed go. list is null when the gallery couldn't be reached.
        void ShowExplore(List<Community.Listing> list, Dictionary<Community.Listing, Bitmap> previews, bool done)
        {
            if (done) exploreLoading = false;
            if (IsDisposed || list == null)
            {
                foreach (var b in previews.Values) if (b != null) b.Dispose();
                // Offline: keep the cards from before if there are any.
                if (!IsDisposed && exploreCards.Count == 0)
                {
                    exploreState.Set("Explore Couldn’t Load", "Check your connection, then open Explore again.");
                    LayoutContent();
                }
                return;
            }
            var old = new Dictionary<string, ExploreCard>();
            foreach (var c in exploreCards) old[ExploreKey(c.Listing)] = c;
            exploreCards.Clear();
            content.SuspendLayout();
            foreach (var l in list)
            {
                Bitmap picture;
                previews.TryGetValue(l, out picture);
                ExploreCard card;
                if (old.TryGetValue(ExploreKey(l), out card))
                {
                    old.Remove(ExploreKey(l));
                    card.Relist(l, picture);
                }
                else
                {
                    card = new ExploreCard(l, picture);
                    content.Controls.Add(card);
                }
                card.Invalidate();
                exploreCards.Add(card);
            }
            foreach (var gone in old.Values) { content.Controls.Remove(gone); gone.Dispose(); }
            content.ResumeLayout();
            if (list.Count == 0) exploreState.Set("Nothing Here Yet", "Reviewed community widgets will appear here.");
            else exploreState.Set("No Matches", "No widget here matches what you typed.");
            LayoutContent();
        }

        // ---- changes ----

        void OnWidgetsChanged()
        {
            foreach (Control c in content.Controls) c.Invalidate();
        }

        // Community widgets were installed, removed, turned on or off: rebuild the cards. Posted, so a
        // preview that crashes (and turns its widget off) mid-rebuild doesn't start a rebuild inside it.
        bool rebuildPosted;

        void OnRegistryChanged()
        {
            if (rebuildPosted || !IsHandleCreated) return;
            rebuildPosted = true;
            BeginInvoke(new Action(Rebuild));
        }

        void Rebuild()
        {
            rebuildPosted = false;
            if (IsDisposed) return;
            content.SuspendLayout();
            ClearCards();
            BuildCards();
            content.ResumeLayout();
            BuildNav();
            foreach (var c in exploreCards) c.RefreshState();
            ShowPage(page == InstalledPage || page == ExplorePage || page == SettingsPage || sections.Exists(s => s.Category.Id == page) ? page : null,
                     false);
        }

        // Windows switched light/dark: recolor everything.
        void OnThemeChanged()
        {
            BackColor = content.BackColor = Theme.WindowBg;
            sidebar.BackColor = Theme.SidebarBg;
            Theme.ApplyToWindow(Handle);
            Theme.ApplyToScrollbars(content.Handle);
            content.ApplyScrollbarTheme();
            settingsAppearanceLabel.ForeColor = Theme.Label2;
            settingsBackupLabel.ForeColor = Theme.Label2;
            updateLabel.ForeColor = Theme.Label;
            BuildNav();
            ShowPage(page, false); // a repaint for the new theme, not a move to another page
            foreach (Control c in content.Controls) c.Invalidate();
            settings.Invalidate();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Theme.ApplyToWindow(Handle);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            App.Current.WidgetsChanged -= OnWidgetsChanged;
            WidgetRegistry.Changed -= OnRegistryChanged;
            Theme.Changed -= OnThemeChanged;
            base.OnFormClosed(e);
        }
    }

    // Base for the library's painted parts: double-buffered, cleared to the parent's color.
    // Subclasses that want smooth hover transitions call AnimateHover(true/false) from their mouse
    // handlers and read HoverBlend (0..1) in Draw. A single shared timer drives all active fades.
    abstract class PaintedControl : Control
    {
        static readonly Timer hoverAnim = new Timer { Interval = 12 };
        static readonly List<PaintedControl> hoverQueue = new List<PaintedControl>();
        protected float HoverBlend;
        bool hoverTarget;

        static PaintedControl()
        {
            hoverAnim.Tick += delegate
            {
                for (int i = hoverQueue.Count - 1; i >= 0; i--)
                {
                    var c = hoverQueue[i];
                    float to = c.hoverTarget ? 1f : 0f;
                    float diff = to - c.HoverBlend;
                    if (Math.Abs(diff) < 0.02f)
                    {
                        c.HoverBlend = to;
                        hoverQueue.RemoveAt(i);
                    }
                    else
                        c.HoverBlend += diff * 0.22f;
                    c.Invalidate();
                    foreach (Control child in c.Controls) child.Invalidate();
                }
                if (hoverQueue.Count == 0) hoverAnim.Stop();
            };
        }

        protected PaintedControl()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected void AnimateHover(bool on)
        {
            hoverTarget = on;
            if (!hoverQueue.Contains(this)) hoverQueue.Add(this);
            hoverAnim.Start();
        }

        protected static int Px(float v) { return WidgetWindow.Px(v); }

        // A picture at the size it is drawn. Cards used to scale their preview on every paint,
        // and a scroll repaints a row of them each frame: that scaling was most of the stutter.
        // The caller keeps the copy and disposes it.
        protected static Bitmap Fitted(Bitmap source, ref Bitmap kept, int w, int h)
        {
            if (kept != null && kept.Width == w && kept.Height == h) return kept;
            if (kept != null) { kept.Dispose(); kept = null; }
            if (w < 1 || h < 1) return null;
            kept = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(kept))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(source, new Rectangle(0, 0, w, h));
            }
            return kept;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent != null ? Parent.BackColor : Theme.WindowBg);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Draw(e.Graphics);
        }

        protected abstract void Draw(Graphics g);

        protected override void Dispose(bool disposing)
        {
            if (disposing) hoverQueue.Remove(this);
            base.Dispose(disposing);
        }
    }

    // Large Title (34/700) over one line of secondary text.
    sealed class PageHeader : PaintedControl
    {
        string title = "", subtitle = "";

        public void Set(string title, string subtitle)
        {
            this.title = title;
            this.subtitle = subtitle;
            Height = Px(41) + Px(4) + Theme.Footnote.Height;
            Invalidate();
        }

        protected override void Draw(Graphics g)
        {
            TextRenderer.DrawText(g, title, Theme.LargeTitle, Point.Empty, Theme.Label, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, subtitle, Theme.Footnote, new Rectangle(0, Px(45), Width, Theme.Footnote.Height + Px(4)),
                Theme.Label2, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }
    }

    // Nothing to show yet: a centered headline and one line of help, both secondary.
    sealed class EmptyState : PaintedControl
    {
        string title, message;

        public EmptyState(string title, string message)
        {
            this.title = title;
            this.message = message;
            Height = Px(28) + Px(6) + Theme.Footnote.Height;
        }

        public void Set(string title, string message)
        {
            this.title = title;
            this.message = message;
            Invalidate();
        }

        protected override void Draw(Graphics g)
        {
            var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(g, title, Theme.Font(22, 700), new Rectangle(0, 0, Width, Px(28)), Theme.Label2, flags);
            TextRenderer.DrawText(g, message, Theme.Footnote, new Rectangle(0, Px(34), Width, Theme.Footnote.Height), Theme.Label2, flags);
        }
    }

    // A section title with a chevron (opens the category) and its description.
    sealed class SectionHeader : PaintedControl
    {
        readonly string title, description;

        public SectionHeader(string title, string description)
        {
            this.title = title;
            this.description = description;
            Cursor = Cursors.Hand;
            Height = Px(22) + Px(2) + Theme.Footnote.Height;
        }

        protected override void Draw(Graphics g)
        {
            var flags = TextFormatFlags.NoPadding;
            Size t = TextRenderer.MeasureText(g, title, Theme.SectionTitle, Size.Empty, flags);
            TextRenderer.DrawText(g, title, Theme.SectionTitle, Point.Empty, Theme.Label, flags);
            TextRenderer.DrawText(g, "›", Theme.SectionTitle, new Point(t.Width + Px(6), 0), Theme.Label2, flags);
            TextRenderer.DrawText(g, description, Theme.Footnote, new Rectangle(0, Px(24), Width, Theme.Footnote.Height + Px(2)),
                Theme.Label2, flags | TextFormatFlags.EndEllipsis);
        }
    }

    // A source-list row: a blue line icon and a label; the selection is a subtle fill (§8.11).
    // As a toggle it shows a switch on the right instead.
    sealed class SidebarItem : PaintedControl
    {
        public char Glyph;
        public string Subtitle;
        public bool Toggle;

        bool selectedValue;
        float selectionBlend;
        Anim selectionAnim;

        bool onValue;
        float toggleBlend;
        Anim toggleAnim;

        public bool Selected
        {
            get { return selectedValue; }
            set
            {
                if (value == selectedValue) return;
                selectedValue = value;
                if (IsHandleCreated)
                {
                    if (selectionAnim != null) selectionAnim.Cancel();
                    selectionAnim = Anim.Run(selectionBlend, value ? 1f : 0f, 120,
                        delegate(float v) { selectionBlend = v; Invalidate(); }, delegate { selectionAnim = null; });
                }
                else
                    selectionBlend = value ? 1f : 0f;
            }
        }

        public bool On
        {
            get { return onValue; }
            set
            {
                if (value == onValue) return;
                onValue = value;
                if (IsHandleCreated)
                {
                    if (toggleAnim != null) toggleAnim.Cancel();
                    toggleAnim = Anim.Run(toggleBlend, value ? 1f : 0f, 150,
                        delegate(float v) { toggleBlend = v; Invalidate(); }, delegate { toggleAnim = null; });
                }
                else
                    toggleBlend = value ? 1f : 0f;
            }
        }

        public SidebarItem(char glyph, string text)
        {
            Glyph = glyph;
            Text = text;
            Cursor = Cursors.Hand;
        }

        protected override void Draw(Graphics g)
        {
            var r = new RectangleF(0, 0, Width - 1, Height - 1);
            float blend = Math.Max(selectionBlend, HoverBlend * 0.5f);
            if (blend > 0f)
            {
                Color sel = Theme.Selection;
                Theme.FillRound(g, Color.FromArgb((int)(sel.A * blend), sel), r, Px(Theme.RadiusSmall));
            }

            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(g, Glyph.ToString(), Theme.Icons, new Rectangle(Px(12), 0, Px(20), Height), Theme.Link, flags);
            bool hasSub = !string.IsNullOrEmpty(Subtitle);
            int textW = Width - Px(46) - (Toggle ? Px(44) : 0);
            if (textW < Px(24)) { } // the sidebar's rail: the icon alone
            else if (hasSub)
            {
                int top = (Height - Px(16) - Px(14)) / 2;
                TextRenderer.DrawText(g, Text, selectedValue ? Theme.Font(14, 600) : Theme.Font(14),
                    new Rectangle(Px(42), top, textW, Px(18)), Theme.Label, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, Subtitle, Theme.Caption,
                    new Rectangle(Px(42), top + Px(18), textW, Px(14)), Theme.Label2, TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            }
            else
                TextRenderer.DrawText(g, Text, selectedValue ? Theme.Font(14, 600) : Theme.Font(14),
                    new Rectangle(Px(42), 0, textW, Height), Theme.Label, flags | TextFormatFlags.EndEllipsis);

            if (Toggle)
            {
                var track = new RectangleF(Width - Px(44), (Height - Px(20)) / 2f, Px(34), Px(20));
                Color trackColor = Theme.Blend(Theme.Fill, Theme.PrimaryFill, toggleBlend);
                Theme.FillRound(g, trackColor, track, track.Height / 2);
                float d = track.Height - Px(4);
                float offX = track.Left + Px(2);
                float onX = track.Right - d - Px(2);
                float knobX = offX + (onX - offX) * toggleBlend;
                using (var knob = new SolidBrush(Color.White))
                    g.FillEllipse(knob, knobX, track.Top + Px(2), d, d);
            }
        }

        protected override void OnMouseEnter(EventArgs e) { AnimateHover(true); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { AnimateHover(false); base.OnMouseLeave(e); }
    }

    sealed class RefreshButton : PaintedControl
    {
        float angle;
        readonly Timer spin = new Timer { Interval = 16 };

        public RefreshButton()
        {
            Size = new Size(Px(32), Px(32));
            Cursor = Cursors.Hand;
            spin.Tick += delegate { angle = (angle + 8f) % 360f; Invalidate(); };
        }

        public bool Spinning { get { return spin.Enabled; } }
        public void StartSpin() { spin.Start(); }
        public void StopSpin() { spin.Stop(); angle = 0; Invalidate(); }

        protected override void Draw(Graphics g)
        {
            Color color = Theme.Blend(Theme.Label2, Theme.Link, HoverBlend);
            var state = g.Save();
            g.TranslateTransform(Width / 2f, Height / 2f);
            if (spin.Enabled) g.RotateTransform(angle);
            using (var brush = new SolidBrush(color))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("", Theme.Icons, brush, 0, 0, sf);
            g.Restore(state);
        }

        protected override void OnMouseEnter(EventArgs e) { AnimateHover(true); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { AnimateHover(false); base.OnMouseLeave(e); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) spin.Dispose();
            base.Dispose(disposing);
        }
    }

    // One row of a grouped inset list on the Installed page: a widget that was turned off (Try Again)
    // or one with a newer approved version (Update). The rest is on right-click.
    sealed class PluginRow : PaintedControl
    {
        readonly PluginInfo plugin;
        readonly bool update;
        readonly PillButton button;
        public bool First, Last;

        public PluginRow(PluginInfo plugin, bool update)
        {
            this.plugin = plugin;
            this.update = update;
            Height = Px(64);
            button = new PillButton(update ? "Update" : "Try Again", ButtonStyle.Tinted);
            button.Click += delegate { Act(); };
            Controls.Add(button);
        }

        // Updates are never installed on their own: Update goes through the same check and prompt.
        void Act()
        {
            if (update) Community.Install(plugin.Id, plugin.UpdateVersion);
            else Plugins.TryAgain(plugin);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (button == null) return; // setting the size in the constructor lays out before the button exists
            button.Location = new Point(Width - Px(16) - button.Width, (Height - button.Height) / 2);
        }

        public override Color BackColor { get { return Theme.Card; } set { } } // children clear to the row color

        protected override void Draw(Graphics g)
        {
            float rad = Px(Theme.RadiusField);
            var r = new RectangleF(0, First ? 0 : -rad, Width, Height + (First ? 0 : rad) + (Last ? 0 : rad));
            g.SetClip(new Rectangle(0, 0, Width, Height));
            Theme.FillRound(g, Theme.Card, r, rad);
            if (!Last)
                using (var pen = new Pen(Theme.Separator, 1f)) g.DrawLine(pen, Px(16), Height - 1, Width, Height - 1);
            int textW = Width - Px(32) - button.Width - Px(16);
            string name = Plugins.DisplayName(plugin);
            string title = update ? name + " " + plugin.UpdateVersion + " is available" : name + " is turned off";
            string detail = update ? "You have version " + plugin.Version + ". Updates are new code, so they’re never installed on their own."
                                   : plugin.Disabled ?? "";
            TextRenderer.DrawText(g, title, Theme.BodyEmphasized,
                new Rectangle(Px(16), Px(12), textW, Px(22)), Theme.Label, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, detail, Theme.Footnote,
                new Rectangle(Px(16), Px(36), textW, Px(18)), Theme.Label2, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Right) return;
            var menu = new PopupMenu();
            menu.Add(update ? "Update" : "Try Again", Act);
            menu.Add("Show Source", delegate { AlertDialog.ShowSource(Plugins.DisplayName(plugin), plugin.SourcePath); });
            menu.AddSeparator();
            menu.AddDestructive("Uninstall…", delegate { App.ConfirmUninstall(plugin); });
            menu.Show(Cursor.Position);
        }
    }

    // A community widget in Explore: its preview, name, author and category. Get installs it,
    // Update installs a newer version, and Uninstall removes it. Dragged onto the desktop, it asks
    // to install first (when it isn't already) and then lands where it was let go.
    sealed class ExploreCard : PaintedControl
    {
        Community.Listing listing;
        Bitmap preview; // may be null
        Bitmap fitted;  // preview at the size the card draws it
        readonly PillButton button;
        bool pressed, dragging;
        Point downAt;
        DragGhost ghost;

        public ExploreCard(Community.Listing listing, Bitmap preview)
        {
            this.listing = listing;
            this.preview = preview;
            Size = new Size(Px(176), Px(240));
            button = new PillButton("Get", ButtonStyle.Tinted);
            button.Click += delegate { Act(); };
            Controls.Add(button);
            RefreshState();
        }

        PluginInfo Installed { get { return Plugins.Get(listing.Id); } }

        public Community.Listing Listing { get { return listing; } }
        public bool HasPreview { get { return preview != null; } }

        // The same widget and version, listed again: new wording, same card. The
        // picture is taken only if this card had none; the card owns whichever it keeps.
        public void Relist(Community.Listing fresh, Bitmap picture)
        {
            listing = fresh;
            if (picture != null)
            {
                if (preview == null) preview = picture;
                else picture.Dispose();
            }
            RefreshState();
        }

        // What the search box narrows on: everything the card itself shows. An empty query matches.
        public bool Matches(string query)
        {
            if (string.IsNullOrEmpty(query)) return true;
            string category = WidgetRegistry.Categories.Where(c => c.Id == listing.Category)
                                            .Select(c => c.Name).FirstOrDefault() ?? "";
            return Has(listing.Name, query) || Has(listing.Author, query)
                || Has(listing.Description, query) || Has(category, query);
        }

        static bool Has(string haystack, string needle)
        {
            return haystack != null && haystack.IndexOf(needle, StringComparison.CurrentCultureIgnoreCase) >= 0;
        }

        public void RefreshState()
        {
            PluginInfo p = Installed;
            bool installed = p != null && p.Version >= listing.Version;
            button.Text = p == null ? "Get" : p.Version < listing.Version ? "Update" : "Uninstall";
            button.Style = installed ? ButtonStyle.Destructive : ButtonStyle.Tinted;
            PerformLayout();
            button.Invalidate();
            Invalidate();
        }

        void Act()
        {
            PluginInfo p = Installed;
            if (p != null && p.Version >= listing.Version) App.ConfirmUninstall(p);
            else Community.Install(listing.Id, listing.Version);
        }

        public override Color BackColor { get { return HoverBlend > 0f ? Theme.Blend(Theme.Card, Theme.CardHover, HoverBlend) : Theme.Card; } set { } }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (button == null) return; // setting the size in the constructor lays out before the button exists
            button.Location = new Point(Width - Px(12) - button.Width, Height - Px(12) - button.Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // Clear to the page, not to this card's own color.
            e.Graphics.Clear(Parent != null ? Parent.BackColor : Theme.WindowBg);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Draw(e.Graphics);
        }

        protected override void Draw(Graphics g)
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            int pad = Px(12), box = Px(176) - pad * 2;
            int imgTop = pad, imgH = box;
            Theme.FillRound(g, BackColor, new RectangleF(0, 0, Width - 1, Height - 1), Px(Theme.RadiusCard));
            var flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
            if (preview != null)
            {
                float scale = Math.Min(box / (float)preview.Width, imgH / (float)preview.Height);
                int pw = (int)(preview.Width * scale), ph = (int)(preview.Height * scale);
                Bitmap picture = Fitted(preview, ref fitted, pw, ph);
                if (picture != null) g.DrawImageUnscaled(picture, (Width - pw) / 2, imgTop + (imgH - ph) / 2);
            }
            else
                TextRenderer.DrawText(g, "No Preview", Theme.Footnote, new Rectangle(pad, imgTop, box, imgH), Theme.Label2, BackColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            int textTop = pad + box + Px(8), lineW = Width - pad * 2;
            TextRenderer.DrawText(g, listing.Name, Theme.BodyEmphasized, new Rectangle(pad, textTop, lineW, Px(20)), Theme.Label, BackColor, flags);
            string category = WidgetRegistry.Categories.Where(c => c.Id == listing.Category).Select(c => c.Name).FirstOrDefault() ?? "";
            TextRenderer.DrawText(g, listing.Author + (category.Length > 0 ? " · " + category : ""), Theme.Footnote,
                new Rectangle(pad, textTop + Px(21), lineW - button.Width - Px(8), Px(18)), Theme.Label2, BackColor, flags);
            // Installed: a checkmark and, when an update is out, the version you have.
            PluginInfo mine = Installed;
            if (mine != null)
            {
                int y = textTop + Px(40), w = lineW - button.Width - Px(8);
                TextRenderer.DrawText(g, "\uE73E", Theme.Icons, new Rectangle(pad, y, Px(14), Px(18)), Theme.Label2, BackColor,
                    TextFormatFlags.NoPadding | TextFormatFlags.VerticalCenter);
                TextRenderer.DrawText(g, mine.Version < listing.Version ? "Installed · v" + mine.Version : "Installed", Theme.Footnote,
                    new Rectangle(pad + Px(17), y, w - Px(17), Px(18)), Theme.Label2, BackColor, flags | TextFormatFlags.VerticalCenter);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            pressed = true;
            downAt = e.Location;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging)
            {
                if (ghost != null) ghost.CenterOn(Cursor.Position);
                return;
            }
            if (pressed && e.Button == MouseButtons.Left)
            {
                Size slop = SystemInformation.DragSize;
                if (Math.Abs(e.X - downAt.X) < slop.Width && Math.Abs(e.Y - downAt.Y) < slop.Height) return;
                dragging = true;
                // The gallery's picture stands in for the widget, which isn't on this PC yet.
                if (preview != null)
                {
                    ghost = new DragGhost(preview);
                    ghost.CenterOn(Cursor.Position);
                    ghost.Show();
                }
            }
        }

        // WinForms may release capture before or after MouseUp, so both paths finish the drag.
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) Drop();
        }

        void Drop()
        {
            pressed = false;
            if (!dragging) return;
            EndDrag();
            // Let go outside the library window = put it there.
            Point at = Cursor.Position;
            Form f = FindForm();
            if (f == null || f.Bounds.Contains(at)) return;
            PluginInfo p = Installed;
            // Already here: place the one you have, whatever version it is. Otherwise the install
            // dialog comes first, and the widget lands at this spot once you have agreed.
            if (p != null && p.Type != null) App.Current.AddWidget(p.Type, at);
            else Community.Install(listing.Id, listing.Version, at);
        }

        void EndDrag()
        {
            dragging = false;
            if (ghost != null) { ghost.Dispose(); ghost = null; }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            AnimateHover(true);
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (ClientRectangle.Contains(PointToClient(Cursor.Position))) return; // moved onto the button
            AnimateHover(false);
            base.OnMouseLeave(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left)
            {
                Drop();
                return;
            }
            if (e.Button != MouseButtons.Right) return;
            var menu = new PopupMenu();
            PluginInfo p = Installed;
            bool installed = p != null && p.Version >= listing.Version;
            if (!installed)
                menu.Add(p != null ? "Update" : "Get", Act);
            menu.Add("Open on the Website ↗", delegate
            {
                try { System.Diagnostics.Process.Start(Community.Website + "widget.html?id=" + listing.Id); }
                catch (Exception) { }
            });
            if (installed)
            {
                menu.AddSeparator();
                menu.AddDestructive("Uninstall…", Act);
            }
            menu.Show(Cursor.Position);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                EndDrag();
                if (preview != null) preview.Dispose();
                if (fitted != null) { fitted.Dispose(); fitted = null; }
            }
            base.Dispose(disposing);
        }
    }

    // One widget: its live preview, name and description. Drag or double-click to add; right-click
    // for the rest.
    sealed class WidgetCard : PaintedControl
    {
        readonly WidgetType type;
        readonly Bitmap preview;   // rendered at the real widget size, reused for the drag ghost
        Bitmap fitted;             // preview at the size the card draws it
        bool dragging;
        Point downAt;
        DragGhost ghost;

        public WidgetCard(WidgetType type, Bitmap preview)
        {
            this.type = type;
            this.preview = preview;
            // Wide widgets (medium, 364 x 170) get a card two columns wide, with the same gap as the grid.
            bool wide = preview.Width > preview.Height * 1.5f;
            Size = new Size(Px(wide ? 176 * 2 + 20 : 176), Px(240));
            Cursor = Cursors.Hand;
        }

        protected override void Draw(Graphics g)
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            int pad = Px(12);
            Color bg = HoverBlend > 0f ? Theme.Blend(Theme.Card, Theme.CardHover, HoverBlend) : Theme.Card;
            Theme.FillRound(g, bg, new RectangleF(0, 0, Width - 1, Height - 1), Px(Theme.RadiusCard));

            int boxW = Width - pad * 2, box = Px(176) - pad * 2;
            // Fill the box, like WidgetCard above: previews arrive at whatever pixel size the
            // author's DPI produced, and capping at 1x made the same widget a different size here.
            float scale = Math.Min(boxW / (float)preview.Width, box / (float)preview.Height);
            int pw = (int)(preview.Width * scale), ph = (int)(preview.Height * scale);
            Bitmap picture = Fitted(preview, ref fitted, pw, ph);
            if (picture != null) g.DrawImageUnscaled(picture, (Width - pw) / 2, pad + (box - ph) / 2);

            int textTop = pad + box + Px(8), lineW = Width - pad * 2;
            var flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(g, type.Name, Theme.BodyEmphasized, new Rectangle(pad, textTop, lineW, Px(20)), Theme.Label, bg, flags);
            TextRenderer.DrawText(g, type.Description, Theme.Footnote, new Rectangle(pad, textTop + Px(21), lineW, Px(18)), Theme.Label2, bg, flags);
            int count = App.Current.CountOf(type.Id);
            if (count > 0)
                TextRenderer.DrawText(g, count + " on desktop", Theme.Footnote, new Rectangle(pad, textTop + Px(39), lineW, Px(18)),
                    Theme.Label2, bg, flags);
        }

        protected override void OnMouseEnter(EventArgs e) { AnimateHover(true); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { AnimateHover(false); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) downAt = e.Location;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (e.Button != MouseButtons.Left) return;
            if (!dragging)
            {
                Size slop = SystemInformation.DragSize;
                if (Math.Abs(e.X - downAt.X) < slop.Width && Math.Abs(e.Y - downAt.Y) < slop.Height) return;
                dragging = true;
                ghost = new DragGhost(preview);
                ghost.CenterOn(Cursor.Position);
                ghost.Show();
                return;
            }
            ghost.CenterOn(Cursor.Position);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right) ShowMenu();
            else Drop();
        }

        void ShowMenu()
        {
            var menu = new PopupMenu();
            menu.Add("Add to Desktop", delegate { App.Current.AddWidget(type, null); });
            PluginInfo plugin = type.PluginId != null ? Plugins.Get(type.PluginId) : null;
            if (plugin != null)
            {
                menu.Add("Show Source", delegate { AlertDialog.ShowSource(Plugins.DisplayName(plugin), plugin.SourcePath); });
                menu.Add("Save Preview", delegate
                {
                    using (var dlg = new SaveFileDialog())
                    {
                        dlg.Title = "Save Preview";
                        dlg.Filter = "PNG image (*.png)|*.png";
                        dlg.FileName = (plugin.Name ?? plugin.Id) + ".png";
                        if (dlg.ShowDialog() != DialogResult.OK) return;
                        byte[] png = Community.PreviewPng(type);
                        if (png == null) return;
                        try { System.IO.File.WriteAllBytes(dlg.FileName, png); }
                        catch (Exception ex) { AlertDialog.Show("The preview couldn't be saved.", ex.Message); }
                    }
                });
                if (plugin.Author == "local") menu.Add("Publish to the Gallery ↗", App.PublishWidget);
                menu.AddSeparator();
                menu.AddDestructive("Uninstall…", delegate { App.ConfirmUninstall(plugin); });
            }
            menu.Show(Cursor.Position);
        }

        // WinForms may release capture before or after MouseUp, so both paths finish the drag.
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) Drop();
        }

        void Drop()
        {
            if (!dragging) return;
            EndDrag();
            // Dropped outside the library window = place it there.
            Point at = Cursor.Position;
            Form f = FindForm();
            if (f != null && !f.Bounds.Contains(at)) App.Current.AddWidget(type, at);
        }

        protected override void OnDoubleClick(EventArgs e)
        {
            base.OnDoubleClick(e);
            App.Current.AddWidget(type, null);
            Toast.Show("Widget Added", type.Name + " has been placed on your desktop.");
        }

        void EndDrag()
        {
            dragging = false;
            if (ghost != null) { ghost.Dispose(); ghost = null; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                EndDrag();
                preview.Dispose();
                if (fitted != null) { fitted.Dispose(); fitted = null; }
            }
            base.Dispose(disposing);
        }
    }

    // Semi-transparent, click-through, topmost copy of the widget that follows the cursor while dragging.
    sealed class DragGhost : Form
    {
        readonly LayeredSurface surface;

        public DragGhost(Bitmap image)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            surface = new LayeredSurface(image.Width, image.Height);
            surface.Graphics.CompositingMode = CompositingMode.SourceCopy;
            surface.Graphics.DrawImageUnscaled(image, 0, 0);
            Size = image.Size;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE |
                              Native.WS_EX_TRANSPARENT | Native.WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            surface.Present(Handle, 190);
        }

        public void CenterOn(Point p)
        {
            Location = new Point(p.X - Width / 2, p.Y - Height / 2);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) surface.Dispose();
            base.Dispose(disposing);
        }
    }
}
