using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

/// <summary>
/// The device features of a program with no screen: nothing to show, share or pick, and no PDF or OCR engine.
/// Tools that need one fail with a clear message instead of doing nothing.
/// </summary>
internal sealed class NullDeviceActions : IDeviceActions
{
	static NotSupportedException Unsupported(string what) => new($"{what} is not available in this host.");

	public Task ShowHtmlAsync(string title, string html) => throw Unsupported("Showing a page");

	public Task ShareFileAsync(string fullPath, string title) => throw Unsupported("Sharing a file");

	public bool CanComposeEmail => false;

	public Task ComposeEmailAsync(IReadOnlyList<string> to, string subject, string body, string? attachmentPath) => throw Unsupported("Composing an email");

	public Task<NotificationPermission> GetNotificationPermissionAsync() => Task.FromResult(NotificationPermission.Unsupported);

	public Task<NotificationPermission> RequestNotificationPermissionAsync() => Task.FromResult(NotificationPermission.Unsupported);

	public Task ScheduleNotificationAsync(string id, string title, string body, DateTime? at) => throw Unsupported("Notifications");

	public void CancelNotification(string id)
	{
	}

	public IReadOnlyList<string> ExtractPdfPages(string fullPath) => throw Unsupported("Reading a PDF");

	public Task<string> RecognizeTextAsync(string imagePath, CancellationToken ct) => throw Unsupported("Reading text in an image");

	public Task<string> RecognizePdfPageAsync(string pdfPath, int pageIndex, CancellationToken ct) => throw Unsupported("Reading a scanned PDF");

	public int MergePdfs(IReadOnlyList<string> inputs, string output) => throw Unsupported("Merging PDFs");

	public void SplitPdf(string input, IReadOnlyList<int> pageIndexes, string output) => throw Unsupported("Splitting a PDF");

	public Task<string?> PickFileAsync(CancellationToken ct) => Task.FromResult<string?>(null);

	public float[]? EmbedText(string text) => null;
}
