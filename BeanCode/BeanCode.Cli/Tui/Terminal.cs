using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BeanCode.Cli.Tui;

/// <summary>The terminal the interface draws on: its size, output, and the keys typed into it.</summary>
internal interface ITerminal : IDisposable
{
    int Width { get; }
    int Height { get; }

    /// <summary>Puts the terminal in raw mode (keys arrive one by one, nothing echoes), turns on bracketed paste and hides the cursor.</summary>
    void Start();

    void Write(string text);

    /// <summary>Raised on the reader's thread for each key or paste.</summary>
    event Action<Key>? KeyPressed;

    /// <summary>Raised when the window size changes.</summary>
    event Action? Resized;

    /// <summary>Sets raw mode again, in case a child process that shared the terminal left it changed.</summary>
    void Reassert();
}

internal static class Terminals
{
    public static ITerminal Create() => OperatingSystem.IsWindows() ? new WindowsTerminal() : new UnixTerminal();

    /// <summary>Bracketed paste on, cursor hidden.</summary>
    public const string Enter = "\x1b[?2004h\x1b[?25l";

    /// <summary>Bracketed paste off, cursor shown, styles reset.</summary>
    public const string Leave = "\x1b[0m\x1b[?2004l\x1b[?25h";
}

/// <summary>
/// macOS and Linux. Raw mode is set with <c>stty</c> once; the terminal settings before and after are kept as opaque <c>termios</c> bytes, so
/// they can be put back with <c>tcsetattr</c> without knowing the struct's layout (it differs between macOS and Linux). Keys are read from
/// file descriptor 0 directly: .NET's own console reader would echo and edit lines.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class UnixTerminal : ITerminal
{
    const int StdIn = 0;
    const int TcsaNow = 0;

    [DllImport("libc", SetLastError = true)]
    static extern int tcgetattr(int fd, byte[] termios);

    [DllImport("libc", SetLastError = true)]
    static extern int tcsetattr(int fd, int optionalActions, byte[] termios);

    readonly byte[] _original = new byte[512];
    readonly byte[] _raw = new byte[512];
    readonly KeyParser _parser = new();
    readonly object _gate = new();
    readonly Stream _out;
    Timer? _escapeTimer;
    PosixSignalRegistration? _winch;
    bool _haveOriginal, _haveRaw, _started, _disposed;

    public UnixTerminal()
    {
        _out = new FileStream(new SafeFileHandle(1, ownsHandle: false), FileAccess.Write, 1);
    }

    public event Action<Key>? KeyPressed;
    public event Action? Resized;

    public int Width => Size().Width;
    public int Height => Size().Height;

    static (int Width, int Height) Size()
    {
        try
        {
            var w = Console.WindowWidth;
            var h = Console.WindowHeight;
            return (w > 0 ? w : 80, h > 0 ? h : 24);
        }
        catch (IOException)
        {
            return (80, 24);
        }
    }

    public void Start()
    {
        // Let .NET read the terminal's size (and record the terminal's normal settings, which it puts back at exit) before raw mode.
        _ = Size();
        _haveOriginal = tcgetattr(StdIn, _original) == 0;
        Stty("-icanon -echo -isig -ixon -icrnl -iexten min 1 time 0");
        _haveRaw = tcgetattr(StdIn, _raw) == 0;
        _started = true;
        Write(Terminals.Enter);
        _escapeTimer = new Timer(_ => FlushEscape(), null, Timeout.Infinite, Timeout.Infinite);
        try
        {
            _winch = PosixSignalRegistration.Create(PosixSignal.SIGWINCH, _ => Resized?.Invoke());
        }
        catch (PlatformNotSupportedException)
        {
        }
        new Thread(ReadLoop) { IsBackground = true, Name = "beancode-keys" }.Start();
    }

    static void Stty(string arguments)
    {
        var psi = new ProcessStartInfo("/bin/sh") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("stty " + arguments + " < /dev/tty");
        using var process = Process.Start(psi);
        process?.WaitForExit(3000);
    }

    void ReadLoop()
    {
        using var input = new FileStream(new SafeFileHandle(StdIn, ownsHandle: false), FileAccess.Read, 1);
        var buffer = new byte[4096];
        while (!_disposed)
        {
            int n;
            try
            {
                n = input.Read(buffer, 0, buffer.Length);
            }
            catch (IOException)
            {
                break;
            }
            if (n <= 0)
                break;
            List<Key> keys;
            lock (_gate)
            {
                keys = _parser.Feed(buffer.AsSpan(0, n));
                _escapeTimer?.Change(_parser.HasPending ? 40 : Timeout.Infinite, Timeout.Infinite);
            }
            foreach (var key in keys)
                KeyPressed?.Invoke(key);
        }
        if (!_disposed)
            KeyPressed?.Invoke(new Key(KeyKind.CtrlD)); // the terminal went away
    }

    void FlushEscape()
    {
        List<Key> keys;
        lock (_gate)
            keys = _parser.Flush();
        foreach (var key in keys)
            KeyPressed?.Invoke(key);
    }

    public void Write(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        lock (_out)
        {
            _out.Write(bytes);
            _out.Flush();
        }
    }

    public void Reassert()
    {
        if (_started && _haveRaw && !_disposed)
            tcsetattr(StdIn, TcsaNow, _raw);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _escapeTimer?.Dispose();
        _winch?.Dispose();
        if (_started)
        {
            Write(Terminals.Leave);
            if (_haveOriginal)
                tcsetattr(StdIn, TcsaNow, _original);
            else
                Stty("sane");
        }
    }
}

/// <summary>Windows: Console.ReadKey with Ctrl+C as input, and virtual-terminal sequences turned on for the output.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class WindowsTerminal : ITerminal
{
    const int StdOutputHandle = -11;
    const uint EnableVirtualTerminalProcessing = 0x0004;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetConsoleMode(IntPtr handle, out uint mode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetConsoleMode(IntPtr handle, uint mode);

    readonly Stream _out = Console.OpenStandardOutput();
    uint _outMode;
    bool _started, _disposed, _treatCtrlC;
    Encoding? _outputEncoding;
    int _lastWidth, _lastHeight;

    public event Action<Key>? KeyPressed;
    public event Action? Resized;

    public int Width => Math.Max(20, Console.WindowWidth);
    public int Height => Math.Max(5, Console.WindowHeight);

    public void Start()
    {
        var handle = GetStdHandle(StdOutputHandle);
        if (GetConsoleMode(handle, out _outMode))
            SetConsoleMode(handle, _outMode | EnableVirtualTerminalProcessing);
        _outputEncoding = Console.OutputEncoding;
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;
        _treatCtrlC = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        _lastWidth = Console.WindowWidth;
        _lastHeight = Console.WindowHeight;
        _started = true;
        Write(Terminals.Enter);
        new Thread(ReadLoop) { IsBackground = true, Name = "beancode-keys" }.Start();
    }

    void ReadLoop()
    {
        while (!_disposed)
        {
            if (!Console.KeyAvailable)
            {
                Thread.Sleep(15);
                if (Console.WindowWidth != _lastWidth || Console.WindowHeight != _lastHeight)
                {
                    _lastWidth = Console.WindowWidth;
                    _lastHeight = Console.WindowHeight;
                    Resized?.Invoke();
                }
                continue;
            }
            var info = Console.ReadKey(intercept: true);
            // A paste arrives as a burst of keys: an Enter followed by more keys is a line break inside it.
            if (info.Key == ConsoleKey.Enter && Console.KeyAvailable)
            {
                var paste = new StringBuilder("\n");
                while (Console.KeyAvailable)
                {
                    var k = Console.ReadKey(intercept: true);
                    paste.Append(k.Key == ConsoleKey.Enter ? '\n' : k.KeyChar);
                }
                KeyPressed?.Invoke(new Key(KeyKind.Paste, paste.ToString()));
                continue;
            }
            KeyPressed?.Invoke(Map(info));
        }
    }

    static Key Map(ConsoleKeyInfo info)
    {
        var ctrl = (info.Modifiers & ConsoleModifiers.Control) != 0;
        var alt = (info.Modifiers & ConsoleModifiers.Alt) != 0;
        var shift = (info.Modifiers & ConsoleModifiers.Shift) != 0;
        switch (info.Key)
        {
            case ConsoleKey.Enter: return new Key(shift || alt || ctrl ? KeyKind.NewLine : KeyKind.Enter);
            case ConsoleKey.Backspace: return new Key(ctrl || alt ? KeyKind.DeleteWordBack : KeyKind.Backspace);
            case ConsoleKey.Delete: return new Key(KeyKind.Delete);
            case ConsoleKey.LeftArrow: return new Key(ctrl || alt ? KeyKind.WordLeft : KeyKind.Left);
            case ConsoleKey.RightArrow: return new Key(ctrl || alt ? KeyKind.WordRight : KeyKind.Right);
            case ConsoleKey.UpArrow: return new Key(KeyKind.Up);
            case ConsoleKey.DownArrow: return new Key(KeyKind.Down);
            case ConsoleKey.Home: return new Key(KeyKind.Home);
            case ConsoleKey.End: return new Key(KeyKind.End);
            case ConsoleKey.PageUp: return new Key(KeyKind.PageUp);
            case ConsoleKey.PageDown: return new Key(KeyKind.PageDown);
            case ConsoleKey.Tab: return new Key(shift ? KeyKind.ShiftTab : KeyKind.Tab);
            case ConsoleKey.Escape: return new Key(KeyKind.Escape);
        }
        if (ctrl)
        {
            return info.Key switch
            {
                ConsoleKey.A => new Key(KeyKind.CtrlA),
                ConsoleKey.C => new Key(KeyKind.CtrlC),
                ConsoleKey.D => new Key(KeyKind.CtrlD),
                ConsoleKey.E => new Key(KeyKind.CtrlE),
                ConsoleKey.K => new Key(KeyKind.CtrlK),
                ConsoleKey.L => new Key(KeyKind.CtrlL),
                ConsoleKey.O => new Key(KeyKind.CtrlO),
                ConsoleKey.R => new Key(KeyKind.CtrlR),
                ConsoleKey.T => new Key(KeyKind.CtrlT),
                ConsoleKey.U => new Key(KeyKind.CtrlU),
                ConsoleKey.W => new Key(KeyKind.CtrlW),
                ConsoleKey.J => new Key(KeyKind.NewLine),
                _ => new Key(KeyKind.Unknown),
            };
        }
        return info.KeyChar >= ' ' ? new Key(KeyKind.Char, info.KeyChar.ToString()) : new Key(KeyKind.Unknown);
    }

    public void Write(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        lock (_out)
        {
            _out.Write(bytes);
            _out.Flush();
        }
    }

    public void Reassert()
    {
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (!_started)
            return;
        Write(Terminals.Leave);
        Console.TreatControlCAsInput = _treatCtrlC;
        if (_outputEncoding is not null)
            Console.OutputEncoding = _outputEncoding;
        SetConsoleMode(GetStdHandle(StdOutputHandle), _outMode);
    }
}
