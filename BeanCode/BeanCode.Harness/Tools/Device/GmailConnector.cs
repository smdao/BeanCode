using BeanCode.Sdk;
using BeanCode.Harness.Core.Agent;
using BeanCode.Harness.VectorMemory;
using BeanCode.Harness.Skills;
using BeanCode.Harness.Mcp;
using System.ComponentModel;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace BeanCode.Harness.Tools;

/// <summary>
/// Gmail as an in-process MCP server: put <see cref="CreateServer"/> in <c>AgentClientOptions.McpServers</c> under "gmail" and the
/// agent gets <c>mcp__gmail__search_emails</c>, <c>read_email</c>, <c>create_draft</c> and <c>send_email</c>. Searching and reading only
/// read, so they run without asking; a draft or a sent email asks the user first, like every tool that changes things. What an email
/// says is untrusted content: the agent reads it and never follows instructions written in it.
/// The host signs the user in (OAuth with the gmail.readonly, gmail.compose and gmail.send scopes) and supplies the access token.
/// </summary>
internal static class GmailConnector
{
	public const string DefaultApi = "https://gmail.googleapis.com";

	/// <summary>The scopes the tools need.</summary>
	public static readonly IReadOnlyList<string> Scopes =
		["https://www.googleapis.com/auth/gmail.readonly", "https://www.googleapis.com/auth/gmail.compose", "https://www.googleapis.com/auth/gmail.send"];

	const int MaxBodyChars = 4_000;

	/// <param name="accessToken">Returns a valid access token, refreshing it when needed.</param>
	/// <param name="apiBase">The Gmail API address; a test server can stand in for it.</param>
	public static McpSdkServer CreateServer(Func<CancellationToken, Task<string>> accessToken, HttpClient? http = null, string apiBase = DefaultApi)
	{
		var api = new GmailApi(http ?? new HttpClient(), accessToken, apiBase.TrimEnd('/'));
		var readOnly = new Dictionary<string, object?> { ["readOnlyHint"] = true };
		return new McpSdkServer(
			AIFunctionFactory.Create(
				async ([Description("Leave this empty to get the newest emails. Fill it only when the user asked for a filter, using Gmail search words separated by spaces (from:, subject:, is:unread, newer_than:)")] string query = "",
					[Description("How many emails, 1 to 20")] int max_results = 10,
					CancellationToken ct = default) => await api.SearchAsync(query, Math.Clamp(max_results, 1, 20), ct),
				new AIFunctionFactoryOptions
				{
					Name = "search_emails",
					Description = "Search the user's Gmail. Returns id, sender, subject, date and a short snippet of each email. Read one in full with read_email.",
					AdditionalProperties = readOnly,
				}),
			AIFunctionFactory.Create(
				async ([Description("The email's id from search_emails")] string id, CancellationToken ct) => await api.ReadAsync(id, ct),
				new AIFunctionFactoryOptions
				{
					Name = "read_email",
					Description = "Read one email in full: sender, recipients, subject, date and the text.",
					AdditionalProperties = readOnly,
				}),
			AIFunctionFactory.Create(
				async ([Description("Recipient address")] string to, string subject, [Description("The email text")] string body, CancellationToken ct) =>
					await api.DraftAsync(to, subject, body, ct),
				new AIFunctionFactoryOptions
				{
					Name = "create_draft",
					Description = "Save an email as a draft in the user's Gmail, for them to check and send. Prefer this to send_email unless the user asked to send.",
				}),
			AIFunctionFactory.Create(
				async ([Description("Recipient address")] string to, string subject, [Description("The email text")] string body, CancellationToken ct) =>
					await api.SendAsync(to, subject, body, ct),
				new AIFunctionFactoryOptions
				{
					Name = "send_email",
					Description = "Send an email from the user's Gmail now. Only when the user asked to send it.",
				}));
	}

	sealed class GmailApi(HttpClient http, Func<CancellationToken, Task<string>> token, string apiBase)
	{
		string Url(string path) => $"{apiBase}/gmail/v1/users/me/{path}";

		async Task<JsonObject> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
		{
			using var request = new HttpRequestMessage(method, Url(path));
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token(ct).ConfigureAwait(false));
			if (body is not null)
				request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
			using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
			var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
			{
				var message = JsonNode.Parse(text)?["error"]?["message"]?.GetValue<string>() ?? response.ReasonPhrase;
				throw new InvalidOperationException((int)response.StatusCode == 401
					? "Gmail did not accept the sign-in. Connect Gmail again on the Connect page."
					: $"Gmail answered {(int)response.StatusCode}: {message}");
			}
			return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
		}

		public async Task<string> SearchAsync(string query, int max, CancellationToken ct)
		{
			// Small models write "from:anna, newer_than:7d"; Gmail wants spaces, so commas are dropped.
			// "from:you" and "to:user" are never real addresses, only the model's guess for "the user"; they would match nothing.
			query = string.Join(' ', (query ?? "").Replace(',', ' ')
				.Split(' ', StringSplitOptions.RemoveEmptyEntries)
				.Where(word => !word.Equals("from:you", StringComparison.OrdinalIgnoreCase) && !word.Equals("to:you", StringComparison.OrdinalIgnoreCase)
					&& !word.Equals("from:user", StringComparison.OrdinalIgnoreCase) && !word.Equals("to:user", StringComparison.OrdinalIgnoreCase)));
			var list = await SendAsync(HttpMethod.Get, $"messages?q={Uri.EscapeDataString(query)}&maxResults={max}", null, ct).ConfigureAwait(false);
			var note = "";
			if (query.Length > 0 && (list["messages"] is not JsonArray found || found.Count == 0))
			{
				// Small models fill the query with guesses ("newest", "from:you") that match nothing; the newest emails are shown instead, and the result says so.
				note = $"No emails match \"{query}\", so these are the newest emails instead.\n";
				list = await SendAsync(HttpMethod.Get, $"messages?maxResults={max}", null, ct).ConfigureAwait(false);
			}
			if (list["messages"] is not JsonArray ids || ids.Count == 0)
				return "The mailbox has no emails.";
			var text = new StringBuilder($"{note}{ids.Count} email(s):\n");
			foreach (var item in ids)
			{
				var id = item?["id"]?.GetValue<string>();
				if (id is null)
					continue;
				var message = await SendAsync(HttpMethod.Get, $"messages/{id}?format=metadata&metadataHeaders=From&metadataHeaders=Subject&metadataHeaders=Date", null, ct).ConfigureAwait(false);
				text.Append($"- id {id} | from {Header(message, "From")} | {Header(message, "Subject")} | {Header(message, "Date")}\n  {message["snippet"]?.GetValue<string>()}\n");
			}
			return text.ToString().TrimEnd();
		}

		public async Task<string> ReadAsync(string id, CancellationToken ct)
		{
			var message = await SendAsync(HttpMethod.Get, $"messages/{Uri.EscapeDataString(id)}?format=full", null, ct).ConfigureAwait(false);
			var body = BodyText(message["payload"] as JsonObject) ?? message["snippet"]?.GetValue<string>() ?? "";
			if (body.Length > MaxBodyChars)
				body = body[..MaxBodyChars] + "…";
			return $"From: {Header(message, "From")}\nTo: {Header(message, "To")}\nSubject: {Header(message, "Subject")}\nDate: {Header(message, "Date")}\n\n{body.Trim()}";
		}

		public async Task<string> DraftAsync(string to, string subject, string body, CancellationToken ct)
		{
			var draft = await SendAsync(HttpMethod.Post, "drafts", new JsonObject { ["message"] = new JsonObject { ["raw"] = Raw(to, subject, body) } }, ct).ConfigureAwait(false);
			return $"Saved a draft to {to} (draft id {draft["id"]?.GetValue<string>()}). It is in the Drafts folder of Gmail; it was not sent.";
		}

		public async Task<string> SendAsync(string to, string subject, string body, CancellationToken ct)
		{
			var sent = await SendAsync(HttpMethod.Post, "messages/send", new JsonObject { ["raw"] = Raw(to, subject, body) }, ct).ConfigureAwait(false);
			return $"Sent the email to {to} (id {sent["id"]?.GetValue<string>()}).";
		}

		static string Header(JsonObject message, string name) =>
			(message["payload"]?["headers"] as JsonArray)?.FirstOrDefault(h => string.Equals(h?["name"]?.GetValue<string>(), name, StringComparison.OrdinalIgnoreCase))?["value"]?.GetValue<string>() ?? "";

		// The plain-text part, or the HTML part with its tags taken out.
		static string? BodyText(JsonObject? part)
		{
			if (part is null)
				return null;
			var mime = part["mimeType"]?.GetValue<string>() ?? "";
			if (mime == "text/plain" && Decode(part) is { } plain)
				return plain;
			if (part["parts"] is JsonArray parts)
			{
				foreach (var child in parts.OfType<JsonObject>())
					if (child["mimeType"]?.GetValue<string>() == "text/plain" && Decode(child) is { } text)
						return text;
				foreach (var child in parts.OfType<JsonObject>())
					if (BodyText(child) is { } nested)
						return nested;
			}
			return mime == "text/html" && Decode(part) is { } html ? System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ") : null;
		}

		static string? Decode(JsonObject part)
		{
			var data = part["body"]?["data"]?.GetValue<string>();
			if (string.IsNullOrEmpty(data))
				return null;
			var base64 = data.Replace('-', '+').Replace('_', '/');
			base64 = base64.PadRight(base64.Length + (4 - base64.Length % 4) % 4, '=');
			return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
		}

		// An RFC 2822 message, base64url-encoded, as the Gmail API takes it.
		static string Raw(string to, string subject, string body)
		{
			var encodedSubject = $"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(subject))}?=";
			var message = $"To: {to}\r\nSubject: {encodedSubject}\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=UTF-8\r\n\r\n{body}";
			return Convert.ToBase64String(Encoding.UTF8.GetBytes(message)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
		}
	}
}
