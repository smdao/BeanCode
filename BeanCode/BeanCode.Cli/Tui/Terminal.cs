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

    /// <summary>The terminal's background color, as it answered when <see cref="Start"/> asked (OSC 11); null when it did not answer.</summary>
    Rgb? Background => null;

    /// <summary>Raised on the reader's thread for each key or paste.</summary>
    event Action<Key>? KeyPressed;

    /// <summary>Raised when the window size changes.</summary>
    event Action? Resized;

    /// <summary>Sets raw mode again, in case a child process that shared the terminal left it changed.</summary>
    void Reassert();

    /// <summary>
    /// Hands the terminal to another program (an editor) until it exits: keys are not read meanwhile, the normal terminal settings are back, and raw
    /// mode returns afterwards. Returns the program's exit code, or null when it could not start.
    /// </summary>
    int? RunExternal(System.Diagnostics.ProcessStartInfo program);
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
/// The terminal's answers to the questions <see cref="UnixTerminal"/> asks at start: the background color (OSC 11, ended by BEL or ST) and the
/// device attributes (DA1, <c>ESC [ ? … c</c>), which every terminal sends and which come last. <see cref="Rest"/> is what was read besides them.
/// </summary>
internal readonly record struct TerminalAnswers(Rgb? Background, bool Done, string Rest)
{
    public static readonly TerminalAnswers Empty = new(null, false, "");

    static readonly System.Text.RegularExpressions.Regex Osc11 = new(@"\x1b\]11;([^\x07\x1b]*)(?:\x07|\x1b\\)");
    static readonly System.Text.RegularExpressions.Regex Da1 = new(@"\x1b\[\?[0-9;]*c");

    public static TerminalAnswers Read(string text)
    {
        Rgb? background = null;
        var color = Osc11.Match(text);
        if (color.Success)
        {
            background = Theme.ParseColor(color.Groups[1].Value);
            text = text.Remove(color.Index, color.Length);
        }
        var attributes = Da1.Match(text);
        if (attributes.Success)
            text = text.Remove(attributes.Index, attributes.Length);
        return new TerminalAnswers(background, attributes.Success, text);
    }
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

    [StructLayout(LayoutKind.Sequential)]
    struct PollFd
    {
        public int Fd;
        public short Events;
        public short Revents;
    }

    [DllImport("libc", SetLastError = true)]
    static extern int poll([In, Out] PollFd[] fds, uint count, int timeoutMs);

    const short PollIn = 1;

    // While another program owns the terminal the reader stops reading, so the keys go to that program.
    volatile bool _paused;
    readonly ManualResetEventSlim _readerParked = new(false);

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
        Background = AskBackground();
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

    public Rgb? Background { get; private set; }

    /// <summary>
    /// Asks the terminal for its background color (OSC 11), followed by a request every terminal answers (DA1), and reads until that answer
    /// comes or a quarter of a second passes: a terminal that does not know OSC 11 answers DA1 alone, so nobody waits for it. Whatever else
    /// arrives meanwhile (keys typed early) is kept for the key reader.
    /// </summary>
    Rgb? AskBackground()
    {
        Write("\x1b]11;?\x1b\\\x1b[c");
        using var input = new FileStream(new SafeFileHandle(StdIn, ownsHandle: false), FileAccess.Read, 1);
        var fds = new[] { new PollFd { Fd = StdIn, Events = PollIn } };
        var received = new StringBuilder();
        var buffer = new byte[512];
        var decoder = new UTF8Encoding(false).GetDecoder();
        var deadline = Environment.TickCount64 + 250;
        var answer = TerminalAnswers.Empty;
        while (true)
        {
            var left = (int)(deadline - Environment.TickCount64);
            if (left <= 0)
                break;
            fds[0].Revents = 0;
            var ready = poll(fds, 1, left);
            if (ready < 0 && Marshal.GetLastPInvokeError() == 4)
                continue;
            if (ready <= 0)
                break;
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
            var chars = new char[decoder.GetCharCount(buffer, 0, n)];
            decoder.GetChars(buffer, 0, n, chars, 0);
            received.Append(chars);
            answer = TerminalAnswers.Read(received.ToString());
            if (answer.Done)
                break;
        }
        _early = answer.Rest;
        return answer.Background;
    }

    // Bytes read while asking for the background that were not the terminal's answers: keys typed early, fed to the parser first.
    string _early = "";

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
        var fds = new[] { new PollFd { Fd = StdIn, Events = PollIn } };
        if (_early.Length > 0)
        {
            List<Key> early;
            lock (_gate)
            {
                early = _parser.Feed(_early);
                _escapeTimer?.Change(_parser.HasPending ? 40 : Timeout.Infinite, Timeout.Infinite);
            }
            _early = "";
            foreach (var key in early)
                KeyPressed?.Invoke(key);
        }
        while (!_disposed)
        {
            if (_paused)
            {
                _readerParked.Set();
                Thread.Sleep(20);
                continue;
            }
            _readerParked.Reset();
            // Wait for input a short while at a time, so a pause is noticed before the next read.
            fds[0].Revents = 0;
            var ready = poll(fds, 1, 50);
            if (ready == 0 || (ready < 0 && Marshal.GetLastPInvokeError() == 4))
                continue;
            if (_paused)
                continue;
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

    public int? RunExternal(ProcessStartInfo program)
    {
        _paused = true;
        // The reader notices within one poll interval.
        _readerParked.Wait(500);
        Write(Terminals.Leave);
        if (_haveOriginal)
            tcsetattr(StdIn, TcsaNow, _original);
        try
        {
            program.UseShellExecute = false;
            using var process = Process.Start(program);
            if (process is null)
                return null;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
        finally
        {
            Reassert();
            Write(Terminals.Enter);
            _paused = false;
        }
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

    // While another program owns the console, keys are left for it.
    volatile bool _paused;

    void ReadLoop()
    {
        while (!_disposed)
        {
            if (_paused || !Console.KeyAvailable)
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

    public int? RunExternal(ProcessStartInfo program)
    {
        _paused = true;
        Thread.Sleep(30);
        Write(Terminals.Leave);
        try
        {
            program.UseShellExecute = false;
            using var process = Process.Start(program);
            if (process is null)
                return null;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
        finally
        {
            Write(Terminals.Enter);
            _paused = false;
        }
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
