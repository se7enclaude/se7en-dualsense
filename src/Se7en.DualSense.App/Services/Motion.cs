using System.Windows;
using System.Windows.Markup;

namespace Se7en.DualSense.App.Services;

/// <summary>
/// Durée d'un mouvement (glissé, agrandissement), en millisecondes : nulle quand Windows demande de réduire
/// les animations (Accessibilité › Effets visuels). Les fondus courts sont conservés.
/// En XAML : Duration="{s:Motion 260}" ; en C# : Motion.Of(260).
/// </summary>
[MarkupExtensionReturnType(typeof(Duration))]
public sealed class MotionExtension : MarkupExtension
{
    public MotionExtension() { }
    public MotionExtension(double milliseconds) => Milliseconds = milliseconds;

    [ConstructorArgument("milliseconds")]
    public double Milliseconds { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) => new Duration(Motion.Of(Milliseconds));
}

public static class Motion
{
    /// <summary>Option --reduced-motion : même effet que le réglage de Windows (vérification de l'interface).</summary>
    private static readonly bool Forced = Environment.GetCommandLineArgs().Contains("--reduced-motion");

    public static bool Reduced => Forced || !SystemParameters.ClientAreaAnimation;

    public static TimeSpan Of(double milliseconds) => Reduced ? TimeSpan.Zero : TimeSpan.FromMilliseconds(milliseconds);
}
