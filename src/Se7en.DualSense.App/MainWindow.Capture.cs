using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Se7en.DualSense.App.Pages;
using Se7en.DualSense.App.Services;

namespace Se7en.DualSense.App;

/// <summary>
/// Option --demo --capture=dossier : photographie l'écran d'ouverture, chaque onglet (thèmes sombre et clair),
/// la recherche rapide, le lanceur et le clavier virtuel, en PNG, puis quitte. Rendu interne (RenderTargetBitmap) :
/// aucune capture ni pilotage de l'écran.
/// </summary>
public partial class MainWindow
{
    private async void RunCaptureTour(string dir)
    {
        Directory.CreateDirectory(dir);
        int n = 0;
        string Name(string label)
        {
            File.AppendAllText(Path.Combine(dir, "visite.log"), $"{DateTime.Now:HH:mm:ss} {label}\n");
            return Path.Combine(dir, $"{++n:00}-{label}.png");
        }

        try
        {
            if (Welcome.Visibility == Visibility.Visible)
            {
                await Task.Delay(1600);
                Save(this, Name("ouverture-intro"));
                await Task.Delay(3600);
                Save(this, Name("ouverture-accueil"));
                Welcome.Visibility = Visibility.Collapsed;
            }

            foreach (var theme in new[] { AppTheme.Dark, AppTheme.Light })
            {
                if (ThemeManager.Current != theme) ThemeManager.Apply(theme);
                string suffix = theme == AppTheme.Dark ? "" : "-clair";
                foreach (var tab in Tabs)
                {
                    if (theme == AppTheme.Light && tab.Key is not ("home" or "sticks" or "settings")) continue;
                    Navigate(tab.Key);
                    await Task.Delay(1100);
                    Save(this, Name(tab.Key + suffix));
                    if (theme == AppTheme.Dark && tab.Key is "home" or "settings" or "mapping")
                    {
                        // Bas de la page (pages longues)
                        PageScroll.ScrollToEnd();
                        await Task.Delay(500);
                        Save(this, Name(tab.Key + "-bas"));
                        PageScroll.ScrollToTop();
                    }
                }
            }
            ThemeManager.Apply(AppTheme.Dark);

            // Focus façon console : vraie navigation au clavier (Tab), pour que l'anneau de focus s'affiche
            Navigate("sticks");
            await Task.Delay(800);
            _navItems["sticks"].Focus();
            var source = PresentationSource.FromVisual(this)!;
            for (int i = 0; i < 2; i++)
            {
                var tab = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, System.Windows.Input.Key.Tab)
                { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent };
                System.Windows.Input.InputManager.Current.ProcessInput(tab);
                await Task.Delay(150);
            }
            // Fenêtre en arrière-plan pendant la capture : on force l'affichage de l'anneau (comme une fenêtre active)
            var nav = typeof(System.Windows.Input.KeyboardNavigation);
            const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
            nav.GetProperty("AlwaysShowFocusVisual", any)?.SetValue(null, true);
            var current = nav.GetProperty("Current", any)?.GetValue(null);
            nav.GetMethod("ShowFocusVisual", any, Type.EmptyTypes)?.Invoke(current, null);
            await Task.Delay(450);
            File.AppendAllText(Path.Combine(dir, "visite.log"), $"focus : {System.Windows.Input.Keyboard.FocusedElement}\n");
            Save(this, Name("focus-clavier"));

            CommandPalette.Show(this);
            await Task.Delay(900);
            Save(this, Name("recherche"));
            CloseModal();

            File.AppendAllText(Path.Combine(dir, "visite.log"), "lanceur : ouverture\n");
            // En démo, la manette simulée appuie parfois sur ○ (qui ferme le lanceur) : plusieurs essais, capture rapide
            for (int attempt = 0; attempt < 5 && LauncherWindow.Current == null; attempt++)
            {
                LauncherWindow.Toggle();
                await Task.Delay(700);
                if (LauncherWindow.Current != null) break;
            }
            File.AppendAllText(Path.Combine(dir, "visite.log"), $"lanceur : {(LauncherWindow.Current != null ? "ouvert" : "absent")}\n");
            if (LauncherWindow.Current is { } launcher)
            {
                Save(launcher, Name("lanceur"));
                LauncherWindow.Toggle();
            }

            KeyboardOverlay.Toggle();
            await Task.Delay(900);
            if (KeyboardOverlay.Current is { } keyboard)
            {
                Save(keyboard, Name("clavier"));
                KeyboardOverlay.Toggle();
            }
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(dir, "erreur.txt"), ex.ToString());
        }
        _quitting = true;
        Application.Current.Shutdown();
    }

    private static void Save(Visual visual, string path)
    {
        // Fenêtre : on rend sa racine (avec la couche des anneaux de focus)
        var element = (FrameworkElement)(visual is Window w ? VisualTreeHelper.GetChild(w, 0) : visual);
        double dpi = VisualTreeHelper.GetDpi(element).PixelsPerDip;
        int width = (int)Math.Ceiling(element.ActualWidth * dpi), height = (int)Math.Ceiling(element.ActualHeight * dpi);
        if (width <= 0 || height <= 0) return;
        var bitmap = new RenderTargetBitmap(width, height, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        // Fond opaque sous le rendu (les fenêtres transparentes, comme le clavier, restent lisibles)
        var bg = new DrawingVisual();
        using (var dc = bg.RenderOpen())
            dc.DrawRectangle((Brush)Application.Current.FindResource("Surface.Page"), null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        bitmap.Render(bg);
        bitmap.Render(element);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
