using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Se7en.DualSense.App.Controls;
using Se7en.DualSense.App.Pages;
using Se7en.DualSense.App.Services;
using Se7en.DualSense.Hid;
using Se7en.DualSense.Output;

namespace Se7en.DualSense.App;

public partial class MainWindow : Window, IShell
{
    /// <summary>Onglets, groupés en sections dans la barre latérale.</summary>
    private static readonly (string Section, string Key, string Label, string Icon)[] Tabs =
    {
        ("JOUER", "home", "Accueil", "Icon.House"),
        ("JOUER", "games", "Jeux & profils", "Icon.LibraryBig"),
        ("RÉGLER", "sticks", "Sticks", "Icon.Crosshair"),
        ("RÉGLER", "triggers", "Gâchettes", "Icon.Gauge"),
        ("RÉGLER", "mapping", "Mappage", "Icon.SlidersHorizontal"),
        ("RÉGLER", "gyro", "Gyroscope", "Icon.Move"),
        ("RÉGLER", "feedback", "Vibrations & lumière", "Icon.Vibrate"),
        ("SYSTÈME", "diagnostic", "Diagnostic", "Icon.Activity"),
        ("SYSTÈME", "settings", "Réglages", "Icon.Settings"),
    };

    private readonly Dictionary<string, FrameworkElement> _pages = new();
    private readonly Dictionary<string, RadioButton> _navItems = new();
    private readonly HomePage _home = new();
    private readonly SettingsPage _settings;
    private Ellipse? _driftDot;
    private string _current = "home";
    private string _previous = "home";
    private readonly TrayService? _tray;
    private OverlayWindow? _overlay;
    private bool _quitting;
    private DualSenseButtons _lastNavButtons;
    private int _statusTick;

    public MainWindow()
    {
        InitializeComponent();
        App.Shell = this;

        _pages["home"] = _home;
        _pages["games"] = new GamesPage(this);
        _pages["sticks"] = new SticksPage(this);
        _pages["triggers"] = new TriggersPage();
        _pages["mapping"] = new MappingPage(this);
        _pages["gyro"] = new GyroPage();
        _pages["feedback"] = new FeedbackPage(this);
        _pages["diagnostic"] = new DiagnosticPage();
        _settings = new SettingsPage(this);
        _settings.InterfaceSettingsChanged += UpdateOverlay;
        _pages["settings"] = _settings;

        BuildNav();
        BuildHints();
        PageHost.Content = _home;
        _home.NavigateRequested += Navigate;

        // Écran d'ouverture : à la sortie, ouvrir la page demandée puis l'assistant de premier lancement
        Welcome.Entered += target =>
        {
            Navigate(target switch { "calibration" => "sticks", "mapping" => "mapping", "games" => "games", _ => "home" });
            ShowOnboardingIfNeeded();
        };
        if (App.SkipIntro || !AppSettings.Current.ShowIntro)
        {
            Welcome.Visibility = Visibility.Collapsed;
            Loaded += (_, _) => ShowOnboardingIfNeeded();
        }
        UpdateThemeIcon();
        Loaded += (_, _) => Dispatcher.BeginInvoke(() => MovePill(false), System.Windows.Threading.DispatcherPriority.Loaded);

        var c = App.Controller;
        c.DeviceChanged += OnDeviceChanged;
        // Suivi à 10 Hz permanent ; rendu image par image seulement fenêtre visible (voir UpdateFrameSubscription)
        c.Tick += OnTick;
        c.OutputStatusChanged += _home.OnOutputStatus;
        c.Log += _home.ShowLog;
        c.ActiveProfileChanged += OnProfileChanged;
        c.ProfileUpdated += OnProfileChanged;
        c.Notify += (title, message, kind) =>
        {
            if (AppSettings.Current.NotifyOnConnect || kind == NotifyKind.Warning) Toast(title, message, kind);
            // Carillons de connexion / déconnexion
            if (title.Contains("connectée") && !title.Contains("déconnectée")) SoundService.Play(UiSound.Connect);
            else if (title.Contains("déconnectée")) SoundService.Play(UiSound.Disconnect);
        };
        c.LauncherRequested += LauncherWindow.Toggle;
        c.KeyboardRequested += KeyboardOverlay.Toggle;
        c.ControllersChanged += RefreshSlotChips;
        c.ShowAppRequested += ShowFromTray;
        c.OverlayToggleRequested += () =>
        {
            AppSettings.Current.ShowOverlay = !AppSettings.Current.ShowOverlay;
            AppSettings.Save();
            UpdateOverlay();
        };
        c.BatteryLow += (slot, level) =>
        {
            // Bulle Windows : visible même en jeu ou fenêtre fermée
            if (!IsActive) _tray?.ShowBalloon($"Batterie faible · {level} %", (c.Slots.Count > 1 ? slot.Label : "DualSense") + " : pensez à la recharger.", true);
        };
        RefreshSlotChips();
        OnDeviceChanged(c.Device);
        OnProfileChanged(c.ActiveProfile);

        if (App.CaptureDir is { } captureDir)
            Loaded += (_, _) => RunCaptureTour(captureDir);

        PreviewKeyDown += OnShortcut;
        SizeChanged += (_, _) => UpdateCompactLayout();
        StateChanged += (_, _) => Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
        StateChanged += (_, _) => UpdateFrameSubscription();
        IsVisibleChanged += (_, _) => UpdateFrameSubscription();

        if (!ControllerService.IsDemo)
            _tray = new TrayService(ShowFromTray, Quit);
        if (App.StartPage == "search")
            Dispatcher.BeginInvoke(() => CommandPalette.Show(this), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        else if (App.StartPage is "launcher" or "keyboard")
            Dispatcher.BeginInvoke(App.StartPage == "launcher" ? LauncherWindow.Toggle : KeyboardOverlay.Toggle, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        else if (App.StartPage != null)
            Dispatcher.BeginInvoke(() => Navigate(App.StartPage), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        UpdateOverlay();
        if (!ControllerService.IsDemo)
            Loaded += async (_, _) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(8));
                var update = await UpdateService.CheckInBackgroundAsync();
                if (update != null && ModalHost.Visibility != Visibility.Visible)
                    UpdateDialog.Show(this, update);
                // Pilotes : vérification en arrière-plan au plus toutes les 12 h (le minuteur ne fait que tester l'échéance)
                await CheckDriverUpdatesAsync();
                var driverTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(1) };
                driverTimer.Tick += async (_, _) => await CheckDriverUpdatesAsync();
                driverTimer.Start();
            };
    }

    private async Task CheckDriverUpdatesAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await App.DriverUpdates.CheckAsync(force: false, cts.Token); }
        catch { /* hors ligne : le dernier résultat est gardé */ }
        NotifyDriverUpdates();
    }

    /// <summary>Signale une nouvelle version de pilote, une seule fois par version.</summary>
    public void NotifyDriverUpdates()
    {
        var news = App.DriverUpdates.TakeNewNotifications(DriverStatus.Detect());
        if (news.Count == 0) return;
        string list = string.Join(" · ", news.Select(n => $"{n.Kind.DisplayName()} {DriverVersion.Display(n.InstalledVersion)} → {DriverVersion.Display(n.Latest?.Tag)}"));
        Toast(news.Count > 1 ? "Mises à jour des pilotes disponibles" : "Mise à jour de pilote disponible", list + ". Mets à jour depuis Réglages › Pilotes.");
        if (!IsVisible || WindowState == WindowState.Minimized)
            _tray?.ShowBalloon("Mise à jour de pilote disponible", list, false);
    }

    /// <summary>Plusieurs manettes : une pastille par manette pour choisir celle affichée.</summary>
    private void RefreshSlotChips()
    {
        var slots = App.Controller.Slots;
        SlotChips.Children.Clear();
        SlotChips.Visibility = slots.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (slots.Count < 2) return;
        foreach (var slot in slots)
        {
            var s = slot;
            var chip = new RadioButton
            {
                Content = (s.Index + 1).ToString(), GroupName = "Slots", IsChecked = s == App.Controller.Selected,
                ToolTip = s.Label + (s.Device != null ? " · " + s.Device.ConnectionLabel : " · déconnectée"), Margin = new Thickness(0, 0, 4, 4),
            };
            chip.SetResourceReference(StyleProperty, "Segment");
            chip.Checked += (_, _) => App.Controller.SelectSlot(s);
            SlotChips.Children.Add(chip);
        }
    }

    // ───────────── Navigation ─────────────

    private void BuildNav()
    {
        string? section = null;
        foreach (var (sec, key, label, icon) in Tabs)
        {
            if (sec != section)
            {
                section = sec;
                var header = Ui.Text(sec, "Text.Overline", new Thickness(14, Nav.Children.Count == 0 ? 0 : 14, 0, 6));
                header.Tag = "section";
                Nav.Children.Add(header);
            }
            var item = new RadioButton { GroupName = "Nav", Content = label, Tag = FindResource(icon), Margin = new Thickness(0, 0, 0, 2), ToolTip = label };
            item.SetResourceReference(StyleProperty, "NavItem");
            string k = key;
            item.Checked += (_, _) => ShowPage(k);
            _navItems[key] = item;

            if (key == "sticks")
            {
                // Pastille rouge quand un drift est détecté
                var grid = new Grid();
                grid.Children.Add(item);
                _driftDot = new Ellipse { Width = 7, Height = 7, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0), Visibility = Visibility.Collapsed, IsHitTestVisible = false };
                _driftDot.SetResourceReference(Shape.FillProperty, "Danger");
                grid.Children.Add(_driftDot);
                Nav.Children.Add(grid);
            }
            else
            {
                Nav.Children.Add(item);
            }
        }
        _navItems["home"].IsChecked = true;
    }

    /// <summary>Barre du bas : les touches de la manette et du clavier, comme sur la console Seventh OS.</summary>
    private void BuildHints()
    {
        HintKeys.Children.Add(Ui.Hint("Valider", true, "✕"));
        HintKeys.Children.Add(Ui.Hint("Retour", false, "○"));
        HintKeys.Children.Add(Ui.Hint("Onglets", false, "L1", "R1"));
        HintRight.Children.Add(Ui.Hint("Recherche", false, "CTRL", "K"));
        HintRight.Children.Add(Ui.Hint("Onglet", false, "CTRL", "1…9").With(h => h.Margin = new Thickness(0)));
    }

    public void Navigate(string page)
    {
        if (_navItems.TryGetValue(page, out var item))
            item.IsChecked = true;
    }

    private void ShowPage(string key)
    {
        if (!_pages.TryGetValue(key, out var page) || PageHost == null) return;
        if (ReferenceEquals(PageHost.Content, page)) return;
        _current = key;
        PageHost.Content = page;
        PageScroll.ScrollToTop();

        // Transition façon console : glissé latéral + fondu (sens de l'onglet), puis les blocs arrivent en cascade
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        int from = Array.FindIndex(Tabs, t => t.Key == _previous), to = Array.FindIndex(Tabs, t => t.Key == key);
        double dx = from < 0 || to == from ? 0 : to > from ? 28 : -28;
        _previous = key;
        PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
        PageShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, 0, TimeSpan.FromMilliseconds(320)) { EasingFunction = ease });
        PageShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dx == 0 ? 8 : 0, 0, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
        if ((page as UserControl)?.Content is Panel blocks)
        {
            int i = 0;
            foreach (UIElement block in blocks.Children)
            {
                if (block.Visibility != Visibility.Visible) continue;
                if (i > 7) break;
                var delay = TimeSpan.FromMilliseconds(35 * i++);
                var shift = block.RenderTransform as TranslateTransform ?? new TranslateTransform();
                block.RenderTransform = shift;
                block.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { BeginTime = delay, EasingFunction = ease, FillBehavior = FillBehavior.Stop });
                block.Opacity = 1;
                shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(320)) { BeginTime = delay, EasingFunction = ease });
            }
        }

        MovePill(true);
    }

    /// <summary>Fait glisser la pilule de fond sous l'onglet choisi.</summary>
    private void MovePill(bool animate)
    {
        if (!_navItems.TryGetValue(_current, out var item) || !item.IsLoaded) return;
        var top = item.TranslatePoint(new Point(0, 0), NavGrid).Y;
        NavPill.Height = item.ActualHeight;
        if (NavPill.Opacity < 1 || !animate)
        {
            NavPillShift.BeginAnimation(TranslateTransform.YProperty, null);
            NavPillShift.Y = top;
            NavPill.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(200)));
            return;
        }
        NavPillShift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(top, TimeSpan.FromMilliseconds(320)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 } });
    }

    private void OnRailClick(object sender, RoutedEventArgs e) => Navigate((string)((FrameworkElement)sender).Tag);

    private void OnProfileLinkClick(object sender, RoutedEventArgs e) => Navigate("games");

    private void OnSearchClick(object sender, RoutedEventArgs e) => CommandPalette.Show(this);

    /// <summary>Ctrl + 1…9 : onglets ; Échap : fermer la fenêtre modale.</summary>
    private void OnShortcut(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ModalHost.Visibility == Visibility.Visible)
        {
            CloseModal();
            e.Handled = true;
            return;
        }
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        if (e.Key == Key.K)
        {
            if (ModalHost.Visibility != Visibility.Visible) CommandPalette.Show(this);
            e.Handled = true;
            return;
        }
        int index = e.Key >= Key.D1 && e.Key <= Key.D9 ? e.Key - Key.D1 : e.Key >= Key.NumPad1 && e.Key <= Key.NumPad9 ? e.Key - Key.NumPad1 : -1;
        if (index >= 0 && index < Tabs.Length)
        {
            Navigate(Tabs[index].Key);
            e.Handled = true;
        }
    }

    // ───────────── Mise en page adaptative ─────────────

    private void UpdateCompactLayout()
    {
        bool compact = ActualWidth < 1180;
        SidebarColumn.Width = new GridLength(compact ? 84 : 248);
        // Le rail vertical de droite est retiré : les onglets de la barre latérale suffisent
        Brand.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        DeviceCard.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SearchButton.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        Sidebar.Margin = new Thickness(compact ? 12 : 16, 24, compact ? 12 : 16, 16);
        PageHost.Margin = new Thickness(compact ? 24 : 40, 8, compact ? 24 : 40, 40);
        HintRight.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        foreach (var child in Nav.Children)
        {
            if (child is TextBlock { Tag: "section" } header)
                header.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        }
        foreach (var (key, item) in _navItems)
            item.Content = compact ? null : Tabs.First(t => t.Key == key).Label;
        Dispatcher.BeginInvoke(() => MovePill(false), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    // ───────────── IShell ─────────────

    public void ShowModal(UIElement content)
    {
        ModalCard.Child = content;
        ModalHost.Visibility = Visibility.Visible;
        // « pop » de Seventh OS : translateY(14) scale(.98) → posé, 300 ms
        var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
        ModalHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        ModalScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.98, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
        ModalScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.98, 1, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
        ModalShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
    }

    public void CloseModal()
    {
        ModalHost.Visibility = Visibility.Collapsed;
        ModalCard.Child = null;
    }

    private void OnVeilMouseDown(object sender, MouseButtonEventArgs e) { /* volontairement modal : fermeture par les boutons */ }

    public void Toast(string title, string message, NotifyKind kind = NotifyKind.Info)
    {
        Toasts.Show(title, message, kind);
        if (!title.Contains("connectée"))
            SoundService.Play(kind switch { NotifyKind.Success => UiSound.Success, NotifyKind.Warning => UiSound.Warning, _ => UiSound.Notify });
    }

    public void SetDriftAlert(bool drift)
    {
        if (_driftDot != null) _driftDot.Visibility = drift ? Visibility.Visible : Visibility.Collapsed;
        _home.SetDriftAlert(drift);
    }

    // ───────────── Assistant de premier lancement ─────────────

    private void ShowOnboardingIfNeeded()
    {
        if (AppSettings.Current.OnboardingDone || ControllerService.IsDemo) return;
        new OnboardingWizard(this).Start();
    }

    // ───────────── Image par image (fenêtre visible) et suivi à 10 Hz ─────────────

    private bool _frameSubscribed;

    /// <summary>Le rendu image par image ne tourne que fenêtre visible et non réduite.</summary>
    private void UpdateFrameSubscription()
    {
        bool wanted = IsVisible && WindowState != WindowState.Minimized;
        if (wanted == _frameSubscribed) return;
        _frameSubscribed = wanted;
        if (wanted) App.Controller.Frame += OnFrame;
        else App.Controller.Frame -= OnFrame;
    }

    private void OnFrame(FrameData frame)
    {
        if (PageHost.Content is ILivePage live)
            live.Update(frame);

        // Navigation à la manette (jamais en mode démo : les appuis simulés changeraient d'onglet)
        if (frame.IsConnected && IsActive && AppSettings.Current.ControllerNavigation && !ControllerService.IsDemo && !App.SuspendControllerNavigation)
            HandleControllerNavigation(frame.State.Buttons);
        else
            _lastNavButtons = frame.State.Buttons; // un bouton maintenu au retour au premier plan n'est pas un nouvel appui
    }

    private void OnTick(FrameData frame)
    {
        // Le détecteur de drift tourne même fenêtre cachée ou hors de la page Sticks
        ((SticksPage)_pages["sticks"]).Track(frame);

        if (frame.IsConnected && frame.State.IsFullReport)
            DeviceBattery.SetLevel(frame.State.BatteryPercent, frame.State.Charging == ChargingState.Charging);

        // Toutes les 0,5 s (comme 30 images à 60 i/s auparavant)
        if (++_statusTick % 5 == 0)
        {
            RefreshStatusText(frame);
            // Accent « barre lumineuse » : l'interface suit la couleur envoyée à la manette
            if (frame.IsConnected && ThemeManager.AccentKey == "lightbar")
                ThemeManager.SetLiveColor(Color.FromRgb(frame.Output.LightbarRed, frame.Output.LightbarGreen, frame.Output.LightbarBlue));
        }
    }

    /// <summary>Croix : déplacer le focus · ✕ : valider · ○ : retour · L1/R1 : onglet précédent/suivant.</summary>
    private void HandleControllerNavigation(DualSenseButtons buttons)
    {
        var pressed = buttons & ~_lastNavButtons;
        _lastNavButtons = buttons;
        if (pressed == DualSenseButtons.None || Welcome.Visibility == Visibility.Visible) return;

        var focused = Keyboard.FocusedElement as UIElement;
        void Move(FocusNavigationDirection dir)
        {
            if (focused == null || !IsAncestorOf(focused))
            {
                _navItems[_current].Focus();
                return;
            }
            if (focused is Slider s && dir is FocusNavigationDirection.Left or FocusNavigationDirection.Right)
            {
                s.Value = Math.Clamp(s.Value + (dir == FocusNavigationDirection.Right ? s.SmallChange : -s.SmallChange), s.Minimum, s.Maximum);
                return;
            }
            focused.MoveFocus(new TraversalRequest(dir));
        }

        if ((pressed & (DualSenseButtons.DpadUp | DualSenseButtons.DpadDown | DualSenseButtons.DpadLeft | DualSenseButtons.DpadRight)) != 0) SoundService.Tick();
        if ((pressed & DualSenseButtons.DpadUp) != 0) Move(FocusNavigationDirection.Up);
        if ((pressed & DualSenseButtons.DpadDown) != 0) Move(FocusNavigationDirection.Down);
        if ((pressed & DualSenseButtons.DpadLeft) != 0) Move(FocusNavigationDirection.Left);
        if ((pressed & DualSenseButtons.DpadRight) != 0) Move(FocusNavigationDirection.Right);

        if ((pressed & DualSenseButtons.Cross) != 0 && focused != null)
        {
            switch (focused)
            {
                case RadioButton rb: rb.IsChecked = true; break;
                case ToggleButton tb: tb.IsChecked = !tb.IsChecked; break;
                case ComboBox cb: cb.IsDropDownOpen = !cb.IsDropDownOpen; break;
                case Button b when UIElementAutomationPeer.CreatePeerForElement(b)?.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke:
                    invoke.Invoke();
                    break;
            }
        }
        if ((pressed & DualSenseButtons.Circle) != 0)
        {
            if (ModalHost.Visibility == Visibility.Visible) CloseModal();
            else Navigate("home");
        }
        int index = Array.FindIndex(Tabs, t => t.Key == _current);
        if ((pressed & DualSenseButtons.L1) != 0) Navigate(Tabs[(index + Tabs.Length - 1) % Tabs.Length].Key);
        if ((pressed & DualSenseButtons.R1) != 0) Navigate(Tabs[(index + 1) % Tabs.Length].Key);
    }

    // ───────────── Manette, profil, overlay, icône ─────────────

    private void OnDeviceChanged(DualSenseDeviceInfo? device)
    {
        bool connected = device != null;
        DeviceName.Text = connected ? device!.DisplayName : "Aucune manette";
        DeviceHint.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        DeviceBattery.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        DeviceLinkIcon.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        if (connected)
            DeviceLinkIcon.Data = (Geometry)FindResource(device!.Connection == ConnectionType.Usb ? "Icon.Usb" : "Icon.Bluetooth");
        DeviceIcon.SetResourceReference(Control.ForegroundProperty, connected ? "Highlight" : "Text.Tertiary");
        _home.OnDeviceChanged(device);
    }

    private void OnProfileChanged(Profile profile)
    {
        string game = App.Controller.ActiveGame != null ? " · en jeu" : "";
        ProfileLink.Content = $"{profile.Name} · {profile.Mode.Label()}{game}";
        _home.OnProfileChanged(profile);
    }

    private void RefreshStatusText(FrameData frame)
    {
        var p = App.Controller.ActiveProfile;
        string battery = frame.IsConnected && frame.State.IsFullReport ? $"{frame.State.BatteryPercent} %" : "—";
        string text = frame.IsConnected ? $"DualSense {battery} · {p.Name} · {p.Mode.Label()}" : "Aucune manette";
        if (App.Controller.Slots.Count > 1)
            text = string.Join("  ", App.Controller.Slots.Select(s => $"{s.Index + 1}: " + (s.Device != null && s.Connection.Latest.IsFullReport ? s.Connection.Latest.BatteryPercent + " %" : "—"))) + $" · {p.Name}";
        _tray?.SetTooltip("se7en · " + text);
        _overlay?.SetText(text);
    }

    private void UpdateOverlay()
    {
        if (AppSettings.Current.ShowOverlay && _overlay == null)
        {
            _overlay = new OverlayWindow();
            _overlay.SetText("se7en DualSense");
            _overlay.Show();
        }
        else if (!AppSettings.Current.ShowOverlay && _overlay != null)
        {
            _overlay.Close();
            _overlay = null;
        }
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void Quit()
    {
        _quitting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_quitting && AppSettings.Current.CloseToTray && _tray != null)
        {
            e.Cancel = true;
            Hide();
            _tray.SetTooltip("se7en DualSense · en arrière-plan");
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _tray?.Dispose();
        _overlay?.Close();
        base.OnClosed(e);
        Application.Current.Shutdown();
    }

    private void OnToggleTheme(object sender, RoutedEventArgs e)
    {
        ThemeManager.Toggle();
        UpdateThemeIcon();
    }

    private void UpdateThemeIcon() =>
        ThemeIcon.Data = (Geometry)FindResource(ThemeManager.Current == AppTheme.Light ? "Icon.Moon" : "Icon.Sun");

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
