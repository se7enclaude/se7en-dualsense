using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Se7en.DualSense.App.Controls;
using Se7en.DualSense.App.Services;
using Se7en.DualSense.Hid;
using Se7en.DualSense.Output;

namespace Se7en.DualSense.App.Pages;

/// <summary>
/// Clavier virtuel (AZERTY) piloté à la manette, par-dessus toutes les fenêtres sans prendre le focus :
/// les caractères arrivent dans l'application active. Croix / stick : choisir · ✕ : taper · □ : effacer ·
/// △ : espace · Options : Entrée · L1 : majuscules · ○ ou L3 : fermer.
/// </summary>
public sealed class KeyboardOverlay : Window
{
    private static KeyboardOverlay? _open;

    private static readonly string[][] Rows =
    {
        new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "0" },
        new[] { "a", "z", "e", "r", "t", "y", "u", "i", "o", "p" },
        new[] { "q", "s", "d", "f", "g", "h", "j", "k", "l", "m" },
        new[] { "w", "x", "c", "v", "b", "n", ",", ".", "'", "@" },
        new[] { "MAJ", "ESPACE", "⌫", "ENTRÉE", "FERMER" },
    };

    private readonly List<List<Border>> _keys = new();
    private readonly PadNavigator _nav = new();
    private int _row = 1, _col;
    private bool _shift;

    internal static Window? Current => _open;

    public static void Toggle()
    {
        if (_open != null) { _open.Close(); return; }
        _open = new KeyboardOverlay();
        _open.Show();
    }

    private KeyboardOverlay()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Resources.MergedDictionaries.Add(ThemeManager.ConsoleResources());
        SetResourceReference(FontFamilyProperty, "Font.Sans");

        var panel = new StackPanel();
        foreach (var row in Rows)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            var keys = new List<Border>();
            foreach (var k in row)
            {
                double width = k switch { "ESPACE" => 250, "ENTRÉE" => 110, "MAJ" or "FERMER" => 96, "⌫" => 70, _ => 54 };
                // Touche en relief (.key de la console) : face graphite posée sur son ombre
                var key = new Border
                {
                    Width = width, Height = 54, Margin = new Thickness(4), CornerRadius = new CornerRadius(12),
                    BorderThickness = new Thickness(0, 0, 0, 3), RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform(1, 1),
                    Child = new TextBlock { Text = k, FontSize = k.Length > 1 ? 13 : 20, FontWeight = k.Length > 1 ? FontWeights.ExtraBold : FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                    Tag = k,
                };
                key.SetResourceReference(Border.BorderBrushProperty, "Shell.Edge");
                keys.Add(key);
                line.Children.Add(key);
            }
            _keys.Add(keys);
            panel.Children.Add(line);
        }
        var hint = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 0) };
        hint.Children.Add(Ui.Hint("Taper", true, "✕"));
        hint.Children.Add(Ui.Hint("Effacer", false, "□"));
        hint.Children.Add(Ui.Hint("Espace", false, "△"));
        hint.Children.Add(Ui.Hint("Entrée", false, "OPTIONS"));
        hint.Children.Add(Ui.Hint("Majuscules", false, "L1"));
        hint.Children.Add(Ui.Hint("Fermer", false, "○").With(h => h.Margin = new Thickness(0)));
        panel.Children.Add(hint);
        // Fiche de la console : coque graphite, trait lumineux de l'accent en haut
        var sheet = new Grid();
        var shell = new Border
        {
            CornerRadius = new CornerRadius(24), Padding = new Thickness(18, 20, 18, 16), Child = panel, BorderThickness = new Thickness(1), Opacity = 0.97,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 40, ShadowDepth = 10, Opacity = 0.5 },
        };
        shell.SetResourceReference(Border.BackgroundProperty, "Shell.Modal");
        shell.SetResourceReference(Border.BorderBrushProperty, "Border.Default");
        var glowLine = new Border { Height = 2, CornerRadius = new CornerRadius(1), Margin = new Thickness(30, 0, 30, 0), VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
        glowLine.SetResourceReference(Border.BackgroundProperty, "Accent");
        glowLine.SetResourceReference(EffectProperty, "Shadow.Glow");
        sheet.Children.Add(shell);
        sheet.Children.Add(glowLine);
        Content = sheet;

        SourceInitialized += (_, _) =>
        {
            // Ne jamais prendre le focus : les touches vont à l'application en cours
            var hwnd = new WindowInteropHelper(this).Handle;
            int style = GetWindowLong(hwnd, -20);
            SetWindowLong(hwnd, -20, style | 0x08000000 | 0x80);
        };
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Left = area.Left + (area.Width - ActualWidth) / 2;
            Top = area.Bottom - ActualHeight - 30;
            Highlight();
        };
        App.Controller.Frame += OnFrame;
        App.Controller.SetActionsSuppressed(true);
        App.SuspendControllerNavigation = true;
        Closed += (_, _) =>
        {
            App.Controller.Frame -= OnFrame;
            App.Controller.SetActionsSuppressed(false);
            App.SuspendControllerNavigation = false;
            _open = null;
        };
        SoundService.Play(UiSound.ToggleOn);
    }

    private void OnFrame(FrameData frame)
    {
        _nav.Update(frame);
        if (_nav.Move != (0, 0))
        {
            int row = Math.Clamp(_row + _nav.Move.Y, 0, _keys.Count - 1);
            if (row != _row)
            {
                // Garde à peu près la même position horizontale d'une rangée à l'autre
                double ratio = (_col + 0.5) / _keys[_row].Count;
                _row = row;
                _col = Math.Clamp((int)(ratio * _keys[_row].Count), 0, _keys[_row].Count - 1);
            }
            _col = (_col + _nav.Move.X + _keys[_row].Count) % _keys[_row].Count;
            Highlight();
        }
        if (_nav.Was(DualSenseButtons.Cross)) Press((string)_keys[_row][_col].Tag);
        if (_nav.Was(DualSenseButtons.Square)) KeyboardMouseEmitter.Tap(0x08);
        if (_nav.Was(DualSenseButtons.Triangle)) KeyboardMouseEmitter.TypeChar(' ');
        if (_nav.Was(DualSenseButtons.Options)) KeyboardMouseEmitter.Tap(0x0D);
        if (_nav.Was(DualSenseButtons.L1)) { _shift = !_shift; Relabel(); }
        if (_nav.Was(DualSenseButtons.Circle) || _nav.Was(DualSenseButtons.L3)) Close();
    }

    private void Press(string key)
    {
        switch (key)
        {
            case "MAJ": _shift = !_shift; Relabel(); break;
            case "ESPACE": KeyboardMouseEmitter.TypeChar(' '); break;
            case "⌫": KeyboardMouseEmitter.Tap(0x08); break;
            case "ENTRÉE": KeyboardMouseEmitter.Tap(0x0D); break;
            case "FERMER": Close(); break;
            default:
                foreach (char c in _shift ? key.ToUpperInvariant() : key)
                    KeyboardMouseEmitter.TypeChar(c);
                if (_shift) { _shift = false; Relabel(); }
                break;
        }
        SoundService.Play(UiSound.Click);
    }

    private void Relabel()
    {
        foreach (var row in _keys)
            foreach (var k in row)
                if (k.Child is TextBlock t && ((string)k.Tag).Length == 1)
                    t.Text = _shift ? ((string)k.Tag).ToUpperInvariant() : (string)k.Tag;
        Highlight();
    }

    private void Highlight()
    {
        // Touche choisie : pleine dans l'accent, texte lisible dessus, légèrement agrandie (focus de la console)
        for (int r = 0; r < _keys.Count; r++)
            for (int i = 0; i < _keys[r].Count; i++)
            {
                var key = _keys[r][i];
                bool sel = r == _row && i == _col;
                bool shiftKey = (string)key.Tag == "MAJ" && _shift;
                key.SetResourceReference(Border.BackgroundProperty, sel ? "Accent" : shiftKey ? "Surface.Solid" : "Shell.Key");
                key.SetResourceReference(Border.BorderBrushProperty, sel ? "Accent.Edge" : "Shell.Edge");
                if (key.Child is TextBlock t) t.SetResourceReference(TextBlock.ForegroundProperty, sel ? "OnAccent" : shiftKey ? "Text.Accent" : "Text.Primary");
                double scale = sel ? 1.06 : 1;
                var st = (ScaleTransform)key.RenderTransform;
                if (st.ScaleX != scale)
                {
                    var anim = new System.Windows.Media.Animation.DoubleAnimation(scale, TimeSpan.FromMilliseconds(sel ? 220 : 140))
                    { EasingFunction = new System.Windows.Media.Animation.BackEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Amplitude = 0.4 } };
                    st.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
                    st.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
                }
            }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
