using System.Text.RegularExpressions;
﻿using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Vertragsverwaltung.Data;
using Vertragsverwaltung.Models;

namespace Vertragsverwaltung.Services;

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

    public async Task<AiSuggestion> SuggestReplyAsync(string requestSubject, string requestText, string? contactName, string? userName, string? extraInstruction, int? currentTicketId = null)
    {
        var s = await settings.GetAsync();
        var key = KeyFor(s) ?? throw new InvalidOperationException($"Kein API-Key für {s.AiProvider} hinterlegt (Einstellungen → KI).");

        await using var db = await dbf.CreateDbContextAsync();
        var articles = await db.KnowledgeArticles.AsNoTracking().ToListAsync();
        var kb = string.Join("\n\n", articles.Select(a =>
            $"<artikel id=\"{a.Id}\" titel=\"{a.Title}\" kategorie=\"{a.Category}\" unterkategorie=\"{a.SubCategory}\" produkt=\"{a.Product}\" stichworte=\"{a.Keywords}\">\nBetreff: {a.Subject}\n{MailService.HtmlToText(a.Body)}\n</artikel>"));
        var past = await SimilarTicketsAsync(db, requestSubject + "\n" + requestText, currentTicketId);

        var system = """
            Du bist Assistent im technischen Support. Du erhältst eine Kundenanfrage, eine Wissensdatenbank aus Standard-E-Mails
            und ähnliche, bereits bearbeitete Tickets (inkl. der damals versendeten Antworten und Notizen).
            Wähle die passenden Artikel (auch mehrere) und nutze die Lösungen aus vergangenen Tickets, um eine individuelle,
            freundliche Antwort auf Deutsch zu formulieren, die konkret auf die Anfrage eingeht. Kombiniere Inhalte, wenn sinnvoll.
            Übernimm aus vergangenen Tickets keine kundenspezifischen Daten (Namen, Zugangsdaten, Adressen) anderer Kunden.
            Erfinde keine technischen Fakten, die weder in der Wissensdatenbank noch in vergangenen Tickets stehen;
            wenn Informationen fehlen, formuliere eine Rückfrage.
            Schreibe aus Firmensicht (wir), in kurzen Absätzen, ohne Signatur.
            Antworte AUSSCHLIESSLICH mit JSON: {"articleIds":[..], "subject":"...", "bodyHtml":"<p>...</p>", "reasoning":"kurz, warum diese Artikel bzw. Tickets (Ticketnummern nennen)"}
            """;
        var user = $"""
            <wissensdatenbank>
            {kb}
            </wissensdatenbank>

            <vergangene_tickets>
            {past}
            </vergangene_tickets>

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

    static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "aber","alle","auch","bitte","dann","dass","dem","den","der","des","die","diese","dieser","eine","einen","einer","eines",
        "für","gibt","haben","hallo","hat","ich","ihr","ihre","ist","kann","können","leider","mit","nach","nicht","noch","oder",
        "schon","sehr","sich","sind","und","uns","vom","von","wenn","wie","wir","wird","zum","zur","guten","grüße","freundlichen",
        "dank","danke","vielen","herr","frau","mail","e-mail","gesendet","betreff","the","and","from","sent"
    };

    static HashSet<string> Words(string? text) => Regex.Split((text ?? "").ToLowerInvariant(), @"[^\p{L}\p{N}\-]+")
        .Where(w => w.Length >= 4 && !StopWords.Contains(w)).ToHashSet();

    /// <summary>Sucht bereits bearbeitete Tickets mit ähnlichem Inhalt (Wortübereinstimmung in Titel, Beschreibung,
    /// Notizen und versendeten Antworten) und bereitet sie für die KI auf.</summary>
    static async Task<string> SimilarTicketsAsync(ApplicationDbContext db, string request, int? excludeId, int max = 8)
    {
        var words = Words(request);
        if (words.Count == 0) return "";
        var tickets = await db.Tickets.AsNoTracking()
            .Where(t => t.Id != excludeId)
            .OrderByDescending(t => t.Id).Take(3000)
            .Select(t => new
            {
                t.Id, t.Title, t.Description, t.Category, t.Status,
                Notes = t.Notes.Select(n => n.Text).ToList(),
                Replies = t.Emails.Where(e => e.Direction == MailDirection.Ausgehend).OrderBy(e => e.Date).Select(e => e.BodyText).ToList()
            }).ToListAsync();
        static string Cut(string? x, int n) => string.IsNullOrEmpty(x) ? "" : x.Length > n ? x[..n] + "…" : x;
        var ranked = tickets
            .Select(t =>
            {
                var head = Words(t.Title + " " + t.Category);
                var body = Words(t.Description + " " + string.Join(" ", t.Notes) + " " + string.Join(" ", t.Replies));
                // Treffer im Titel zählen doppelt; Tickets mit Lösung (Antwort/erledigt) leicht bevorzugt
                double score = words.Count(head.Contains) * 2 + words.Count(body.Contains);
                if (t.Replies.Count > 0 || t.Status is TicketStatus.Erledigt or TicketStatus.Geschlossen) score *= 1.2;
                return (t, score);
            })
            .Where(x => x.score >= 3)
            .OrderByDescending(x => x.score).Take(max).ToList();
        return string.Join("\n\n", ranked.Select(x =>
            $"<ticket nummer=\"T-{x.t.Id:00000}\" titel=\"{x.t.Title}\" kategorie=\"{x.t.Category}\" status=\"{x.t.Status}\">\n" +
            $"Anfrage: {Cut(x.t.Description, 1500)}\n" +
            (x.t.Notes.Count > 0 ? $"Notizen: {Cut(string.Join(" | ", x.t.Notes), 800)}\n" : "") +
            (x.t.Replies.Count > 0 ? $"Versendete Antwort(en): {Cut(string.Join("\n---\n", x.t.Replies), 2000)}\n" : "") +
            "</ticket>"));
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

    /// <summary>Datei, die der KI zusätzlich zum Text übergeben wird (PDF oder Bild).</summary>
    public record AiFile(string FileName, string ContentType, byte[] Data);

    /// <summary>Liest einen Vertrag (bzw. ein Ausweisdokument) aus einem Dokument aus und liefert die Felder als JSON.</summary>
    public async Task<ContractExtraction> ExtractContractAsync(string fileName, string contentType, byte[] data)
    {
        var s = await settings.GetAsync();
        var key = KeyFor(s) ?? throw new InvalidOperationException($"Kein API-Key für {s.AiProvider} hinterlegt (Einstellungen → KI).");
        await using var db = await dbf.CreateDbContextAsync();
        var groups = await db.ContractGroups.AsNoTracking().Include(g => g.SubGroups).Where(g => g.Active).OrderBy(g => g.SortOrder).ToListAsync();
        var groupList = string.Join("\n", groups.Select(g =>
            $"- Gruppe id={g.Id} \"{g.Name}\" ({g.Kind}): " + string.Join(", ", g.SubGroups.Where(x => x.Active).Select(x => $"id={x.Id} \"{x.Name}\""))));

        var system = $$"""
            Du liest Verträge, Versicherungspolicen, Rechnungen mit Vertragsdaten und Ausweisdokumente (Reisepass, Personalausweis,
            Aufenthaltstitel) aus und lieferst die Vertragsdaten strukturiert. Heute ist {{DateTime.Today:yyyy-MM-dd}}.
            Ordne den Vertrag einer der vorhandenen Vertragsgruppen/Untergruppen zu (Ids verwenden, sonst null):
            {{groupList}}
            Regeln:
            - Datumsangaben im Format yyyy-MM-dd, unbekannte Werte null. Nichts erfinden.
            - "partner" ist der Vertragspartner (Anbieter, Versicherer, Handwerksbetrieb, Bank bzw. ausstellende Behörde).
            - "holder" ist unsere Seite (Kunde, Versicherungsnehmer, Ausweisinhaber).
            - Kündigungsfrist als Zahl + Einheit (Tage|Wochen|Monate|Jahre). endDate = Ende der ersten Laufzeit bzw. Ablaufdatum des Dokuments.
            - paymentInterval: Einmalig|Monatlich|Vierteljährlich|Halbjährlich|Jährlich; amount = Betrag pro Intervall (Zahl).
            - "objects": versicherte/betroffene Objekte (Gebäude, Fahrzeug mit Kennzeichen, Gerät mit Seriennummer, Rufnummer/Anschluss, Person).
              objectType eine von: {{string.Join(", ", ContractObject.Types)}}.
            Antworte AUSSCHLIESSLICH mit JSON:
            {"title":"kurzer Titel","groupId":null,"subGroupId":null,
             "partner":{"name":null,"street":null,"zip":null,"city":null,"email":null,"phone":null,"website":null},
             "contractNumber":null,"customerNumber":null,"holder":null,"signedDate":null,"startDate":null,"endDate":null,
             "minTermMonths":null,"autoRenewal":false,"renewalMonths":null,"noticeValue":null,"noticeUnit":"Monate",
             "amount":null,"paymentInterval":null,"paymentMethod":null,"cancellationEmail":null,"cancellationAddress":null,
             "objects":[{"name":"","objectType":"","identifier":null,"manufacturer":null,"model":null,"street":null,"zip":null,"city":null}],
             "notes":"wichtige weitere Vertragsdetails in 1-5 Sätzen"}
            """;

        var text = DocumentText(fileName, contentType, data);
        string answer;
        if (text != null)
            answer = await CompleteAsync(s, key, system, $"Dokument „{fileName}“:\n<dokument>\n{(text.Length > 150_000 ? text[..150_000] : text)}\n</dokument>");
        else
            answer = await CompleteAsync(s, key, system, $"Lies das beigefügte Dokument „{fileName}“ aus.", new AiFile(fileName, NormalizeMime(contentType, fileName), data));

        var start = answer.IndexOf('{'); var end = answer.LastIndexOf('}');
        if (start < 0 || end <= start) throw new InvalidOperationException("Die KI hat keine verwertbare Antwort geliefert: " + answer);
        var json = JsonNode.Parse(answer[start..(end + 1)])!;
        return ContractExtraction.FromJson(json, groups);
    }

    static string NormalizeMime(string contentType, string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            _ => contentType
        };
    }

    public static bool CanExtract(string fileName, string contentType)
    {
        var m = NormalizeMime(contentType, fileName);
        return m == "application/pdf" || m.StartsWith("image/") || DocumentText(fileName, contentType, Array.Empty<byte>(), probe: true) != null;
    }

    /// <summary>Textinhalt für textbasierte Formate (txt, eml, html, docx); null = als Datei (PDF/Bild) übergeben.</summary>
    static string? DocumentText(string fileName, string contentType, byte[] data, bool probe = false)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext is ".txt" or ".csv" or ".md" or ".xml" or ".json" || contentType.StartsWith("text/plain"))
            return probe ? "" : System.Text.Encoding.UTF8.GetString(data);
        if (ext is ".htm" or ".html" || contentType.StartsWith("text/html"))
            return probe ? "" : MailService.HtmlToText(System.Text.Encoding.UTF8.GetString(data));
        if (ext == ".eml")
        {
            if (probe) return "";
            using var ms = new MemoryStream(data);
            var m = MimeKit.MimeMessage.Load(ms);
            return $"Von: {m.From}\nAn: {m.To}\nDatum: {m.Date:g}\nBetreff: {m.Subject}\n\n{m.TextBody ?? MailService.HtmlToText(m.HtmlBody)}";
        }
        if (ext == ".docx")
        {
            if (probe) return "";
            using var ms = new MemoryStream(data);
            using var zip = new System.IO.Compression.ZipArchive(ms);
            var entry = zip.GetEntry("word/document.xml");
            if (entry == null) return "";
            using var r = new StreamReader(entry.Open());
            var xml = r.ReadToEnd();
            xml = Regex.Replace(xml, @"</w:p>", "\n");
            xml = Regex.Replace(xml, @"<w:tab/>", "\t");
            return System.Net.WebUtility.HtmlDecode(Regex.Replace(xml, "<[^>]+>", ""));
        }
        return null;
    }

    /// <summary>Kurzer Verbindungstest mit dem gewählten Anbieter.</summary>
    public async Task<string> TestAsync(AppSettings s, string? key)
    {
        key ??= KeyFor(s);
        if (string.IsNullOrEmpty(key)) throw new InvalidOperationException("Kein API-Key angegeben.");
        return await CompleteAsync(s, key, "Antworte nur mit OK.", "Test");
    }

    async Task<string> CompleteAsync(AppSettings s, string key, string system, string user, AiFile? file = null)
    {
        var b64 = file == null ? null : Convert.ToBase64String(file.Data);
        var isPdf = file?.ContentType == "application/pdf";
        HttpRequestMessage req;
        switch (s.AiProvider)
        {
            case AiProvider.Gemini:
                var gModel = string.IsNullOrWhiteSpace(s.GeminiModel) ? "gemini-2.5-flash" : s.GeminiModel.Trim();
                var gParts = new JsonArray();
                if (file != null) gParts.Add(new JsonObject { ["inline_data"] = new JsonObject { ["mime_type"] = file.ContentType, ["data"] = b64 } });
                gParts.Add(new JsonObject { ["text"] = user });
                req = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(gModel)}:generateContent")
                {
                    Content = JsonContent.Create(new JsonObject
                    {
                        ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) },
                        ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = gParts }),
                        ["generationConfig"] = new JsonObject { ["maxOutputTokens"] = 8000, ["responseMimeType"] = "application/json" }
                    })
                };
                req.Headers.Add("x-goog-api-key", key);
                break;
            case AiProvider.OpenAI:
                JsonNode oContent = user;
                if (file != null)
                    oContent = new JsonArray(
                        isPdf
                            ? new JsonObject { ["type"] = "file", ["file"] = new JsonObject { ["filename"] = file.FileName, ["file_data"] = $"data:{file.ContentType};base64,{b64}" } }
                            : new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{file.ContentType};base64,{b64}" } },
                        new JsonObject { ["type"] = "text", ["text"] = user });
                req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions")
                {
                    Content = JsonContent.Create(new JsonObject
                    {
                        ["model"] = string.IsNullOrWhiteSpace(s.OpenAiModel) ? "gpt-4.1" : s.OpenAiModel.Trim(),
                        ["messages"] = new JsonArray(
                            new JsonObject { ["role"] = "system", ["content"] = system },
                            new JsonObject { ["role"] = "user", ["content"] = oContent }),
                        ["response_format"] = new JsonObject { ["type"] = "json_object" }
                    })
                };
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
                break;
            default:
                JsonNode aContent = user;
                if (file != null)
                    aContent = new JsonArray(
                        new JsonObject
                        {
                            ["type"] = isPdf ? "document" : "image",
                            ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = file.ContentType, ["data"] = b64 }
                        },
                        new JsonObject { ["type"] = "text", ["text"] = user });
                req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
                {
                    Content = JsonContent.Create(new JsonObject
                    {
                        ["model"] = string.IsNullOrWhiteSpace(s.AnthropicModel) ? "claude-sonnet-5-5" : s.AnthropicModel.Trim(),
                        ["max_tokens"] = 4000,
                        ["system"] = system,
                        ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = aContent })
                    })
                };
                req.Headers.Add("x-api-key", key);
                req.Headers.Add("anthropic-version", "2023-06-01");
                break;
        }

        var client = http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(file != null ? 300 : 120);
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
