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

/// <summary>
/// The colors of the interface: Claude Code's dark and light themes (BeanCode's own color is the roasted-bean amber of <see cref="Brand"/> in both).
/// The dark one is used until <see cref="Use"/> picks the light one: the <c>theme</c> setting says so, or with <c>auto</c> (the default) the terminal's
/// background is light (<see cref="IsLight"/>).
/// </summary>
internal static class Theme
{
    sealed record Palette(
        Rgb Secondary, Rgb Subtle, Rgb Border, Rgb Success, Rgb Error, Rgb Warning, Rgb Permission, Rgb PlanMode, Rgb AcceptEdits, Rgb BashBorder,
        Rgb MemoryBorder, Rgb Suggestion, Rgb DiffAdded, Rgb DiffRemoved, Rgb DiffAddedWord, Rgb DiffRemovedWord, Rgb UserMessageBg, Rgb InverseText,
        Rgb CodeKeyword, Rgb CodeString, Rgb CodeNumber, Rgb CodeComment, Rgb CodeType);

    static readonly Palette Dark = new(
        Secondary: new(153, 153, 153), Subtle: new(110, 110, 110), Border: new(136, 136, 136), Success: new(78, 186, 101), Error: new(255, 107, 128),
        Warning: new(255, 193, 7), Permission: new(177, 185, 249), PlanMode: new(72, 150, 140), AcceptEdits: new(175, 135, 255), BashBorder: new(253, 93, 177),
        MemoryBorder: new(102, 153, 255), Suggestion: new(177, 185, 249), DiffAdded: new(34, 92, 43), DiffRemoved: new(122, 41, 54),
        DiffAddedWord: new(56, 166, 96), DiffRemovedWord: new(179, 89, 107), UserMessageBg: new(55, 55, 55), InverseText: new(0, 0, 0),
        CodeKeyword: new(198, 120, 221), CodeString: new(152, 195, 121), CodeNumber: new(209, 154, 102), CodeComment: new(127, 132, 142), CodeType: new(229, 192, 123));

    // Claude Code's "light" theme; the code colors are One Light's.
    static readonly Palette Light = new(
        Secondary: new(102, 102, 102), Subtle: new(175, 175, 175), Border: new(138, 138, 138), Success: new(44, 122, 57), Error: new(171, 43, 63),
        Warning: new(150, 108, 30), Permission: new(87, 105, 247), PlanMode: new(0, 102, 102), AcceptEdits: new(135, 0, 255), BashBorder: new(255, 0, 135),
        MemoryBorder: new(0, 0, 255), Suggestion: new(87, 105, 247), DiffAdded: new(105, 219, 124), DiffRemoved: new(255, 168, 180),
        DiffAddedWord: new(47, 157, 68), DiffRemovedWord: new(209, 69, 75), UserMessageBg: new(240, 240, 240), InverseText: new(255, 255, 255),
        CodeKeyword: new(166, 38, 164), CodeString: new(80, 161, 79), CodeNumber: new(152, 104, 1), CodeComment: new(160, 161, 167), CodeType: new(193, 132, 1));

    static Palette _current = Dark;

    /// <summary>True while the light theme is in use.</summary>
    public static bool IsLightTheme => ReferenceEquals(_current, Light);

    /// <summary>Switches to the light or the dark theme.</summary>
    public static void Use(bool light) => _current = light ? Light : Dark;

    /// <summary>
    /// Whether the light theme is wanted, as Claude Code decides it: <paramref name="setting"/> <c>light</c> or <c>dark</c> (and their variants)
    /// wins; otherwise (<c>auto</c> or nothing) the terminal's answer about its <paramref name="background"/> (luminance above one half is light),
    /// then <c>COLORFGBG</c> (a background color of 0-6 or 8 is dark, 7 and 9-15 light). Dark when nothing says.
    /// </summary>
    public static bool IsLight(string? setting, Rgb? background, string? colorFgBg)
    {
        var chosen = setting?.Trim().ToLowerInvariant() ?? "";
        if (chosen.StartsWith("light", StringComparison.Ordinal))
            return true;
        if (chosen.StartsWith("dark", StringComparison.Ordinal))
            return false;
        if (background is { } bg)
            return (0.2126 * bg.R + 0.7152 * bg.G + 0.0722 * bg.B) / 255 > 0.5;
        var last = colorFgBg?.Split(';')[^1];
        return int.TryParse(last, out var index) && index is >= 0 and <= 15 && !(index <= 6 || index == 8);
    }

    /// <summary>The color in an OSC 11 answer (<c>rgb:RRRR/GGGG/BBBB</c>, 1 to 4 hex digits each, or <c>#RRGGBB</c>); null when it is not one.</summary>
    public static Rgb? ParseColor(string value)
    {
        var m = System.Text.RegularExpressions.Regex.Match(value, "^rgba?:([0-9a-fA-F]{1,4})/([0-9a-fA-F]{1,4})/([0-9a-fA-F]{1,4})");
        if (m.Success)
            return new Rgb(Scale(m.Groups[1].Value), Scale(m.Groups[2].Value), Scale(m.Groups[3].Value));
        m = System.Text.RegularExpressions.Regex.Match(value, "^#([0-9a-fA-F]+)$");
        if (m.Success && m.Groups[1].Value.Length % 3 == 0)
        {
            var hex = m.Groups[1].Value;
            var n = hex.Length / 3;
            return new Rgb(Scale(hex[..n]), Scale(hex[n..(2 * n)]), Scale(hex[(2 * n)..]));
        }
        return null;

        static byte Scale(string hex) => (byte)Math.Round(Convert.ToInt32(hex, 16) * 255.0 / ((1 << (4 * hex.Length)) - 1));
    }

    public static Rgb Brand { get; } = new(215, 150, 95);
    public static Rgb BrandShimmer { get; } = new(240, 190, 140);
    public static Rgb Secondary => _current.Secondary;
    public static Rgb Subtle => _current.Subtle;
    public static Rgb Border => _current.Border;
    public static Rgb Success => _current.Success;
    public static Rgb Error => _current.Error;
    public static Rgb Warning => _current.Warning;
    public static Rgb Permission => _current.Permission;
    public static Rgb PlanMode => _current.PlanMode;
    public static Rgb AcceptEdits => _current.AcceptEdits;
    public static Rgb Bypass => _current.Error;
    public static Rgb BashBorder => _current.BashBorder;
    public static Rgb MemoryBorder => _current.MemoryBorder;
    public static Rgb Suggestion => _current.Suggestion;
    public static Rgb InlineCode => _current.Suggestion;
    public static Rgb DiffAdded => _current.DiffAdded;
    public static Rgb DiffRemoved => _current.DiffRemoved;
    public static Rgb DiffAddedWord => _current.DiffAddedWord;
    public static Rgb DiffRemovedWord => _current.DiffRemovedWord;
    public static Rgb UserMessageBg => _current.UserMessageBg;

    /// <summary>The text on a background of a theme color (a selected tab): black in the dark theme, white in the light one.</summary>
    public static Rgb InverseText => _current.InverseText;

    // Code highlighting
    public static Rgb CodeKeyword => _current.CodeKeyword;
    public static Rgb CodeString => _current.CodeString;
    public static Rgb CodeNumber => _current.CodeNumber;
    public static Rgb CodeComment => _current.CodeComment;
    public static Rgb CodeType => _current.CodeType;
}
