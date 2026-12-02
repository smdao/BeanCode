using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using BeanCode.Harness.Tools;
using Microsoft.Extensions.AI;

namespace BeanCode.Sdk;

public enum NotificationPermission { NotDetermined, Granted, Denied, Unsupported }

/// <summary>Platform features used by tools, implemented by the app with MAUI and iOS APIs.</summary>
public interface IDeviceActions
{
	Task ShowHtmlAsync(string title, string html);

	Task ShareFileAsync(string fullPath, string title);

	bool CanComposeEmail { get; }

	Task ComposeEmailAsync(IReadOnlyList<string> to, string subject, string body, string? attachmentPath);

	Task<NotificationPermission> GetNotificationPermissionAsync();

	Task<NotificationPermission> RequestNotificationPermissionAsync();

	/// <summary>Shows a local notification at <paramref name="at"/> (local time), or right away when null.</summary>
	Task ScheduleNotificationAsync(string id, string title, string body, DateTime? at);

	/// <summary>Cancels a notification scheduled with <see cref="ScheduleNotificationAsync"/>.</summary>
	void CancelNotification(string id);

	/// <summary>Returns the text of every page of a PDF file.</summary>
	IReadOnlyList<string> ExtractPdfPages(string fullPath);

	/// <summary>Reads the text in an image file with the on-device text recognizer (OCR).</summary>
	Task<string> RecognizeTextAsync(string imagePath, CancellationToken ct);

	/// <summary>Draws one PDF page (zero-based) and reads its text with OCR; for scanned PDFs.</summary>
	Task<string> RecognizePdfPageAsync(string pdfPath, int pageIndex, CancellationToken ct);

	/// <summary>Writes the inputs, one after another, into a new PDF and returns the page count.</summary>
	int MergePdfs(IReadOnlyList<string> inputs, string output);

	/// <summary>Writes the given zero-based pages of a PDF into a new PDF.</summary>
	void SplitPdf(string input, IReadOnlyList<int> pageIndexes, string output);

	/// <summary>Lets the user pick a file; returns a readable local path, or null if they cancel.</summary>
	Task<string?> PickFileAsync(CancellationToken ct);

	/// <summary>A sentence embedding for semantic search, or null when this platform has none.</summary>
	float[]? EmbedText(string text);
}
