namespace BeanCode.Cli.Tui;

/// <summary>A color of the theme. It is written as 24-bit color, as the nearest of the 256 colors, or not at all (<see cref="Ansi.Mode"/>).</summary>
internal readonly record struct Rgb(byte R, byte G, byte B);

/// <summary>How many colors the terminal shows.</summary>
internal enum ColorMode { None, Ansi256, TrueColor }

/// <summary>Escape sequences for styles and colors.</summary>
internal static class Ansi
{
    public const string Reset = "\x1b[0m";

    /// <summary>Set once at start from the environment (<see cref="Detect"/>); tests set it to keep the output plain.</summary>
    public static ColorMode Mode { get; set; } = ColorMode.TrueColor;

    /// <summary>NO_COLOR turns colors off; COLORTERM=truecolor|24bit (or a terminal known to have it) gives 24-bit color; anything else 256 colors.</summary>
    public static ColorMode Detect(Func<string, string?> env)
    {
        if (!string.IsNullOrEmpty(env("NO_COLOR")))
            return ColorMode.None;
        var colorTerm = env("COLORTERM")?.ToLowerInvariant();
        if (colorTerm is "truecolor" or "24bit")
            return ColorMode.TrueColor;
        var program = env("TERM_PROGRAM");
        if (program is "iTerm.app" or "vscode" or "WezTerm" or "ghostty" or "Hyper" || !string.IsNullOrEmpty(env("WT_SESSION")) || !string.IsNullOrEmpty(env("KITTY_WINDOW_ID")))
            return ColorMode.TrueColor;
        return env("TERM") == "dumb" ? ColorMode.None : ColorMode.Ansi256;
    }

    public static string Fg(Rgb c, string text) => Mode == ColorMode.None || text.Length == 0 ? text : FgCode(c) + text + "\x1b[39m";

    public static string Bg(Rgb c, string text) => Mode == ColorMode.None || text.Length == 0 ? text : BgCode(c) + text + "\x1b[49m";

    public static string FgCode(Rgb c) => Mode switch
    {
        ColorMode.TrueColor => $"\x1b[38;2;{c.R};{c.G};{c.B}m",
        ColorMode.Ansi256 => $"\x1b[38;5;{To256(c)}m",
        _ => "",
    };

    public static string BgCode(Rgb c) => Mode switch
    {
        ColorMode.TrueColor => $"\x1b[48;2;{c.R};{c.G};{c.B}m",
        ColorMode.Ansi256 => $"\x1b[48;5;{To256(c)}m",
        _ => "",
    };

    public static string Bold(string text) => text.Length == 0 ? text : "\x1b[1m" + text + "\x1b[22m";
    public static string Dim(string text) => text.Length == 0 ? text : "\x1b[2m" + text + "\x1b[22m";
    public static string Italic(string text) => text.Length == 0 ? text : "\x1b[3m" + text + "\x1b[23m";
    public static string Underline(string text) => text.Length == 0 ? text : "\x1b[4m" + text + "\x1b[24m";
    public static string Inverse(string text) => text.Length == 0 ? text : "\x1b[7m" + text + "\x1b[27m";
    public static string Strike(string text) => text.Length == 0 ? text : "\x1b[9m" + text + "\x1b[29m";

    /// <summary>The nearest color of the 6×6×6 cube or the gray ramp.</summary>
    static int To256(Rgb c)
    {
        if (Math.Abs(c.R - c.G) < 10 && Math.Abs(c.G - c.B) < 10)
        {
            var gray = (c.R + c.G + c.B) / 3;
            if (gray < 8)
                return 16;
            if (gray > 238)
                return 231;
            return 232 + (gray - 8) / 10;
        }
        static int Level(byte v) => v < 48 ? 0 : v < 115 ? 1 : (v - 35) / 40;
        return 16 + 36 * Level(c.R) + 6 * Level(c.G) + Level(c.B);
    }
}

/// <summary>The colors of the interface. BeanCode's own color is the roasted-bean amber of <see cref="Brand"/>.</summary>
internal static class Theme
{
    public static readonly Rgb Brand = new(215, 150, 95);
    public static readonly Rgb BrandShimmer = new(240, 190, 140);
    public static readonly Rgb Secondary = new(153, 153, 153);
    public static readonly Rgb Subtle = new(110, 110, 110);
    public static readonly Rgb Border = new(136, 136, 136);
    public static readonly Rgb Success = new(78, 186, 101);
    public static readonly Rgb Error = new(255, 107, 128);
    public static readonly Rgb Warning = new(255, 193, 7);
    public static readonly Rgb Permission = new(177, 185, 249);
    public static readonly Rgb PlanMode = new(72, 150, 140);
    public static readonly Rgb AcceptEdits = new(175, 135, 255);
    public static readonly Rgb Bypass = new(255, 107, 128);
    public static readonly Rgb BashBorder = new(253, 93, 177);
    public static readonly Rgb MemoryBorder = new(102, 153, 255);
    public static readonly Rgb Suggestion = new(177, 185, 249);
    public static readonly Rgb InlineCode = new(177, 185, 249);
    public static readonly Rgb DiffAdded = new(34, 92, 43);
    public static readonly Rgb DiffRemoved = new(122, 41, 54);
    public static readonly Rgb DiffAddedWord = new(56, 166, 96);
    public static readonly Rgb DiffRemovedWord = new(179, 89, 107);
    public static readonly Rgb UserMessageBg = new(55, 55, 55);

    // Code highlighting
    public static readonly Rgb CodeKeyword = new(198, 120, 221);
    public static readonly Rgb CodeString = new(152, 195, 121);
    public static readonly Rgb CodeNumber = new(209, 154, 102);
    public static readonly Rgb CodeComment = new(127, 132, 142);
    public static readonly Rgb CodeType = new(229, 192, 123);
}
