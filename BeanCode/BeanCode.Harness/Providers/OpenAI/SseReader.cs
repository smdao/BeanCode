using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;

namespace BeanCode.Harness.Providers.OpenAI;

/// <summary>
/// One dispatched server-sent event, or one comment line.
/// </summary>
/// <param name="Event">The <c>event:</c> field of the event (<c>null</c> when absent).</param>
/// <param name="Data">The joined <c>data:</c> lines (multiple lines are joined with <c>\n</c>); empty for a comment.</param>
/// <param name="Id">The last event id seen on the stream (it persists across events, like the SSE <c>lastEventId</c>).</param>
/// <param name="Comment">The text of a comment line (<c>: text</c>, without the colon and one leading space), else <c>null</c>.</param>
public sealed record SseEvent(string? Event, string Data, string? Id, string? Comment = null);

/// <summary>
/// A hand-written server-sent-events reader (plan A-04, D-21) following the WHATWG event-stream rules: lines end with
/// <c>\n</c>, <c>\r\n</c> or <c>\r</c>; an optional leading BOM is dropped; fields <c>data</c>, <c>event</c>, <c>id</c> and
/// <c>retry</c> (the last is accepted and ignored); a line starting with <c>:</c> is a comment and is surfaced at once as
/// an <see cref="SseEvent"/> whose <see cref="SseEvent.Comment"/> is set; a blank line dispatches the pending event; an
/// event still pending when the stream ends is discarded (as the spec and the OpenAI SDK do). <c>[DONE]</c> is just
/// <c>Data == "[DONE]"</c>; the pipeline decides to stop.
/// </summary>
/// <remarks>
/// Resource bound (trap T-19): a single line, and the data accumulated for one event, are capped at
/// <see cref="MaxLineLength"/> characters; exceeding it throws <see cref="InvalidDataException"/>.
/// </remarks>
public static class SseReader
{
    /// <summary>8 MiB of characters.</summary>
    public const int MaxLineLength = 8 * 1024 * 1024;

    private const int ReadBufferSize = 16 * 1024;

    public static async IAsyncEnumerable<SseEvent> ReadAsync(
        Stream body,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(body);

        var parser = new SseParser();
        var decoder = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false).GetDecoder();
        var bytes = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        var chars = ArrayPool<char>.Shared.Rent(ReadBufferSize + 4);
        var events = new List<SseEvent>();
        try
        {
            while (true)
            {
                var read = await body.ReadAsync(bytes.AsMemory(0, ReadBufferSize), cancellationToken).ConfigureAwait(false);
                var final = read == 0;
                var charCount = decoder.GetChars(bytes, 0, read, chars, 0, flush: final);
                parser.Feed(chars.AsSpan(0, charCount), events);
                if (final)
                {
                    parser.EndOfStream(events);
                }

                foreach (var sse in events)
                {
                    yield return sse;
                }

                events.Clear();
                if (final)
                {
                    yield break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
            ArrayPool<char>.Shared.Return(chars);
        }
    }

    /// <summary>Incremental line/event state machine (public to the assembly for tests).</summary>
    internal sealed class SseParser
    {
        private readonly StringBuilder _line = new();
        private readonly StringBuilder _data = new();
        private bool _hasData;
        private string? _eventName;
        private string? _lastEventId;
        private bool _skipLineFeed;
        private bool _atStart = true;

        public void Feed(ReadOnlySpan<char> text, List<SseEvent> output)
        {
            foreach (var c in text)
            {
                if (_atStart)
                {
                    _atStart = false;
                    if (c == '﻿')
                    {
                        continue; // a leading BOM is not part of the first line
                    }
                }

                if (_skipLineFeed)
                {
                    _skipLineFeed = false;
                    if (c == '\n')
                    {
                        continue; // the LF of a CRLF pair
                    }
                }

                if (c == '\n')
                {
                    EndLine(output);
                }
                else if (c == '\r')
                {
                    EndLine(output);
                    _skipLineFeed = true;
                }
                else
                {
                    if (_line.Length >= MaxLineLength)
                    {
                        throw new InvalidDataException($"SSE line exceeds the {MaxLineLength}-character limit.");
                    }

                    _line.Append(c);
                }
            }
        }

        /// <summary>
        /// The stream ended. A final line without a terminator is processed as a field line; an event that is still
        /// pending (no blank line followed) is discarded, as the SSE spec says.
        /// </summary>
        public void EndOfStream(List<SseEvent> output)
        {
            if (_line.Length > 0)
            {
                var line = _line.ToString();
                _line.Clear();
                ProcessLine(line, output);
            }

            _data.Clear();
            _hasData = false;
            _eventName = null;
        }

        private void EndLine(List<SseEvent> output)
        {
            var line = _line.ToString();
            _line.Clear();
            ProcessLine(line, output);
        }

        private void ProcessLine(string line, List<SseEvent> output)
        {
            if (line.Length == 0)
            {
                Dispatch(output);
                return;
            }

            if (line[0] == ':')
            {
                var comment = line.Length > 1 && line[1] == ' ' ? line[2..] : line[1..];
                output.Add(new SseEvent(null, string.Empty, _lastEventId, comment));
                return;
            }

            string field;
            string value;
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0)
            {
                field = line;
                value = string.Empty;
            }
            else
            {
                field = line[..colon];
                value = line[(colon + 1)..];
                if (value.Length > 0 && value[0] == ' ')
                {
                    value = value[1..];
                }
            }

            switch (field)
            {
                case "data":
                    if (_data.Length + value.Length + 1 > MaxLineLength)
                    {
                        throw new InvalidDataException($"SSE event data exceeds the {MaxLineLength}-character limit.");
                    }

                    _data.Append(value).Append('\n');
                    _hasData = true;
                    break;
                case "event":
                    _eventName = value.Length == 0 ? null : value;
                    break;
                case "id":
                    if (!value.Contains('\0', StringComparison.Ordinal))
                    {
                        _lastEventId = value;
                    }

                    break;
                default:
                    // `retry` and unknown fields are ignored.
                    break;
            }
        }

        private void Dispatch(List<SseEvent> output)
        {
            if (!_hasData)
            {
                _eventName = null;
                return;
            }

            if (_data.Length > 0 && _data[^1] == '\n')
            {
                _data.Length--;
            }

            output.Add(new SseEvent(_eventName, _data.ToString(), _lastEventId));
            _data.Clear();
            _hasData = false;
            _eventName = null;
        }
    }
}
