namespace BeanCode.Harness.Core.Permissions;

/// <summary>
/// What a read-only allow-listed command may be given (plan A-08, fix round 2 / reviewer finding R-01, DEV-C88): an EXPLICIT list of known-safe options,
/// nothing is inferred from "no argument looks like a path". Every word that starts with <c>-</c> must match this specification exactly, otherwise the
/// command is not read-only (it asks). That closes the whole class of bypasses where a harmless-looking option smuggles a path or a side effect past the
/// workspace check: an attached value (<c>-f/etc/hosts</c>), a cluster (<c>-bC</c>), <c>--option=value</c>, an abbreviated long option (<c>--comp</c> for
/// <c>--compile</c>) and the options that write (<c>-o</c>, <c>--output</c>).
/// </summary>
internal sealed record ReadOnlyCommandSpec
{
    /// <summary>Boolean short options. They may be clustered with each other (<c>-la</c>) and nothing may be attached to them.</summary>
    public string ShortFlags { get; init; } = string.Empty;

    /// <summary>
    /// Short options whose value is the NEXT word (<c>head -n 5</c>); the value word is then judged like any other word (a path is checked against the
    /// workspace). Allowed alone or as the LAST letter of a cluster; an attached value is accepted only for <see cref="AttachedCount"/> (digits).
    /// </summary>
    public string ValueShortFlags { get; init; } = string.Empty;

    /// <summary><c>-5</c>, <c>-n5</c>, <c>-c10</c>: a count attached to the option, digits only (head and tail).</summary>
    public bool AttachedCount { get; init; }

    /// <summary>Long options, exactly as listed: no <c>=value</c>, no abbreviation. Their value, when they take one, is the next word.</summary>
    public IReadOnlyList<string> LongFlags { get; init; } = [];

    /// <summary>Whole words that are accepted verbatim and never clustered (<c>date -u</c>, <c>hostname -s</c>).</summary>
    public IReadOnlyList<string> ExactTokens { get; init; } = [];

    /// <summary>True when the other words are paths, which must resolve inside the workspace; false when they are plain strings (<c>echo</c>, <c>basename</c>).</summary>
    public bool PathArguments { get; init; }

    /// <summary>For commands whose positional words are restricted (<c>date</c> accepts only <c>+FORMAT</c>, <c>hostname</c> none); null = any word.</summary>
    public Func<string, bool>? PositionalAllowed { get; init; }
}

public static partial class ShellLite
{
    /// <summary>
    /// The read-only allow-list with the exact options each command accepts. <c>file</c> and <c>git</c> are NOT in it (reviewer R-01, R-02): <c>file -f</c> reads
    /// the names to inspect from any file and <c>-C</c> writes a magic database, and git runs the commands named in the configuration of whatever repository it
    /// finds (a model can fabricate one with plain text files). <c>grep</c>, <c>rg</c> and <c>find</c> are not in it either (<c>find -exec/-delete</c>,
    /// <c>grep -f</c>). A command that is not here asks.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, ReadOnlyCommandSpec> ReadOnlyCommands = new Dictionary<string, ReadOnlyCommandSpec>(StringComparer.Ordinal)
    {
        // path commands: every plain word must resolve (through symlinks) inside the workspace. No -L/-H/--dereference for ls: with -R they would follow a
        // link in the workspace to a directory outside it, which the argument check cannot see.
        ["ls"] = new()
        {
            PathArguments = true,
            ShortFlags = "1AaBbCcdFfGghiklmnopqRrSstUux",
            LongFlags = ["--all", "--almost-all", "--human-readable", "--recursive", "--directory", "--reverse", "--classify", "--inode", "--size", "--no-group", "--numeric-uid-gid", "--group-directories-first"],
        },
        ["cat"] = new()
        {
            PathArguments = true,
            ShortFlags = "AbEeknstTuv",
            LongFlags = ["--show-all", "--number-nonblank", "--show-ends", "--number", "--squeeze-blank", "--show-tabs", "--show-nonprinting"],
        },
        ["head"] = new()
        {
            PathArguments = true,
            ShortFlags = "qv",
            ValueShortFlags = "nc",
            AttachedCount = true,
            LongFlags = ["--quiet", "--silent", "--verbose", "--lines", "--bytes"],
        },
        ["tail"] = new()
        {
            PathArguments = true,
            ShortFlags = "qv", // not -f / -F / --follow: they never end
            ValueShortFlags = "nc",
            AttachedCount = true,
            LongFlags = ["--quiet", "--silent", "--verbose", "--lines", "--bytes"],
        },
        ["wc"] = new()
        {
            PathArguments = true,
            ShortFlags = "clLmw", // not --files0-from: it reads the names to count from a file
            LongFlags = ["--lines", "--words", "--bytes", "--chars", "--max-line-length"],
        },
        ["stat"] = new()
        {
            PathArguments = true,
            ShortFlags = "FLlnqrsx",
            ValueShortFlags = "cft", // a format / a time format (BSD) or nothing (GNU -t / -f): the next word is a path or a string, both are checked as a path
            LongFlags = ["--dereference", "--terse", "--file-system", "--format"],
        },
        ["realpath"] = new()
        {
            PathArguments = true,
            ShortFlags = "LPemqsz",
            LongFlags = ["--canonicalize-existing", "--canonicalize-missing", "--no-symlinks", "--quiet", "--zero", "--logical", "--physical"],
        },
        ["readlink"] = new()
        {
            PathArguments = true,
            ShortFlags = "efmnqsvz",
            LongFlags = ["--canonicalize", "--canonicalize-existing", "--canonicalize-missing", "--no-newline", "--quiet", "--silent", "--verbose", "--zero"],
        },

        // string commands: the other words are text, nothing is opened
        ["pwd"] = new() { ShortFlags = "LP" },
        ["whoami"] = new(),
        ["true"] = new(),
        ["false"] = new(),
        ["echo"] = new() { ShortFlags = "eEn" },
        ["printf"] = new(), // `printf -v NAME` assigns a shell variable (bash 5 evaluates a subscript in NAME): no option at all
        ["uname"] = new() { ShortFlags = "amnoprsv", LongFlags = ["--all", "--kernel-name", "--nodename", "--kernel-release", "--kernel-version", "--machine", "--processor", "--operating-system"] },
        ["id"] = new() { ShortFlags = "GPgnpru" },
        ["which"] = new() { ShortFlags = "as" },
        ["basename"] = new() { ShortFlags = "az", ValueShortFlags = "s" },
        ["dirname"] = new(),

        // `date -s` sets the clock and a bare positional word (`date 0101120025`) does too: only formats (`+%s`) and these exact flags
        ["date"] = new()
        {
            ExactTokens = ["-u", "--utc", "--universal", "-R", "--rfc-email", "-I", "--iso-8601"],
            PositionalAllowed = static word => word.StartsWith('+'),
        },

        // `hostname NAME` sets the hostname: flags only, no positional word
        ["hostname"] = new()
        {
            ExactTokens = ["-s", "-f", "-i", "-I", "-A", "-d", "-y", "--short", "--fqdn", "--ip-address", "--domain"],
            PositionalAllowed = static _ => false,
        },
    };

    /// <summary>
    /// True when every word of <paramref name="args"/> that starts with <c>-</c> is an option <paramref name="spec"/> lists (see
    /// <see cref="ReadOnlyCommandSpec"/>), and every other word is acceptable as the command's positional word. The workspace check of path words is separate.
    /// </summary>
    internal static bool OptionsAreReadOnly(ReadOnlyCommandSpec spec, IReadOnlyList<string> args)
    {
        var endOfOptions = false;
        foreach (var arg in args)
        {
            if (!endOfOptions && arg.Length > 1 && arg[0] == '-')
            {
                if (arg == "--")
                {
                    endOfOptions = true;
                    continue;
                }

                if (!IsListedOption(spec, arg))
                {
                    return false;
                }

                continue;
            }

            // a plain word (also `-` alone and everything after `--`)
            if (spec.PositionalAllowed is { } positional && !positional(arg))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsListedOption(ReadOnlyCommandSpec spec, string arg)
    {
        if (spec.ExactTokens.Contains(arg, StringComparer.Ordinal))
        {
            return true;
        }

        if (arg.StartsWith("--", StringComparison.Ordinal))
        {
            return spec.LongFlags.Contains(arg, StringComparer.Ordinal);
        }

        var letters = arg.AsSpan(1);

        // `-5`, `-n5`, `-c10`: a count attached to the option
        if (spec.AttachedCount)
        {
            if (letters.IndexOfAnyExceptInRange('0', '9') < 0)
            {
                return true;
            }

            if (spec.ValueShortFlags.Contains(letters[0]) && letters.Length > 1 && letters[1..].IndexOfAnyExceptInRange('0', '9') < 0)
            {
                return true;
            }
        }

        // a cluster of boolean letters, optionally ending in an option whose value is the next word
        for (var i = 0; i < letters.Length; i++)
        {
            var c = letters[i];
            if (spec.ShortFlags.Contains(c))
            {
                continue;
            }

            if (i == letters.Length - 1 && spec.ValueShortFlags.Contains(c))
            {
                continue;
            }

            return false;
        }

        return true;
    }
}
