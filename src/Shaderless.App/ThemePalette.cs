using Avalonia.Media;

namespace Shaderless.App;

public static class ThemePalette
{
    // Structural surfaces
    public static readonly IBrush BgVoid = Brush.Parse("#0B0C0E");
    public static readonly IBrush BgCanvas = Brush.Parse("#101215");
    public static readonly IBrush BgInspector = Brush.Parse("#131519");
    public static readonly IBrush BgElevated = Brush.Parse("#181B20");
    public static readonly IBrush BgSelected = Brush.Parse("#1C2027");
    public static readonly IBrush SeamHairline = Brush.Parse("#23272E");
    public static readonly IBrush SeamStrong = Brush.Parse("#323842");

    // Ink hierarchy
    public static readonly IBrush InkPrimary = Brush.Parse("#ECEFF4");
    public static readonly IBrush InkSecondary = Brush.Parse("#9AA2B0");
    public static readonly IBrush InkMuted = Brush.Parse("#5F6673");
    public static readonly IBrush InkDarkOnLight = Brush.Parse("#0D0F12");

    // Signal tones (restrained matte instrument colors — zero neon gradients)
    public static readonly IBrush EmeraldFg = Brush.Parse("#45B87C");
    public static readonly IBrush EmeraldBg = Brush.Parse("#112119");
    public static readonly IBrush EmeraldBorder = Brush.Parse("#1E3E2E");

    public static readonly IBrush AmberFg = Brush.Parse("#E0A538");
    public static readonly IBrush AmberBg = Brush.Parse("#231B0E");
    public static readonly IBrush AmberBorder = Brush.Parse("#483619");
    public static readonly IBrush AmberMutedBar = Brush.Parse("#9A7126");

    public static readonly IBrush SteelFg = Brush.Parse("#8D96A5");
    public static readonly IBrush SteelBg = Brush.Parse("#171A20");
    public static readonly IBrush SteelBorder = Brush.Parse("#292E37");

    public static readonly IBrush ActiveCyanFg = Brush.Parse("#63B0DF");
    public static readonly IBrush ActiveCyanBg = Brush.Parse("#111E28");
    public static readonly IBrush ActiveCyanBorder = Brush.Parse("#223F54");

    public static readonly IBrush RecordRedFg = Brush.Parse("#E05555");
    public static readonly IBrush RecordRedBg = Brush.Parse("#241315");
    public static readonly IBrush RecordRedBorder = Brush.Parse("#4A2327");

    public static readonly IBrush TungstenFill = Brush.Parse("#E6E9EF");
}
