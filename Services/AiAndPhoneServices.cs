using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using QuickHelpDesk.Data;
using QuickHelpDesk.Models;

namespace QuickHelpDesk.Services;

public record AiSuggestion(List<int> ArticleIds, string Subject, string BodyHtml, string? Reasoning);


/// <summary>KI-Anbindung (Anthropic, OpenAI oder Google Gemini): wählt passende Standard-E-Mails und formuliert eine Antwort.</summary>
public class AiService(IHttpClientFactory http, SettingsService settings, IDbContextFactory<ApplicationDbContext> dbf)
{
    string? KeyFor(AppSettings s) => settings.Unprotect(s.AiProvider switch
    {
        AiProvider.OpenAI => s.OpenAiApiKeyEnc,
        AiProvider.Gemini => s.GeminiApiKeyEnc,
        _ => s.AnthropicApiKeyEnc
    });

    public async Task<bool> IsConfiguredAsync() => !string.IsNullOrEmpty(KeyFor(await settings.GetAsync()));

    public async Task<AiSuggestion> SuggestReplyAsync(string requestSubject, string requestText, string? contactName, string? userName, string? extraInstruction)
    {
        var s = await settings.GetAsync();
        var key = KeyFor(s) ?? throw new InvalidOperationException($"Kein API-Key für {s.AiProvider} hinterlegt (Einstellungen → KI).");

        await using var db = await dbf.CreateDbContextAsync();
        var articles = await db.KnowledgeArticles.AsNoTracking().ToListAsync();
        var kb = string.Join("\n\n", articles.Select(a =>
            $"<artikel id=\"{a.Id}\" titel=\"{a.Title}\" kategorie=\"{a.Category}\" unterkategorie=\"{a.SubCategory}\" produkt=\"{a.Product}\" stichworte=\"{a.Keywords}\">\nBetreff: {a.Subject}\n{MailService.HtmlToText(a.Body)}\n</artikel>"));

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

        var text = await CompleteAsync(s, key, system, user);
        var start = text.IndexOf('{'); var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return new(new(), requestSubject, $"<p>{System.Net.WebUtility.HtmlEncode(text)}</p>", null);
        var json = JsonNode.Parse(text[start..(end + 1)])!;
        return new(
            json["articleIds"]?.AsArray().Select(x => int.TryParse(x?.ToString(), out var i) ? i : 0).Where(i => i > 0).ToList() ?? new(),
            json["subject"]?.GetValue<string>() ?? requestSubject,
            json["bodyHtml"]?.GetValue<string>() ?? "",
            json["reasoning"]?.GetValue<string>());
    }

    /// <summary>Bestimmt zu Vornamen die Anrede („Herr“/„Frau“); unklare Namen fehlen im Ergebnis.</summary>
    public async Task<Dictionary<string, string>> GuessSalutationsAsync(IEnumerable<string> firstNames)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = firstNames.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        if (names.Count == 0) return result;
        var s = await settings.GetAsync();
        var key = KeyFor(s) ?? throw new InvalidOperationException($"Kein API-Key für {s.AiProvider} hinterlegt.");
        const string system = """
            Du bestimmst zu Vornamen die deutsche Anrede. Antworte AUSSCHLIESSLICH mit JSON der Form
            {"anreden":{"<Vorname>":"Herr"|"Frau"|null}}. Verwende null, wenn der Name nicht eindeutig einem Geschlecht zuzuordnen ist.
            """;
        foreach (var chunk in names.Chunk(100))
        {
            var text = await CompleteAsync(s, key, system, "Vornamen:\n" + string.Join("\n", chunk));
            var start = text.IndexOf('{'); var end = text.LastIndexOf('}');
            if (start < 0 || end <= start) continue;
            if (JsonNode.Parse(text[start..(end + 1)])?["anreden"] is not JsonObject obj) continue;
            foreach (var (name, val) in obj)
            {
                var v = val?.GetValueKind() == JsonValueKind.String ? val.GetValue<string>() : null;
                if (v is "Herr" or "Frau") result[name] = v;
            }
        }
        return result;
    }

    /// <summary>Kurzer Verbindungstest mit dem gewählten Anbieter.</summary>
    public async Task<string> TestAsync(AppSettings s, string? key)
    {
        key ??= KeyFor(s);
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("Kein API-Key angegeben.");
        return await CompleteAsync(s, key, "Antworte nur mit OK.", "Test");
    }

    async Task<string> CompleteAsync(AppSettings s, string key, string system, string user)
    {
        HttpRequestMessage req;
        switch (s.AiProvider)
        {
            case AiProvider.Gemini:
                var gModel = string.IsNullOrWhiteSpace(s.GeminiModel) ? "gemini-2.5-flash" : s.GeminiModel.Trim();
                req = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(gModel)}:generateContent")
                {
                    Content = JsonContent.Create(new
                    {
                        systemInstruction = new { parts = new[] { new { text = system } } },
                        contents = new[] { new { role = "user", parts = new[] { new { text = user } } } },
                        generationConfig = new { maxOutputTokens = 8000, responseMimeType = "application/json" }
                    })
                };
                req.Headers.Add("x-goog-api-key", key);
                break;
            case AiProvider.OpenAI:
                req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions")
                {
                    Content = JsonContent.Create(new
                    {
                        model = string.IsNullOrWhiteSpace(s.OpenAiModel) ? "gpt-4.1" : s.OpenAiModel.Trim(),
                        messages = new[] { new { role = "system", content = system }, new { role = "user", content = user } },
                        response_format = new { type = "json_object" }
                    })
                };
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
                break;
            default:
                req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
                {
                    Content = JsonContent.Create(new
                    {
                        model = string.IsNullOrWhiteSpace(s.AnthropicModel) ? "claude-sonnet-5-5" : s.AnthropicModel.Trim(),
                        max_tokens = 4000,
                        system,
                        messages = new[] { new { role = "user", content = user } }
                    })
                };
                req.Headers.Add("x-api-key", key);
                req.Headers.Add("anthropic-version", "2023-06-01");
                break;
        }

        var client = http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(120);
        var resp = await client.SendAsync(req);
        var raw = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"{s.AiProvider} API Fehler {(int)resp.StatusCode}: {raw}");
        var root = JsonNode.Parse(raw)!;

        return s.AiProvider switch
        {
            AiProvider.Gemini => string.Concat(root["candidates"]?[0]?["content"]?["parts"]?.AsArray()
                                    .Select(p => p?["text"]?.GetValue<string>() ?? "") ?? Array.Empty<string>()),
            AiProvider.OpenAI => root["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? "",
            _ => string.Concat(root["content"]!.AsArray()
                    .Where(c => c?["type"]?.GetValue<string>() == "text").Select(c => c!["text"]!.GetValue<string>()))
        };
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
        {
            // Jeder Anruf wird ein Ticket-Vorschlag (bekannte Anrufer mit vorausgefüllter Firma/Ansprechpartner).
            // Kurze Gespräche ohne Ticket-Bedarf werden einfach abgelehnt.
            var sug = new TicketSuggestion
            {
                CallLogId = log.Id, CompanyId = company?.Id, ContactId = match.Contact?.Id,
                SuggestedTitle = $"Anruf {who}", NotifyUserId = targetUser,
                NewContactPhone = match.Contact == null ? caller : null,
                NewContactLastName = match.Contact == null ? "" : null
            };
            db.TicketSuggestions.Add(sug);
            await db.SaveChangesAsync();
            await notify.NotifyPrimaryOrAllAsync(targetUser, $"Anruf: {who}", "Neuer Ticket-Vorschlag", $"suggestions?s={sug.Id}");
        }
        events.RaiseData();
        return log;
    }

    /// <summary>Liefert eine URL zum Ã–ffnen im Browser (tel:, Softphone-Protokoll) oder null, wenn serverseitig gewÃ¤hlt wurde.</summary>
    public async Task<string?> DialAsync(string number, string? extension, string? userId = null)
    {
        var s = await settings.GetForUserAsync(userId);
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
