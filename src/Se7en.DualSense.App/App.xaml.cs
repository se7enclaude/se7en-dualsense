using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Se7en.DualSense.App.Services;
using Se7en.DualSense.Output;

namespace Se7en.DualSense.App;

public partial class App : Application
{
    public static ControllerService Controller { get; private set; } = null!;

    /// <summary>Vérification des mises à jour de ViGEmBus et HidHide (au plus toutes les 12 h).</summary>
    public static DriverUpdateChecker DriverUpdates { get; } = new(AppSettings.Directory);

    /// <summary>Fenêtre principale (navigation, notifications, fenêtres modales).</summary>
    public static Pages.IShell? Shell { get; set; }

    /// <summary>Option --page=nom : onglet ouvert au démarrage (home, games, sticks, triggers, mapping, gyro, feedback, diagnostic, settings).</summary>
    public static string? StartPage { get; private set; }

    /// <summary>Option --capture=dossier (avec --demo) : photographie chaque écran en PNG puis quitte (vérification de l'interface).</summary>
    public static string? CaptureDir { get; private set; }

    /// <summary>Option --skip-intro : ouvre directement le tableau de bord.</summary>
    public static bool SkipIntro { get; private set; }

    /// <summary>Suspend la navigation à la manette (enregistrement d'une macro, capture d'une touche).</summary>
    public static bool SuspendControllerNavigation { get; set; }

    /// <summary>Vrai si l'utilisateur a refusé l'élévation : le masquage HidHide est alors indisponible.</summary>
    public static bool ElevationDeclined { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;

        // Avant une désinstallation (Seventh OS, désinstalleur) : manette démasquée, démarrage avec Windows retiré,
        // sans fenêtre. Code de sortie 0 si tout est propre.
        if (args.Contains("--uninstall-cleanup"))
        {
            Shutdown(UninstallCleanup(args));
            return;
        }

        // Secours : démasquer la manette puis quitter (si elle était restée invisible)
        if (args.Contains("--unhide-all"))
        {
            new HidHideService(AppSettings.Directory).UnhideAll();
            MessageBox.Show("La DualSense est de nouveau visible pour Windows et les jeux.", "se7en DualSense");
            Shutdown();
            return;
        }

        ControllerService.IsDemo = args.Contains("--demo") || args.Contains("--demo-all");
        ControllerService.DemoAllButtons = args.Contains("--demo-all");
        SkipIntro = args.Contains("--skip-intro");
        StartPage = args.FirstOrDefault(a => a.StartsWith("--page="))?.Substring(7);
        CaptureDir = ControllerService.IsDemo ? args.FirstOrDefault(a => a.StartsWith("--capture="))?.Substring(10).Trim('"') : null;

        // HidHide exige les droits administrateur : relance élevée une seule fois au démarrage
        if (!ControllerService.IsDemo && !OutputManager.IsElevated && !args.Contains("--no-elevate")
            && new HidHideService(AppSettings.Directory).IsInstalled)
        {
            if (TryRelaunchElevated(args))
            {
                Shutdown();
                return;
            }
            ElevationDeclined = true;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
        {
            // Exception hors du fil de l'interface : notée dans error.log avant le démasquage de secours
            if (ev.ExceptionObject is Exception ex) LogError(ex);
            Controller?.Output.EmergencyRestore();
        };
        TaskScheduler.UnobservedTaskException += (_, ev) =>
        {
            LogError(ev.Exception);
            ev.SetObserved();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Controller?.Output.EmergencyRestore();
        SessionEnding += (_, _) => Controller?.Output.EmergencyRestore();

        if (AppSettings.Current.Theme != AppTheme.Dark)
            ThemeManager.Apply(AppSettings.Current.Theme);
        else
            ThemeManager.ApplyAccent();
        UpdateService.CleanupPreviousVersion();
        SoundService.Install();

        Controller = new ControllerService();
        Controller.Start();

        MainWindow = new MainWindow();
        // --minimized (démarrage avec Windows) : l'application reste dans la zone de notification
        if (!args.Contains("--minimized"))
            MainWindow.Show();
    }

    private static int UninstallCleanup(string[] args)
    {
        var hidHide = new HidHideService(AppSettings.Directory);
        // HidHide exige les droits administrateur : une seule invite, et on attend la fin du nettoyage
        if (hidHide.IsInstalled && !OutputManager.IsElevated && !args.Contains("--no-elevate") && Environment.ProcessPath is { } exe)
        {
            try
            {
                using var elevated = Process.Start(new ProcessStartInfo(exe, "--uninstall-cleanup --no-elevate") { UseShellExecute = true, Verb = "runas" });
                elevated?.WaitForExit(60000);
                return elevated is { HasExited: true } ? elevated.ExitCode : 1;
            }
            catch (Win32Exception)
            {
                // Élévation refusée : on fait ce qui est possible sans droits
            }
        }
        bool ok = true;
        try { hidHide.UnhideAll(); } catch { ok = false; }
        StartupService.Enable(false, out _);
        return ok ? 0 : 1;
    }

    private static bool TryRelaunchElevated(string[] args)
    {
        string? exe = Environment.ProcessPath;
        if (exe == null) return false;
        try
        {
            // --no-elevate évite toute boucle de relance
            string arguments = string.Join(" ", args.Append("--no-elevate").Select(a => "\"" + a.Replace("\"", "") + "\""));
            Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = true, Verb = "runas" });
            return true;
        }
        catch (Win32Exception)
        {
            // L'utilisateur a refusé l'invite de contrôle de compte
            return false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Controller?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Journal des erreurs imprévues (error.log dans le dossier de données de l'application).</summary>
    public static void LogError(Exception ex)
    {
        try
        {
            System.IO.Directory.CreateDirectory(AppSettings.Directory);
            System.IO.File.AppendAllText(System.IO.Path.Combine(AppSettings.Directory, "error.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { /* non bloquant */ }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogError(e.Exception);
        MessageBox.Show(
            "Une erreur inattendue s'est produite :\n\n" + e.Exception.Message,
            "se7en DualSense", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
