namespace BeanCode.Harness.Core.Genai;

/// <summary>Finish-reason strings (<c>core/genai-compat.ts:16-30</c>, plus the genai enum's unspecified value).</summary>
public static class FinishReason
{
    public const string STOP = "STOP";
    public const string MAX_TOKENS = "MAX_TOKENS";
    // Content-filter family: the quiet-completion gate in LlmChat must keep all of these fatal.
    public const string SAFETY = "SAFETY";
    public const string RECITATION = "RECITATION";
    public const string BLOCKLIST = "BLOCKLIST";
    public const string PROHIBITED_CONTENT = "PROHIBITED_CONTENT";
    public const string SPII = "SPII";
    public const string IMAGE_SAFETY = "IMAGE_SAFETY";
    public const string IMAGE_RECITATION = "IMAGE_RECITATION";
    public const string IMAGE_PROHIBITED_CONTENT = "IMAGE_PROHIBITED_CONTENT";
    public const string IMAGE_OTHER = "IMAGE_OTHER";
    public const string FINISH_REASON_UNSPECIFIED = "FINISH_REASON_UNSPECIFIED";
}
