using System.Text;

namespace BeanCode.Cli.Tui;

/// <summary>Where the owl looks, or how its eyes are shut.</summary>
internal enum MascotEyes { Open, Shut, Happy, Wink, Left, Right }

/// <summary>
/// One pose of the large mascot. The default is at rest.
/// <para><c>Hat</c> and <c>Hop</c> lift the hat and the whole owl by pixels, <c>Wing</c> raises its wing (0 to 2), <c>Leaves</c> is how far the
/// leaves have drifted (in steps of three ticks) and <c>Sparkle</c> which twinkle shows (0 for none).</para>
/// </summary>
internal readonly record struct MascotFrame(MascotEyes Eyes = MascotEyes.Open, int Hat = 0, int Hop = 0, int Wing = 0, int Leaves = 0, int Sparkle = 0);

/// <summary>
/// BeanCode's mascot: an owl in round glasses, a buckled hat and a striped scarf, with a pumpkin and autumn leaves.
/// It is drawn as pixel art, two pixels to a cell with half-block characters.
/// In a new conversation it plays a short scene: it tips its hat and waves, looks around, winks, blinks and hops,
/// while the leaves drift down in the wind and the air twinkles. Then it rests.
/// </summary>
internal static class Mascot
{
    /// <summary>The width in cells of the large drawing.</summary>
    public const int Width = 26;

    /// <summary>The width in cells of the small drawing.</summary>
    public const int SmallWidth = 9;

    /// <summary>The height in pixels of the large drawing: the owl with two rows of sky above it, room for its hat and its hops.</summary>
    const int Height = 26;
    const int Sky = 2;

    /// <summary>The rows of the owl's hat, which it can lift.</summary>
    const int HatRows = 5;

    /// <summary>
    /// The owl and its pumpkin. One character is one pixel, '.' is the terminal's background; <see cref="ColorOf"/> names the others.
    /// The pumpkin's pixels ('P', 'p', 'S') stay on the ground when the owl hops.
    /// </summary>
    static readonly string[] Pixels =
    [
        "........KKKKKKKK..........",
        "........KkkKKKKK..........",
        "........KkkKKKKK..........",
        "........OOOGGOOO..........",
        ".....KKKKKKKKKKKKKK.......",
        "......FFWWWFFWWWFF........",
        ".....FBBBWWWWWWBBBF.......",
        "....FBWWWBWWWWBWWWBF......",
        "....BWEEwWBBBBWEEwWB......",
        "..BBBWEEEWBWWBWEEEWBBB....",
        "....BWEEEWBWWBWEEEWB......",
        "....FBWWWBWWWWBWWWBF......",
        "....FFBBBWWWWWWBBBFF......",
        ".....FFWWMWWWWMWWFF.......",
        ".....FFFWWMMMMWWFFF.......",
        "....RRYYRRYYRRYYRRYY......",
        "....RRYYRRYYRRYYRRYY......",
        "....FFRRRWWWWWWFFFFF......",
        "..FFfFYYYWWWWWWWFFFfFFS...",
        "..FFfFRRRWWWWWWWWFFfFFS...",
        "...fFFYYYWWWWWWWWFFFPPPPP.",
        ".....FRFRWWWWWWWFFFPPpPpPP",
        "......FFFWWWWWWFFF.PPpPpPP",
        ".......fff....fff...PPPPP.",
    ];

    /// <summary>The eyes, three pixels square, left at x 6 and right at x 15 of rows 8 to 10; '.' is the white of the face.</summary>
    static readonly Dictionary<MascotEyes, string[]> EyeShapes = new()
    {
        [MascotEyes.Open] = ["EEw", "EEE", "EEE"],
        [MascotEyes.Shut] = ["...", "EEE", "..."],
        [MascotEyes.Happy] = [".E.", "E.E", "..."],
    };

    /// <summary>The left wing raised, a little (1) or high in a wave (2), in the owl's pixels.</summary>
    static readonly (int X, int Y, char Color)[][] Wings =
    [
        [],
        [(3, 17, 'F'), (2, 17, 'F'), (2, 16, 'f'), (1, 16, 'F'), (1, 15, 'f')],
        [(3, 17, 'F'), (3, 16, 'f'), (2, 16, 'F'), (2, 15, 'F'), (2, 14, 'f'), (1, 14, 'F'), (1, 13, 'f')],
    ];

    /// <summary>
    /// The autumn leaves where they rest, in the drawing's pixels: each a few pixels that fall together, one pixel every
    /// <c>Pace</c> steps, swaying in the wind from <c>Phase</c> of <see cref="Sway"/>.
    /// </summary>
    static readonly (int Pace, int Phase, (int X, int Y, char Color)[] Pixels)[] Leaves =
    [
        (2, 0, [(1, 4, 'L'), (2, 4, 'L'), (2, 5, 'L')]),
        (5, 3, [(22, 3, 'l'), (23, 3, 'l'), (22, 4, 'l')]),
        (1, 0, [(23, 10, 'G')]),
        (10, 3, [(1, 15, 'l')]),
        (5, 0, [(1, 24, 'L')]),
        (2, 3, [(2, 25, 'l'), (3, 25, 'L')]),
        (1, 3, [(19, 0, 'G'), (20, 0, 'L')]),
        (10, 0, [(5, 1, 'l'), (6, 1, 'l')]),
    ];

    /// <summary>How a leaf drifts sideways as it falls, one entry for each pixel of the fall.</summary>
    static readonly int[] Sway = [0, 1, 1, 0, -1, -1];

    /// <summary>Where the air twinkles, in turn, on the background only.</summary>
    static readonly (int X, int Y)[] Twinkles = [(23, 6), (2, 10), (20, 1), (24, 14), (3, 1), (22, 18), (1, 18)];

    const int TicksPerStep = 3;        // the leaves move at most one pixel a step
    const int TicksPerTwinkle = 16;    // a dot, a star, a dot, then nothing, four ticks each
    const int TicksPerBlink = 40;
    const int TicksEyesShut = 2;

    /// <summary>
    /// How long the owl moves, in ticks of 80 ms: about a minute. After that it rests. Every leaf falls a whole number of times
    /// round the drawing in that time, so the last pose runs smoothly into the resting one.
    /// </summary>
    public const int AnimationTicks = 780;

    /// <summary>The scene's set pieces, in ticks: when each begins and ends.</summary>
    static readonly (int From, int To)[] Greetings = [(6, 32), (700, 726)];

    /// <summary>
    /// The pose at a tick of the animation. Tick 0, and every tick from <see cref="AnimationTicks"/> on, is the resting pose.
    /// Two poses that draw the same are equal, so the caller can redraw only when the owl moved.
    /// </summary>
    public static MascotFrame FrameAt(int tick)
    {
        if (tick <= 0 || tick >= AnimationTicks)
            return default;

        var eyes = tick % TicksPerBlink >= TicksPerBlink - TicksEyesShut ? MascotEyes.Shut : MascotEyes.Open;
        int hat = 0, hop = 0, wing = 0;

        foreach (var (from, to) in Greetings)
            if (tick >= from && tick < to)
            {
                // Tip the hat with a smile, waving, then put it back.
                var t = tick - from;
                var length = to - from;
                hat = t < 3 || t >= length - 3 ? 1 : 2;
                eyes = MascotEyes.Happy;
                wing = t / 3 % 2 + 1;
            }

        if (tick is >= 90 and < 108 or >= 486 and < 502)
            eyes = MascotEyes.Left;
        else if (tick is >= 114 and < 132 or >= 466 and < 482)
            eyes = MascotEyes.Right;
        else if (tick is >= 200 and < 214)
            eyes = MascotEyes.Wink;

        if (tick is >= 300 and < 332)
        {
            // Four little hops; the hat flies a pixel higher.
            hop = (tick - 300) / 4 % 2 == 0 ? 1 : 0;
            hat = hop;
            eyes = MascotEyes.Happy;
        }

        if (tick is >= 560 and < 584)
            wing = tick / 4 % 2 + 1;

        var sparkle = 0;
        if (tick >= TicksPerBlink)
        {
            var phase = tick % TicksPerTwinkle / 4;
            if (phase < 3)
                sparkle = tick / TicksPerTwinkle % Twinkles.Length * 3 + phase + 1;
        }

        return new(eyes, hat, hop, wing, tick / TicksPerStep, sparkle);
    }

    // The colors are sent as 24-bit color, like the rest of the theme.
    static Rgb ColorOf(char pixel) => pixel switch
    {
        'K' => new(78, 56, 50),     // hat
        'k' => new(110, 84, 74),    // shine on the hat
        'O' => new(190, 90, 40),    // hat band
        'G' => new(240, 190, 60),   // buckle, a yellow leaf and the twinkles
        'F' => new(214, 184, 142),  // feathers
        'f' => new(176, 142, 104),  // shaded feathers and feet
        'W' => new(240, 232, 218),  // face and belly
        'B' => new(118, 72, 42),    // glasses
        'M' => new(150, 104, 70),   // smile
        'E' => new(24, 18, 18),     // eyes
        'w' => new(255, 255, 255),  // light in the eyes, the heart of a twinkle
        'R' => new(200, 82, 36),    // scarf, dark stripe
        'Y' => new(240, 170, 52),   // scarf, light stripe
        'P' => new(238, 138, 36),   // pumpkin
        'p' => new(196, 100, 26),   // pumpkin ribs
        'S' => new(112, 132, 56),   // pumpkin stem
        'L' => new(222, 118, 36),   // orange leaf
        'l' => new(176, 64, 32),    // red leaf
        _ => throw new ArgumentOutOfRangeException(nameof(pixel), pixel, "No such mascot color."),
    };

    /// <summary>The large drawing, one string for each terminal row, each <see cref="Width"/> cells wide. Needs colors.</summary>
    public static List<string> Large(MascotFrame frame = default)
    {
        var pixels = Pose(frame);
        var lines = new List<string>(Height / 2);
        for (var y = 0; y < Height; y += 2)
        {
            var line = new StringBuilder();
            for (var x = 0; x < Width; x++)
                line.Append(Cell(pixels[y][x], pixels[y + 1][x]));
            lines.Add(line.ToString());
        }
        return lines;
    }

    /// <summary>The owl's face in plain characters, for small windows and output without colors.</summary>
    public static List<string> Small() =>
    [
        Ansi.Fg(Theme.Brand, " _[##]_  "),
        Ansi.Fg(Theme.Brand, "((o)(o)) "),
        Ansi.Fg(Theme.Brand, " (_vv_)  "),
    ];

    static char[][] Pose(MascotFrame frame)
    {
        var canvas = Enumerable.Range(0, Height).Select(_ => Enumerable.Repeat('.', Width).ToArray()).ToArray();
        var owl = Pixels.Select(row => row.ToCharArray()).ToArray();
        DrawEyes(owl, frame.Eyes);

        void Put(int x, int y, char color, bool behind = false)
        {
            if (x >= 0 && x < Width && y >= 0 && y < Height && color != '.' && (!behind || canvas[y][x] == '.'))
                canvas[y][x] = color;
        }

        // The owl, then its hat on top, then the pumpkin, which stays on the ground.
        var hop = Math.Clamp(frame.Hop, 0, Sky);
        var hat = Math.Clamp(frame.Hat, 0, Sky - hop);
        for (var y = HatRows; y < owl.Length; y++)
            for (var x = 0; x < Width; x++)
                if (owl[y][x] is not ('P' or 'p' or 'S'))
                    Put(x, y + Sky - hop, owl[y][x]);
        for (var y = 0; y < HatRows; y++)
            for (var x = 0; x < Width; x++)
                Put(x, y + Sky - hop - hat, owl[y][x]);
        foreach (var (x, y, color) in Wings[Math.Clamp(frame.Wing, 0, Wings.Length - 1)])
            Put(x, y + Sky - hop, color, behind: true);
        for (var y = 0; y < owl.Length; y++)
            for (var x = 0; x < Width; x++)
                if (owl[y][x] is 'P' or 'p' or 'S')
                    Put(x, y + Sky, owl[y][x]);

        // The leaves and the twinkles pass behind everything: they show only on the background.
        foreach (var (pace, phase, leaf) in Leaves)
        {
            var fall = frame.Leaves / pace % Height;
            var drift = Sway[(fall + phase) % Sway.Length];
            foreach (var (x, y, color) in leaf)
                Put(x + drift, (y + fall) % Height, color, behind: true);
        }
        if (frame.Sparkle > 0)
        {
            var (x, y) = Twinkles[(frame.Sparkle - 1) / 3 % Twinkles.Length];
            if ((frame.Sparkle - 1) % 3 == 1)
            {
                Put(x, y, 'w', behind: true);
                foreach (var (dx, dy) in (ReadOnlySpan<(int, int)>)[(-1, 0), (1, 0), (0, -1), (0, 1)])
                    Put(x + dx, y + dy, 'G', behind: true);
            }
            else
                Put(x, y, 'G', behind: true);
        }
        return canvas;
    }

    static void DrawEyes(char[][] owl, MascotEyes eyes)
    {
        if (eyes == MascotEyes.Open)
            return;
        var (left, right, dx) = eyes switch
        {
            MascotEyes.Shut => (MascotEyes.Shut, MascotEyes.Shut, 0),
            MascotEyes.Happy => (MascotEyes.Happy, MascotEyes.Happy, 0),
            MascotEyes.Wink => (MascotEyes.Open, MascotEyes.Happy, 0),
            MascotEyes.Left => (MascotEyes.Open, MascotEyes.Open, -1),
            _ => (MascotEyes.Open, MascotEyes.Open, 1),
        };
        foreach (var (x0, shape) in (ReadOnlySpan<(int, MascotEyes)>)[(6, left), (15, right)])
        {
            // Clear the lens, a pixel either side of the eye, and draw the eye again where it looks.
            for (var y = 8; y <= 10; y++)
                for (var x = x0 - 1; x <= x0 + 3; x++)
                    owl[y][x] = 'W';
            var rows = EyeShapes[shape];
            for (var y = 0; y < 3; y++)
                for (var x = 0; x < 3; x++)
                    if (rows[y][x] != '.')
                        owl[8 + y][x0 + dx + x] = rows[y][x];
        }
    }

    static string Cell(char top, char bottom) => (top, bottom) switch
    {
        ('.', '.') => " ",
        ('.', _) => Ansi.Fg(ColorOf(bottom), "▄"),
        (_, '.') => Ansi.Fg(ColorOf(top), "▀"),
        _ when top == bottom => Ansi.Fg(ColorOf(top), "█"),
        _ => Ansi.Bg(ColorOf(bottom), Ansi.Fg(ColorOf(top), "▀")),
    };
}
