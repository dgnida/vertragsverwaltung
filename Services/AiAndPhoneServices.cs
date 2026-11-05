using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using QuickHelpDesk.Data;
using QuickHelpDesk.Models;

namespace QuickHelpDesk.Services;

public record AiSuggestion(List<int> ArticleIds, string Subject, string BodyHtml, string? Reasoning);

/// <summary>Anbindung an die Anthropic Messages API: wählt passende Standard-E-Mails und formuliert eine Antwort.</summary>
public class AiService(IHttpClientFactory http, SettingsService settings, IDbContextFactory<ApplicationDbContext> dbf)
{
    public async Task<bool> IsConfiguredAsync() => !string.IsNullOrEmpty(settings.Unprotect((await settings.GetAsync()).AnthropicApiKeyEnc));

    public async Task<AiSuggestion> SuggestReplyAsync(string requestSubject, string requestText, string? contactName, string? userName, string? extraInstruction)
    {
        var s = await settings.GetAsync();
        var key = settings.Unprotect(s.AnthropicApiKeyEnc) ?? throw new InvalidOperationException("Kein Anthropic API-Key hinterlegt (Einstellungen).");

        await using var db = await dbf.CreateDbContextAsync();
        var articles = await db.KnowledgeArticles.AsNoTracking().ToListAsync();
        var kb = string.Join("\n\n", articles.Select(a =>
            $"<artikel id=\"{a.Id}\" titel=\"{a.Title}\" kategorie=\"{a.Category}\" stichworte=\"{a.Keywords}\">\nBetreff: {a.Subject}\n{MailService.HtmlToText(a.Body)}\n</artikel>"));

        var system = """
            Du bist Assistent im technischen Support. Du erhältst eine Kundenanfrage und eine Wissensdatenbank aus Standard-E-Mails.
            Wähle die passenden Artikel (auch mehrere) und formuliere daraus eine individuelle, freundliche Antwort auf Deutsch,
            die konkret auf die Anfrage eingeht. Kombiniere Inhalte mehrerer Artikel, wenn sinnvoll. Erfinde keine technischen Fakten,
            die nicht in der Wissensdatenbank stehen; wenn Informationen fehlen, formuliere eine Rückfrage.
            Schreibe aus Firmensicht (wir), in kurzen Absätzen, ohne Signatur.
            Antworte AUSSCHLIESSLICH mit JSON: {"articleIds":[..], "subject":"...", "bodyHtml":"<p>...</p>", "reasoning":"kurz, warum diese Artikel"}
            """;
        var user = $"""
            <wissensdatenbank>
            {kb}
            </wissensdatenbank>

            <anfrage>
            Ansprechpartner: {contactName}
            Betreff: {requestSubject}
            {requestText}
            </anfrage>

            Bearbeiter: {userName}
            {(string.IsNullOrWhiteSpace(extraInstruction) ? "" : "Zusätzliche Anweisung: " + extraInstruction)}
            """;

        var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = JsonContent.Create(new
            {
                model = string.IsNullOrWhiteSpace(s.AnthropicModel) ? "claude-sonnet-5-5" : s.AnthropicModel,
                max_tokens = 4000,
                system,
                messages = new[] { new { role = "user", content = user } }
            })
        };
        req.Headers.Add("x-api-key", key);
        req.Headers.Add("anthropic-version", "2023-06-01");

        var client = http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(120);
        var resp = await client.SendAsync(req);
        var raw = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"Anthropic API Fehler {(int)resp.StatusCode}: {raw}");

        var text = string.Concat(JsonNode.Parse(raw)!["content"]!.AsArray()
            .Where(c => c?["type"]?.GetValue<string>() == "text").Select(c => c!["text"]!.GetValue<string>()));
        var start = text.IndexOf('{'); var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return new(new(), requestSubject, $"<p>{System.Net.WebUtility.HtmlEncode(text)}</p>", null);
        var json = JsonNode.Parse(text[start..(end + 1)])!;
        return new(
            json["articleIds"]?.AsArray().Select(x => x!.GetValue<int>()).ToList() ?? new(),
            json["subject"]?.GetValue<string>() ?? requestSubject,
            json["bodyHtml"]?.GetValue<string>() ?? "",
            json["reasoning"]?.GetValue<string>());
    }
}

/// <summary>NFON-Anbindung: eingehende Anrufe (Webhook) und Click-to-Call.</summary>
public class TelephonyService(IDbContextFactory<ApplicationDbContext> dbf, MatchingService matcher, NotificationHub notify,
    SettingsService settings, AppEvents events, IHttpClientFactory http)
{
    public async Task<CallLog> RegisterIncomingCallAsync(string caller, string? called, string? extension)
    {
        var s = await settings.GetAsync();
        var match = await matcher.MatchPhoneAsync(caller);
        await using var db = await dbf.CreateDbContextAsync();
        var user = string.IsNullOrEmpty(extension) ? null : await db.Users.FirstOrDefaultAsync(u => u.PhoneExtension == extension);
        var company = match.Company == null ? null : await db.Companies.FindAsync(match.Company.Id);

        var log = new CallLog
        {
            CallerNumber = caller, CalledNumber = called, Extension = extension, UserId = user?.Id,
            CompanyId = company?.Id, ContactId = match.Contact?.Id
        };
        db.CallLogs.Add(log);
        await db.SaveChangesAsync();

        var who = match.Contact?.FullName ?? company?.Name ?? caller;
        var targetUser = user?.Id ?? company?.PrimarySupportUserId;
        if (s.AutoCreateTicketFromCall && company != null)
        {
            var t = new Ticket
            {
                Title = $"Anruf {who}", Source = TicketSource.Telefon, CompanyId = company.Id,
                ContactId = match.Contact?.Id ?? company.DefaultContactId, AssignedUserId = targetUser,
                Description = $"Eingehender Anruf von {caller} am {DateTime.Now:g}"
            };
            db.Tickets.Add(t);
            await db.SaveChangesAsync();
            log.TicketId = t.Id;
            await db.SaveChangesAsync();
            await notify.NotifyPrimaryOrAllAsync(targetUser, $"Anruf: {who}", $"Ticket {t.Number} angelegt", $"tickets/{t.Id}");
        }
        else
        {
            await notify.NotifyPrimaryOrAllAsync(targetUser, $"Anruf: {who}", caller, company != null ? $"companies/{company.Id}" : "calls");
        }
        events.RaiseData();
        return log;
    }

    /// <summary>Liefert eine URL zum Öffnen im Browser (tel:, Softphone-Protokoll) oder null, wenn serverseitig gewählt wurde.</summary>
    public async Task<string?> DialAsync(string number, string? extension)
    {
        var s = await settings.GetAsync();
        var tpl = string.IsNullOrWhiteSpace(s.ClickToCallTemplate) ? "tel:{number}" : s.ClickToCallTemplate;
        var clean = new string(number.Where(c => char.IsDigit(c) || c == '+').ToArray());
        var url = tpl.Replace("{number}", Uri.EscapeDataString(clean)).Replace("{extension}", Uri.EscapeDataString(extension ?? ""));
        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var resp = await http.CreateClient().GetAsync(url);
            resp.EnsureSuccessStatusCode();
            return null;
        }
        return url;
    }
}
