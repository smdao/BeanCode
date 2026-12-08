using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using System.Globalization;
using System.Net;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

internal static class DeviceTools
{
	static readonly string[] ReminderFormats = ["yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm:ss", "HH:mm"];

	public static AIFunction CreateShowHtml(AgentRun run, ToolServices services) => new ToolFunction(
		"show_html",
		"Show a formatted page to the user inside the app: pass HTML (tables, lists, simple charts) or the path of an .html file in the workspace.",
		"""
		{"type":"object","properties":{
		 "title":{"type":"string"},
		 "html":{"type":"string","description":"HTML body or full document"},
		 "path":{"type":"string","description":"An .html file in the workspace instead of html"},
		 "save":{"type":"boolean","description":"Also save the page as an .html file in the workspace. Default false"}},
		 "required":["title"]}
		""",
		async (args, _) =>
		{
			var title = args.Required("title").Trim();
			string html;
			var inlineHtml = args.String("html");
			if (args.String("path") is { Length: > 0 } path && (string.IsNullOrWhiteSpace(inlineHtml) || File.Exists(SafeResolve(services, path))))
			{
				var full = services.Workspace.Resolve(path);
				if (!File.Exists(full))
					return FileTools.FileNotFound(services.Workspace, path);
				var text = await File.ReadAllTextAsync(full);
				html = Path.GetExtension(full).ToLowerInvariant() is ".html" or ".htm"
					? text
					: $"<pre>{WebUtility.HtmlEncode(text)}</pre>";
			}
			else
			{
				html = inlineHtml is { Length: > 0 } ? inlineHtml : throw new ToolArgumentException("give either 'html' or 'path'");
			}

			if (!html.Contains("<html", StringComparison.OrdinalIgnoreCase))
				html = Wrap(title, html);
			var savedNote = "";
			if (args.Bool("save", false))
			{
				var safe = new string([.. title.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-')]).Trim('-');
				var relative = $"artifacts/{(safe.Length == 0 ? "page" : safe)}.html";
				var target = services.Workspace.Resolve(relative);
				Directory.CreateDirectory(Path.GetDirectoryName(target)!);
				await File.WriteAllTextAsync(target, html, new System.Text.UTF8Encoding(false));
				savedNote = $" Saved as {relative}; share it with share_file.";
			}
			run.ReportProgress("Opening the page");
			await services.Device.ShowHtmlAsync(title, html);
			return $"Displayed \"{title}\" to the user ({html.Length:N0} chars of HTML).{savedNote}";
		});

	// A readable default style for fragments, with dark mode.
	static string Wrap(string title, string body) => $$"""
		<!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
		<title>{{WebUtility.HtmlEncode(title)}}</title>
		<style>
		:root { color-scheme: light dark; }
		body { font: 16px/1.5 -apple-system, system-ui, sans-serif; margin: 16px; }
		table { border-collapse: collapse; width: 100%; }
		th, td { border: 1px solid #8884; padding: 6px 8px; text-align: left; }
		th { background: #8881; }
		</style></head><body>{{body}}</body></html>
		""";

	public static AIFunction CreateShareFile(ToolServices services) => new ToolFunction(
		"share_file",
		"Open the system share sheet for a workspace file so the user can send it to another app, AirDrop, Messages, etc.",
		"""
		{"type":"object","properties":{
		 "path":{"type":"string","description":"File in the workspace"}},
		 "required":["path"]}
		""",
		async (args, _) =>
		{
			var full = services.Workspace.Resolve(args.Required("path"));
			var relative = services.Workspace.Relative(full);
			if (!File.Exists(full))
				return FileTools.FileNotFound(services.Workspace, args.Required("path"));
			await services.Device.ShareFileAsync(full, Path.GetFileName(full));
			return $"Opened the share sheet for {relative}. The user chooses where to send it.";
		});

	public static AIFunction CreateComposeEmail(ToolServices services) => new ToolFunction(
		"compose_email",
		"Open an email draft for the user to review and send. Nothing is sent automatically.",
		"""
		{"type":"object","properties":{
		 "to":{"type":"array","items":{"type":"string"},"description":"Email addresses"},
		 "subject":{"type":"string"},
		 "body":{"type":"string","description":"Plain text"},
		 "attachment_path":{"type":"string","description":"Optional workspace file to attach"}},
		 "required":["subject","body"]}
		""",
		async (args, _) =>
		{
			var to = args.StringList("to");
			var invalid = to.Where(a => !a.Contains('@')).ToList();
			if (invalid.Count > 0)
				return $"Error: not an email address: {string.Join(", ", invalid)}";
			string? attachment = null;
			var skipped = "";
			if (args.String("attachment_path") is { Length: > 0 } path)
			{
				// The model may fill this optional field with a guess; a missing file is skipped, not fatal.
				var candidate = SafeResolve(services, path);
				if (candidate is not null && File.Exists(candidate))
					attachment = candidate;
				else
					skipped = $" No file named {path} exists, so nothing is attached.";
			}
			if (!services.Device.CanComposeEmail)
				return "Error: this device cannot compose email (no mail app or account is set up).";

			var subject = args.Required("subject");
			await services.Device.ComposeEmailAsync(to, subject, args.Required("body"), attachment);
			var recipients = to.Count == 0 ? "no recipient yet" : string.Join(", ", to);
			return $"Opened an email draft to {recipients} with subject \"{subject}\"{(attachment is null ? "" : " and 1 attachment")}. It has not been sent; the user reviews and sends it.{skipped}";
		});

	public static AIFunction CreateSendNotification(AgentRun run, ToolServices services) => new ToolFunction(
		"send_notification",
		"Show a notification on this device right away, e.g. when a long task has finished.",
		"""
		{"type":"object","properties":{
		 "title":{"type":"string"},
		 "body":{"type":"string"}},
		 "required":["title","body"]}
		""",
		async (args, _) =>
		{
			if (await EnsurePermissionAsync(run, services) is { } error)
				return error;
			var title = args.Required("title").Trim();
			await services.Device.ScheduleNotificationAsync(Guid.NewGuid().ToString("N"), title, args.Required("body").Trim(), at: null);
			return $"Notification \"{title}\" shown on this device.";
		});

	public static AIFunction CreateScheduleReminder(AgentRun run, ToolServices services) => new ToolFunction(
		"schedule_reminder",
		"Set a reminder notification for a later time. Give either at (local time) or minutes_from_now. It fires even if the app is closed.",
		"""
		{"type":"object","properties":{
		 "message":{"type":"string"},
		 "at":{"type":"string","description":"Local time as yyyy-MM-dd HH:mm, or HH:mm for the next occurrence"},
		 "minutes_from_now":{"type":"integer"}},
		 "required":["message"]}
		""",
		async (args, _) =>
		{
			var message = args.Required("message").Trim();
			var now = DateTime.Now;
			DateTime when;
			var at = args.String("at")?.Trim();
			var hasMinutes = args.Int("minutes_from_now", 0, 0, 60 * 24 * 365) > 0;
			if (!string.IsNullOrEmpty(at) && DateTime.TryParseExact(at, ReminderFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out when))
			{
				if (at.Length <= 5 && when <= now)
					when = when.AddDays(1);
			}
			else if (!string.IsNullOrEmpty(at) && !hasMinutes)
			{
				return "Error: 'at' must look like 2026-10-27 18:30 or 18:30";
			}
			else if (hasMinutes)
			{
				when = now.AddMinutes(args.Int("minutes_from_now", 0, 1, 60 * 24 * 365));
			}
			else
			{
				return "Error: give either 'at' or 'minutes_from_now'";
			}
			if (when <= now)
				return $"Error: {when:yyyy-MM-dd HH:mm} is in the past. It is now {now:yyyy-MM-dd HH:mm}.";

			if (await EnsurePermissionAsync(run, services) is { } error)
				return error;
			await services.Device.ScheduleNotificationAsync(Guid.NewGuid().ToString("N"), "Reminder", message, when);
			var wait = when - now;
			var relative = wait.TotalHours >= 1 ? $"in {wait.TotalHours:0.#} hours" : $"in {Math.Ceiling(wait.TotalMinutes):0} minutes";
			return $"Reminder set for {when.ToString("dddd, yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} ({relative}): \"{message}\".";
		});

	static string? SafeResolve(ToolServices services, string path)
	{
		try
		{
			return services.Workspace.Resolve(path);
		}
		catch (ToolArgumentException)
		{
			return null;
		}
	}

	// Asks for permission the first time; a refusal is reported back so the model can tell the user.
	static async Task<string?> EnsurePermissionAsync(AgentRun run, ToolServices services)
	{
		var permission = await services.Device.GetNotificationPermissionAsync();
		if (permission == NotificationPermission.NotDetermined)
		{
			run.ReportProgress("Waiting for you to allow notifications", waitingForUser: true);
			permission = await services.Device.RequestNotificationPermissionAsync();
		}
		return permission switch
		{
			NotificationPermission.Granted => null,
			NotificationPermission.Unsupported => "Error: notifications are not supported on this platform.",
			_ => "Error: notifications are turned off for this app. The user can turn them on in the system Settings app.",
		};
	}
}
