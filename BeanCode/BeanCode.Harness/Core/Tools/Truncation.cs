using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BeanCode.Harness.Core.Diagnostics;
using BeanCode.Harness.Core.Genai;

namespace BeanCode.Harness.Core.Tools;

/// <summary>Per-call limits of <see cref="Truncation.TruncateToolOutputAsync"/>; unset members fall back to the config.</summary>
public sealed record TruncationLimits
{
    /// <summary>Characters above which the output is truncated (may be <see cref="double.PositiveInfinity"/>).</summary>
    public double? Threshold { get; init; }

    /// <summary>Line cap (<see cref="double.PositiveInfinity"/> for none: per-tool char budgets pass it).</summary>
    public double? Lines { get; init; }

    public TruncateKeep? Keep { get; init; }

    /// <summary>Characters of the preview; defaults to the threshold.</summary>
    public double? PreviewChars { get; init; }
}

/// <summary>A (possibly truncated) text and the file holding the full output, when one was saved.</summary>
public sealed record TruncationResult(string Content, string? OutputFile = null);

/// <summary>The result of <see cref="Truncation.TruncateLlmContentAsync"/>.</summary>
public sealed record TruncationLlmResult(PartListUnion Content, string? OutputFile = null);

/// <summary>The result of <see cref="Truncation.PersistAndTruncateToolResultAsync"/> (<c>PersistResult</c>).</summary>
public sealed record PersistResult(string Content, string? OutputFile, long BytesWritten);

/// <summary>
/// Truncation and persistence of oversized tool output (<c>tools/truncation.ts</c>, plan D-30): the full text goes to a file
/// (owner-only), the model sees a bounded preview plus where the rest is and how to page it in with <c>read_file</c>.
/// </summary>
/// <remarks>
/// Untrusted text rules (T-18): the preview escapes <c>&lt;persisted-output&gt;</c> and <c>&lt;system-reminder&gt;</c> tags so tool
/// output cannot forge the envelope. Budgets: a file above <see cref="MaxFileSizeBytes"/> is never persisted and the session may
/// persist at most <see cref="MaxSessionBytes"/>; the session counter lives on <see cref="HarnessConfig"/> and is reserved
/// atomically BEFORE the write and given back on failure (T-03). All file writes are best effort; a failure degrades to a
/// bounded preview that says so, never to the oversized original.
/// </remarks>
public static partial class Truncation
{
    private static readonly DebugLogger Logger = DebugLogger.Create("TRUNCATION");

    public const int PreviewSizeChars = 2000;

    public const long MaxFileSizeBytes = 50L * 1024 * 1024;

    public const long MaxSessionBytes = 500L * 1024 * 1024;

    /// <summary>Label of the line carrying the sha256 of the FULL pre-truncation output (loop guards fingerprint by it, issue #9450).</summary>
    public const string FullOutputDigestLabel = "Full output sha256: ";

    /// <summary>Stable prefix of every truncated output: the idempotency sentinel (nested headers and duplicate files are avoided).</summary>
    public const string ToolOutputTruncatedPrefix = "Tool output was too large and has been truncated";

    /// <summary>The scheduler's combined (second) pass re-bounds metadata only above this multiple of the applicable budget.</summary>
    public const int CombinedPassToleranceFactor = 2;

    /// <summary>Slack for the token-aware fallback that keeps the original when the wrapped form is not smaller.</summary>
    public const int TruncationFallbackEnvelopeSlack = 500;

    private const string Separator = "\n\n---\n... [CONTENT TRUNCATED] ...\n---\n\n";
    private const string Ellipsis = "...";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    [GeneratedRegex(@"</?persisted-output>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex PersistedOutputTag();

    [GeneratedRegex(@"</?system-reminder>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 500)]
    private static partial Regex SystemReminderTag();

    // ---- truncateAndSaveToFile --------------------------------------------------------------------------------------------

    /// <summary>
    /// Truncates large output and saves the full content to a file under <paramref name="projectTempDir"/> (the shell tool's
    /// path). Within <paramref name="threshold"/> characters and <paramref name="truncateLines"/> lines the content comes back
    /// unchanged. Otherwise the head/tail preview (<paramref name="keep"/> decides the split: both = a fifth head + the rest
    /// tail, head, tail; at most <paramref name="previewChars"/> characters, the separator charged to it) is wrapped with a
    /// pointer to the saved file. When the wrapped form would not be smaller than the original the original is returned.
    /// </summary>
    public static async Task<TruncationResult> TruncateAndSaveToFileAsync(
        string content,
        string fileName,
        string? projectTempDir,
        double threshold,
        double truncateLines,
        TruncateKeep keep = TruncateKeep.Both,
        double? previewChars = null,
        bool exclusive = false,
        HarnessConfig? persistenceConfig = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(fileName);

        // Fast path: no line cap applies (per-tool char budgets pass an infinite one) and the content is within the char threshold.
        if (content.Length <= threshold && double.IsInfinity(truncateLines))
        {
            return new TruncationResult(content);
        }

        var lines = content.Split('\n');
        if (content.Length <= threshold && lines.Length <= truncateLines)
        {
            return new TruncationResult(content);
        }

        var effectiveLines = (int)Math.Min(truncateLines, lines.Length);
        int headCount;
        int tailCount;
        if (keep == TruncateKeep.Head)
        {
            headCount = effectiveLines;
            tailCount = 0;
        }
        else if (keep == TruncateKeep.Tail)
        {
            headCount = 0;
            tailCount = effectiveLines;
        }
        else
        {
            headCount = Math.Max(effectiveLines / 5, 1);
            tailCount = effectiveLines - headCount;
        }

        var previewBudget = Math.Max(0, previewChars ?? threshold);

        // The separator sits between (or beside) the head and tail, so it comes out of the budget instead of being added on top.
        // Below its own length there is no room to say anything and still show content, so it is dropped there.
        var sep = previewBudget > Separator.Length ? Separator : string.Empty;
        var contentBudget = previewBudget - sep.Length;
        var headBudget = keep == TruncateKeep.Head ? contentBudget : keep == TruncateKeep.Tail ? 0 : Math.Floor(contentBudget / 5);

        var beginning = new List<string>();
        double headChars = 0;
        for (var i = 0; i < Math.Min(headCount, lines.Length); i++)
        {
            var remaining = headBudget - headChars;
            if (remaining <= 0)
            {
                break;
            }

            if (lines[i].Length + 1 > remaining)
            {
                // The ellipsis has to fit inside `remaining` too.
                if (remaining >= Ellipsis.Length)
                {
                    var sliceLen = (int)(remaining - Ellipsis.Length);
                    beginning.Add(lines[i][..sliceLen] + Ellipsis);
                }

                headChars = headBudget;
                break;
            }

            beginning.Add(lines[i]);
            headChars += lines[i].Length + 1;
        }

        var tailBudget = keep == TruncateKeep.Head ? 0 : Math.Max(contentBudget - headChars, 0);
        var end = new List<string>();
        double tailChars = 0;
        var tailStart = Math.Max(lines.Length - tailCount, beginning.Count);
        for (var i = lines.Length - 1; i >= tailStart; i--)
        {
            var remaining = tailBudget - tailChars;
            if (remaining <= 0)
            {
                break;
            }

            if (lines[i].Length + 1 > remaining)
            {
                if (remaining >= Ellipsis.Length)
                {
                    var sliceLen = (int)(remaining - Ellipsis.Length);
                    // sliceLen == 0 means no budget for any tail characters (the JS slice(-0) pitfall: a zero length must give "").
                    end.Insert(0, Ellipsis + (sliceLen > 0 ? lines[i][^sliceLen..] : string.Empty));
                }

                tailChars = tailBudget;
                break;
            }

            end.Insert(0, lines[i]);
            tailChars += lines[i].Length + 1;
        }

        // Compose by direction: head-only ends with the separator (content removed after), tail-only starts with it.
        var truncatedContent = keep == TruncateKeep.Head
            ? string.Join('\n', beginning) + sep
            : keep == TruncateKeep.Tail
                ? sep + string.Join('\n', end)
                : string.Join('\n', beginning) + sep + string.Join('\n', end);

        // Sanitize the file name to prevent path traversal.
        var safeFileName = $"{BaseName(fileName)}.output";
        var outputFile = projectTempDir is null ? null : Path.Combine(projectTempDir, safeFileName);

        var recoveryHint = lines.Length == 1
            ? $"Page in with {ToolNames.READ_FILE} using the absolute file_path above, offset (zero-based line) and limit (line count). This is a single-line payload: line offsets cannot reach its middle; use a byte-range shell read or parse/query the saved JSON file."
            : $"Page in with {ToolNames.READ_FILE} using the absolute file_path above, offset (zero-based line) and limit (line count).";
        // Below the separator's own length no marker is emitted; the description must not claim one it did not write.
        var removalNote = sep.Length > 0 ? " The marker '... [CONTENT TRUNCATED] ...' indicates where content was removed." : string.Empty;
        var truncationDescription =
            $"The truncated output below shows {(keep == TruncateKeep.Head ? "the beginning" : keep == TruncateKeep.Tail ? "the end" : "the beginning and end")} of the content.{removalNote}";
        // TODO(port): S-48 structuredPreview (JSON sample of the payload) in the truncated envelope — skipped because a plain head/tail preview is sufficient

        var fullOutputDigest = Sha256Hex(content);

        // One envelope shape for every bounded body: the sentinel LEADS it, because downstream guards recognise an already-truncated
        // result by startsWith. A skipped body must not claim a file.
        string Envelope(string header, string? hint, string description, string preview) =>
            $"{ToolOutputTruncatedPrefix}.\n{header}\nTotal characters: {content.Length}; total lines: {lines.Length}.\n{FullOutputDigestLabel}{fullOutputDigest}\n"
            + (hint is not null ? hint + "\n" : string.Empty)
            + $"{description}\n\nTruncated part of the output:\n{preview}";

        var wrappedMessage = Envelope($"The full output has been saved to: {outputFile}", recoveryHint, truncationDescription, truncatedContent);

        // Token-aware fallback: if the wrapped output is not actually smaller than the original, truncating wastes effort and
        // loses recoverability for no benefit — keep the original untouched.
        if (wrappedMessage.Length >= content.Length)
        {
            return new TruncationResult(content);
        }

        var byteSize = Encoding.UTF8.GetByteCount(content);
        // Two different reasons can skip the spill and the note must say which.
        var tooLarge = byteSize > MaxFileSizeBytes;
        var reserved = false;
        if (persistenceConfig is not null)
        {
            if (tooLarge || !persistenceConfig.TryReserveToolResultBytes(byteSize, MaxSessionBytes))
            {
                var skipReason = tooLarge
                    ? $"file exceeds the {MaxFileSizeBytes} byte persistence limit"
                    : "session disk budget exhausted";
                return new TruncationResult(Envelope($"[Note: Full output could not be saved: {skipReason}]", null, truncationDescription, truncatedContent));
            }

            reserved = true;
        }

        try
        {
            if (outputFile is null || projectTempDir is null)
            {
                throw new IOException("No project temp directory is configured.");
            }

            Directory.CreateDirectory(projectTempDir);
            // TODO(port): S-37 container execution environments (getExecutionEnvironment().outputDirectory, shared-output exclusive writes) — skipped because sandbox/container execution is out of scope
            await WriteOwnerOnlyNewFileAsync(outputFile, content, cancellationToken).ConfigureAwait(false);
            return new TruncationResult(wrappedMessage, outputFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            if (reserved)
            {
                persistenceConfig!.ReleaseToolResultBytes(byteSize);
            }

            Logger.Warn($"Failed to save truncated output to {outputFile}: {e.Message}");
            // The same envelope as every other bounded body: a write failure must not be the one return that skips the sentinel.
            return new TruncationResult(Envelope("[Note: Could not save full output to file]", null, truncationDescription, truncatedContent));
        }
    }

    // ---- truncateToolOutput -----------------------------------------------------------------------------------------------

    /// <summary>
    /// High-level helper: reads the thresholds from the config (overridable per call by <paramref name="limits"/>), truncates if
    /// needed and saves the full output to the project temp directory under <c>&lt;tool&gt;_&lt;random hex&gt;.output</c>.
    /// </summary>
    public static Task<TruncationResult> TruncateToolOutputAsync(
        HarnessConfig config,
        string toolName,
        string content,
        TruncationLimits? limits = null,
        string? promptId = null,
        string? callId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(content);

        // Per-call limits override the global thresholds (per-tool budgets, the combined second pass).
        var threshold = limits?.Threshold ?? config.TruncateToolOutputThreshold;
        var lines = limits?.Lines ?? config.TruncateToolOutputLines;
        var keep = limits?.Keep ?? TruncateKeep.Both;
        var previewChars = limits?.PreviewChars ?? threshold;

        if (threshold <= 0 || lines <= 0)
        {
            return Task.FromResult(new TruncationResult(content));
        }

        // Fast path: a char-only budget with content within the threshold has nothing to spill.
        if (content.Length <= threshold && double.IsInfinity(lines))
        {
            return Task.FromResult(new TruncationResult(content));
        }

        // TODO(port): S-65 size/truncation telemetry events (logToolResultSize, logToolOutputTruncated) — skipped because telemetry is a non-goal
        var fileName = $"{toolName}_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";
        return TruncateAndSaveToFileAsync(content, fileName, config.ProjectTempDir, threshold, lines, keep, previewChars, exclusive: false, config, cancellationToken);
    }

    // ---- truncateLlmContent -----------------------------------------------------------------------------------------------

    /// <summary>
    /// Unified truncation entry for the tool scheduler. A string is truncated directly; a part list has its text parts merged and
    /// truncated while the other parts (media, calls, responses) are preserved verbatim; empty output becomes
    /// <c>(&lt;tool&gt; completed with no output)</c>; already-truncated content passes through unchanged (idempotent: only a text
    /// that STARTS with the sentinel counts, so output that merely quotes the phrase cannot bypass the budget).
    /// </summary>
    public static async Task<TruncationLlmResult> TruncateLlmContentAsync(
        HarnessConfig config,
        string toolName,
        PartListUnion content,
        TruncationLimits? limits = null,
        string? promptId = null,
        string? callId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (content.Text is { } text)
        {
            if (JsCompatTrim(text).Length == 0)
            {
                return new TruncationLlmResult($"({toolName} completed with no output)");
            }

            if (text.StartsWith(ToolOutputTruncatedPrefix, StringComparison.Ordinal))
            {
                return new TruncationLlmResult(content);
            }

            var truncated = await TruncateToolOutputAsync(config, toolName, text, limits, promptId, callId, cancellationToken).ConfigureAwait(false);
            return new TruncationLlmResult(truncated.Content, truncated.OutputFile);
        }

        var parts = content.ToParts();
        var textParts = parts.Where(p => p.Text is not null).ToList();
        var mediaParts = parts.Where(p => p.Text is null).ToList();
        var combined = string.Join('\n', textParts.Select(p => p.Text));

        if (JsCompatTrim(combined).Length == 0 && mediaParts.Count == 0)
        {
            return new TruncationLlmResult($"({toolName} completed with no output)");
        }

        if (textParts.Any(p => p.Text!.StartsWith(ToolOutputTruncatedPrefix, StringComparison.Ordinal)))
        {
            return new TruncationLlmResult(content);
        }

        var result = await TruncateToolOutputAsync(config, toolName, combined, limits, promptId, callId, cancellationToken).ConfigureAwait(false);

        // Unchanged (within budget or token-aware fallback): leave the original parts untouched so structure and order are preserved.
        // Compare content, not the output file, so a truncated-but-unsaved result still bounds the output.
        if (string.Equals(result.Content, combined, StringComparison.Ordinal))
        {
            return new TruncationLlmResult(content);
        }

        List<Part> collapsed = [new Part { Text = result.Content }, .. mediaParts];
        return new TruncationLlmResult(PartListUnion.From(collapsed), result.OutputFile);
    }

    private static string JsCompatTrim(string value) => Utils.JsCompat.Trim(value);

    /// <summary>
    /// True when the text already went through truncation: it carries the cut marker, is a persisted-output stub, or leads with the
    /// sentinel (a sentinel-led envelope may carry no marker).
    /// </summary>
    public static bool IsAlreadyTruncated(string content) =>
        content.Contains("... [CONTENT TRUNCATED] ...", StringComparison.Ordinal)
        || content.StartsWith("<persisted-output>", StringComparison.Ordinal)
        || content.StartsWith(ToolOutputTruncatedPrefix, StringComparison.Ordinal);

    // ---- persistence ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The first <see cref="PreviewSizeChars"/> characters of the content, cut at the last newline with <c>\n...</c> appended, with
    /// the tags that could reshape the model-visible structure escaped.
    /// </summary>
    public static string GeneratePreview(string content)
    {
        string text;
        if (content.Length <= PreviewSizeChars)
        {
            text = content;
        }
        else
        {
            var slice = content[..PreviewSizeChars];
            var lastNewline = slice.LastIndexOf('\n');
            text = (lastNewline > 0 ? slice[..lastNewline] : slice) + "\n...";
        }

        return EscapeTags(text);
    }

    private static string EscapeTags(string text)
    {
        try
        {
            text = PersistedOutputTag().Replace(text, static m => "&lt;" + m.Value[1..^1] + "&gt;");
            return SystemReminderTag().Replace(text, static m => "&lt;" + m.Value[1..^1] + "&gt;");
        }
        catch (RegexMatchTimeoutException)
        {
            // Fail closed: if the tags cannot be located, neutralise every angle bracket.
            return text.Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// <c>normalizeToolResultCallId</c>: the file-name part of a call id (separators and everything before them dropped, NUL replaced
    /// by <c>_</c>); <c>null</c> for an id that cannot name a file (<c>""</c>, <c>.</c>, <c>..</c>).
    /// </summary>
    public static string? NormalizeToolResultCallId(string callId)
    {
        var safe = BaseName(callId).Replace('\0', '_');
        return safe.Length == 0 || safe is "." or ".." ? null : safe;
    }

    /// <summary>
    /// Persists a large tool result as <c>&lt;callId&gt;.txt</c> under <see cref="HarnessConfig.ToolResultsDir"/> (owner-only, atomic)
    /// and returns the <c>&lt;persisted-output&gt;</c> stub the model sees: size, digest, line count, how to page it in and a
    /// preview. A result above <see cref="MaxFileSizeBytes"/>, a session over <see cref="MaxSessionBytes"/>, an unusable call id and
    /// an unwritable directory each produce a stub that says why nothing was saved; a write failure first tries the
    /// <c>truncateAndSaveToFile</c> fallback.
    /// </summary>
    public static async Task<PersistResult> PersistAndTruncateToolResultAsync(
        string callId,
        string toolName,
        string content,
        HarnessConfig config,
        string? promptId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callId);
        ArgumentNullException.ThrowIfNull(toolName);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(config);

        // TODO(port): S-65 persisted-result telemetry event (logToolResultPersisted) — skipped because telemetry is a non-goal
        var byteSize = Encoding.UTF8.GetByteCount(content);

        // Hard size cap: the content is already in memory, only the disk persistence is skipped.
        if (byteSize > MaxFileSizeBytes)
        {
            Logger.Warn($"Tool result for {toolName} exceeds {MaxFileSizeBytes} bytes ({byteSize}), skipping disk persistence");
            return new PersistResult(BuildStub(content, byteSize, "(file too large to persist)"), null, 0);
        }

        // Session budget: reserve the bytes BEFORE the async write so parallel tool calls cannot all pass the check at once.
        if (!config.TryReserveToolResultBytes(byteSize, MaxSessionBytes))
        {
            Logger.Warn($"Session tool result budget exhausted ({config.ToolResultBytesWritten} + {byteSize} > {MaxSessionBytes}), skipping disk persistence");
            return new PersistResult(BuildStub(content, byteSize, "(session disk budget exhausted)"), null, 0);
        }

        var safeCallId = NormalizeToolResultCallId(callId);
        if (safeCallId is null)
        {
            Logger.Warn($"Invalid callId for disk persistence: {callId}");
            config.ReleaseToolResultBytes(byteSize);
            return new PersistResult(BuildStub(content, byteSize, "(invalid callId)"), null, 0);
        }

        try
        {
            var toolResultsDir = config.ToolResultsDir ?? throw new IOException("No tool results directory is configured.");
            var outputFile = Path.Combine(toolResultsDir, $"{safeCallId}.txt");
            Directory.CreateDirectory(toolResultsDir);
            // Atomic: a temp file in the same directory, owner-only, renamed over the target (a symlink at the target is replaced,
            // never followed).
            await WriteOwnerOnlyAtomicAsync(outputFile, content, cancellationToken).ConfigureAwait(false);
            return new PersistResult(BuildStub(content, byteSize, outputFile), outputFile, byteSize);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Logger.Warn($"Failed to persist tool result: {e.Message}");
            try
            {
                var fallback = await TruncateAndSaveToFileAsync(
                    content,
                    $"{toolName}_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}",
                    config.ProjectTempDir,
                    config.TruncateToolOutputThreshold,
                    config.TruncateToolOutputLines,
                    TruncateKeep.Both,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (fallback.OutputFile is not null)
                {
                    return new PersistResult(fallback.Content, fallback.OutputFile, byteSize);
                }

                config.ReleaseToolResultBytes(byteSize);
                return new PersistResult(fallback.Content, null, 0);
            }
            catch (Exception fallbackError) when (fallbackError is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                config.ReleaseToolResultBytes(byteSize);
                Logger.Warn($"Fallback truncation also failed: {fallbackError.Message}");
                return new PersistResult(BuildStub(content, byteSize, "(disk persistence unavailable)"), null, 0);
            }
        }
    }

    /// <summary>The <c>buildStub</c> text (<c>truncation.ts:785-821</c>): a <c>&lt;persisted-output&gt;</c> block when the file was written, a plain note otherwise.</summary>
    internal static string BuildStub(string content, long byteSize, string filePathOrNote)
    {
        // Math.round semantics (half rounds up), not banker's rounding.
        var sizeKb = (long)Math.Floor((byteSize / 1024.0) + 0.5);
        var isFilePath = Path.IsPathRooted(filePathOrNote);
        var preview = GeneratePreview(content);
        var fullDigest = Sha256Hex(content);
        var lineCount = CountLines(content);

        if (isFilePath)
        {
            var hint = content.Contains('\n', StringComparison.Ordinal)
                ? $"Page in with {ToolNames.READ_FILE} using the absolute file_path above, offset (zero-based line) and limit (line count)."
                : $"Page in with {ToolNames.READ_FILE} using the absolute file_path above, offset (zero-based line) and limit (line count). This is a single-line payload: line offsets cannot reach its middle; use a byte-range shell read or parse/query the saved JSON file.";
            return $"<persisted-output>\nOutput too large ({sizeKb} KB). Full output saved to: {filePathOrNote}\n{FullOutputDigestLabel}{fullDigest}\n"
                + $"Total characters: {content.Length}; total lines: {lineCount}.\nNote: this file may be cleaned up after 24 hours.\n{hint}\n\n"
                + $"Preview (up to {PreviewSizeChars} chars):\n{preview}\n</persisted-output>";
        }

        return $"Output too large ({sizeKb} KB). {filePathOrNote}\n{FullOutputDigestLabel}{fullDigest}\n"
            + $"Total characters: {content.Length}; total lines: {lineCount}.\n\nPreview (up to {PreviewSizeChars} chars):\n{preview}";
    }

    /// <summary>Counts lines without materialising a line array (the payloads that reach here are exactly the huge ones).</summary>
    private static int CountLines(string content)
    {
        var count = 1;
        for (var index = content.IndexOf('\n', StringComparison.Ordinal); index != -1; index = content.IndexOf('\n', index + 1))
        {
            count++;
        }

        return count;
    }

    private static string Sha256Hex(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    /// <summary>JS <c>path.basename</c> on POSIX: the part after the last <c>/</c>, trailing separators ignored.</summary>
    private static string BaseName(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }

    // ---- file writes ------------------------------------------------------------------------------------------------------

    private static FileStreamOptions OwnerOnly(FileMode mode)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous,
        };
        if (!OperatingSystem.IsWindows())
        {
            // Created with 0600 atomically (not chmod'ed afterwards): tool output can contain secrets.
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return options;
    }

    /// <summary>Creates <paramref name="path"/> (mode 0600) and fails when it already exists: never follows or overwrites an existing entry.</summary>
    private static async Task WriteOwnerOnlyNewFileAsync(string path, string content, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, OwnerOnly(FileMode.CreateNew));
        await stream.WriteAsync(new UTF8Encoding(false).GetBytes(content), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes a temp file next to the target (mode 0600) and renames it over the target.</summary>
    private static async Task WriteOwnerOnlyAtomicAsync(string path, string content, CancellationToken cancellationToken)
    {
        var temp = path + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)) + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp, OwnerOnly(FileMode.CreateNew)))
            {
                await stream.WriteAsync(new UTF8Encoding(false).GetBytes(content), cancellationToken).ConfigureAwait(false);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (IOException)
            {
                // best effort
            }

            throw;
        }
    }
}
