using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Vertragsverwaltung.Data;
using Vertragsverwaltung.Models;

namespace Vertragsverwaltung.Services;

/// <summary>Von der KI aus einem Dokument gelesene Vertragsdaten.</summary>
public class ContractExtraction
{
    public string? Title { get; set; }
    public int? GroupId { get; set; }
    public int? SubGroupId { get; set; }
    public string? PartnerName { get; set; }
    public string? PartnerStreet { get; set; }
    public string? PartnerZip { get; set; }
    public string? PartnerCity { get; set; }
    public string? PartnerEmail { get; set; }
    public string? PartnerPhone { get; set; }
    public string? PartnerWebsite { get; set; }
    public string? ContractNumber { get; set; }
    public string? CustomerNumber { get; set; }
    public string? Holder { get; set; }
    public DateTime? SignedDate { get; set; }
    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public int? MinTermMonths { get; set; }
    public bool AutoRenewal { get; set; }
    public int? RenewalMonths { get; set; }
    public int? NoticeValue { get; set; }
    public PeriodUnit NoticeUnit { get; set; } = PeriodUnit.Monate;
    public decimal? Amount { get; set; }
    public PaymentInterval? PaymentInterval { get; set; }
    public string? PaymentMethod { get; set; }
    public string? CancellationEmail { get; set; }
    public string? CancellationAddress { get; set; }
    public string? Notes { get; set; }
    public List<ContractObject> Objects { get; set; } = new();

    static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
    static int? Int(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : v.TryGetValue<double>(out var d) ? (int)d
        : int.TryParse(Str(n), out var p) ? p : null) : null;
    static decimal? Dec(JsonNode? n) => n is JsonValue v ? (v.TryGetValue<decimal>(out var d) ? d
        : decimal.TryParse(Str(n)?.Replace(",", "."), NumberStyles.Any, CultureInfo.InvariantCulture, out var p) ? p : null) : null;
    static DateTime? Date(JsonNode? n) => DateTime.TryParseExact(Str(n), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    static T? En<T>(JsonNode? n) where T : struct, Enum => Enum.TryParse<T>(Str(n), true, out var e) ? e : null;

    public static ContractExtraction FromJson(JsonNode j, List<ContractGroup> groups)
    {
        var p = j["partner"];
        var x = new ContractExtraction
        {
            Title = Str(j["title"]),
            GroupId = Int(j["groupId"]),
            SubGroupId = Int(j["subGroupId"]),
            PartnerName = Str(p?["name"]), PartnerStreet = Str(p?["street"]), PartnerZip = Str(p?["zip"]), PartnerCity = Str(p?["city"]),
            PartnerEmail = Str(p?["email"]), PartnerPhone = Str(p?["phone"]), PartnerWebsite = Str(p?["website"]),
            ContractNumber = Str(j["contractNumber"]), CustomerNumber = Str(j["customerNumber"]), Holder = Str(j["holder"]),
            SignedDate = Date(j["signedDate"]), StartDate = Date(j["startDate"]), EndDate = Date(j["endDate"]),
            MinTermMonths = Int(j["minTermMonths"]),
            AutoRenewal = j["autoRenewal"] is JsonValue ar && ar.TryGetValue<bool>(out var b) && b,
            RenewalMonths = Int(j["renewalMonths"]), NoticeValue = Int(j["noticeValue"]),
            NoticeUnit = En<PeriodUnit>(j["noticeUnit"]) ?? PeriodUnit.Monate,
            Amount = Dec(j["amount"]), PaymentInterval = En<PaymentInterval>(j["paymentInterval"]), PaymentMethod = Str(j["paymentMethod"]),
            CancellationEmail = Str(j["cancellationEmail"]), CancellationAddress = Str(j["cancellationAddress"]),
            Notes = Str(j["notes"])
        };
        // Nur gültige Gruppen-/Untergruppen-Ids übernehmen
        var g = groups.FirstOrDefault(g => g.Id == x.GroupId);
        var sg = groups.SelectMany(g => g.SubGroups).FirstOrDefault(s => s.Id == x.SubGroupId);
        if (sg != null && g == null) { g = groups.First(gr => gr.Id == sg.GroupId); x.GroupId = g.Id; }
        if (g == null) x.GroupId = null;
        if (sg == null || sg.GroupId != x.GroupId) x.SubGroupId = null;

        if (j["objects"] is JsonArray arr)
            foreach (var o in arr)
            {
                var name = Str(o?["name"]);
                if (name == null) continue;
                x.Objects.Add(new ContractObject
                {
                    Name = name, ObjectType = Str(o?["objectType"]), Identifier = Str(o?["identifier"]),
                    Manufacturer = Str(o?["manufacturer"]), Model = Str(o?["model"]),
                    Street = Str(o?["street"]), Zip = Str(o?["zip"]), City = Str(o?["city"])
                });
            }
        return x;
    }
}

/// <summary>Vertragslogik: Standardgruppen, Erinnerungen vor Ablauf der Kündigungsfrist, Verlängerungs-Tickets, Kündigungs-E-Mail.</summary>
public class ContractService(IDbContextFactory<ApplicationDbContext> dbf, TicketService tickets, MailService mail,
    NotificationHub notify, AppEvents events, ILogger<ContractService> log)
{
    /// <summary>Legt beim ersten Start sinnvolle Vertragsgruppen und Untergruppen an.</summary>
    public static void SeedDefaults(ApplicationDbContext db)
    {
        if (db.ContractGroups.Any()) return;
        var sort = 0;
        ContractGroup G(string name, string icon, ContractKind kind, int? notice, PeriodUnit unit, int reminder, params (string Name, int? Term, int? Renew, string? Obj)[] subs)
        {
            var g = new ContractGroup
            {
                Name = name, Icon = icon, Kind = kind, SortOrder = sort += 10, DefaultNoticeValue = notice, DefaultNoticeUnit = unit, DefaultReminderDays = reminder,
                SubGroups = subs.Select((s, i) => new ContractSubGroup { Name = s.Name, DefaultTermMonths = s.Term, DefaultRenewalMonths = s.Renew, TypicalObjectType = s.Obj, SortOrder = (i + 1) * 10 }).ToList()
            };
            db.ContractGroups.Add(g);
            return g;
        }
        G("Telefon & Internet", "phone_iphone", ContractKind.Vertrag, 1, PeriodUnit.Monate, 30,
            ("Mobilfunk", 24, 1, "Mobilgerät"), ("Festnetz", 24, 1, "Anschluss"), ("Glasfaser", 24, 1, "Anschluss"), ("DSL / Kabel", 24, 1, "Anschluss"));
        G("Versicherung", "shield", ContractKind.Vertrag, 3, PeriodUnit.Monate, 45,
            ("KFZ-Versicherung", 12, 12, "Fahrzeug"), ("Privat-Haftpflicht", 12, 12, "Person"), ("Gebäudeversicherung", 12, 12, "Gebäude"),
            ("Hausratversicherung", 12, 12, "Wohnung"), ("Rechtsschutz", 12, 12, "Person"), ("Berufsunfähigkeit", null, null, "Person"),
            ("Kranken-/Zusatzversicherung", 12, 12, "Person"), ("Elektronikversicherung", 12, 12, "Hardware"));
        G("Handwerker & Wartung", "construction", ContractKind.Vertrag, 3, PeriodUnit.Monate, 45,
            ("Wartungsvertrag", 12, 12, "Gebäude"), ("Heizung / Sanitär", 12, 12, "Gebäude"), ("Elektro", 12, 12, "Gebäude"), ("Reinigung / Hausmeister", 12, 12, "Gebäude"));
        G("Kredit & Finanzierung", "account_balance", ContractKind.Vertrag, null, PeriodUnit.Monate, 60,
            ("Ratenkredit", null, null, null), ("Baufinanzierung", null, null, "Gebäude"), ("Leasing", null, null, "Fahrzeug"), ("Zinsbindung", null, null, "Gebäude"));
        G("Energie & Versorgung", "bolt", ContractKind.Vertrag, 1, PeriodUnit.Monate, 30,
            ("Strom", 12, 12, "Gebäude"), ("Gas", 12, 12, "Gebäude"), ("Wasser", null, null, "Gebäude"));
        G("Software & Abonnements", "subscriptions", ContractKind.Vertrag, 1, PeriodUnit.Monate, 30,
            ("Software-Lizenz", 12, 12, "Software"), ("Cloud-Dienst", 12, 12, "Software"), ("Zeitschrift / Streaming", 12, 1, null), ("Mitgliedschaft", 12, 12, "Person"));
        G("Miete & Pacht", "home_work", ContractKind.Vertrag, 3, PeriodUnit.Monate, 60,
            ("Wohnungsmiete", null, null, "Wohnung"), ("Gewerbemiete", 60, 12, "Gebäude"), ("Stellplatz / Garage", null, null, "Grundstück"));
        G("Ausweisdokumente", "badge", ContractKind.Dokument, null, PeriodUnit.Monate, 90,
            ("Reisepass", 120, null, "Person"), ("Personalausweis", 120, null, "Person"), ("Elektronischer Aufenthaltstitel", null, null, "Person"),
            ("Führerschein", 180, null, "Person"), ("Visum", null, null, "Person"));
        db.SaveChanges();
    }

    /// <summary>Prüft alle Verträge und verschickt fällige Erinnerungen. Rückgabe: Anzahl versendeter Erinnerungen.</summary>
    public async Task<int> ProcessRemindersAsync(CancellationToken ct = default)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        var list = await db.Contracts.Include(c => c.Group).Where(c => c.ReminderEnabled && c.Status == ContractStatus.Aktiv).ToListAsync(ct);
        var today = DateTime.Today;
        var count = 0;
        foreach (var c in list)
        {
            var deadline = c.NoticeDeadline(today);
            if (deadline == null || deadline < today) continue;
            if (c.ReminderSentForDeadline?.Date == deadline.Value.Date) continue;
            if (today < deadline.Value.AddDays(-c.ReminderDaysBefore)) continue;
            try { await SendReminderAsync(c.Id); count++; }
            catch (Exception ex) { log.LogError(ex, "Vertragserinnerung {Number}", c.Number); }
        }
        return count;
    }

    /// <summary>Erinnerung für einen Vertrag sofort versenden (E-Mail, Benachrichtigung, ggf. Verlängerungs-Ticket).</summary>
    public async Task<string> SendReminderAsync(int contractId, bool forceTicket = false)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var c = await db.Contracts.Include(x => x.Group).Include(x => x.SubGroup).Include(x => x.Company).Include(x => x.ResponsibleUser)
            .Include(x => x.ObjectLinks).ThenInclude(l => l.Object).FirstAsync(x => x.Id == contractId);
        var deadline = c.NoticeDeadline();
        var result = new List<string>();

        Ticket? ticket = null;
        if (c.ReminderCreatesTicket || forceTicket)
        {
            ticket = await CreateRenewalTicketAsync(c.Id, c.ResponsibleUserId);
            result.Add($"Ticket {ticket.Number} angelegt");
        }

        var recipients = !string.IsNullOrWhiteSpace(c.ReminderRecipients) ? c.ReminderRecipients : c.ResponsibleUser?.Email;
        string? error = null;
        if (!string.IsNullOrWhiteSpace(recipients))
        {
            try
            {
                await mail.SendAsync(new EmailDraft
                {
                    To = recipients!,
                    Subject = $"{(c.IsDocumentKind ? "Ablauf" : "Kündigungsfrist")}: {c.Title} ({c.Number}) – {deadline:dd.MM.yyyy}",
                    BodyHtml = ReminderHtml(c, deadline, ticket),
                    TicketId = ticket?.Id,
                    CompanyId = c.CompanyId
                }, c.ResponsibleUserId);
                result.Add($"E-Mail an {recipients} gesendet");
            }
            catch (Exception ex) { error = ex.Message; result.Add("E-Mail fehlgeschlagen: " + ex.Message); }
        }
        else result.Add("kein E-Mail-Empfänger hinterlegt");

        var e = await db.Contracts.FindAsync(c.Id);
        e!.ReminderSentAt = DateTime.Now;
        e.ReminderSentForDeadline = deadline?.Date;
        e.ReminderLastError = error;
        await db.SaveChangesAsync();

        var title = c.IsDocumentKind ? $"Dokument läuft ab: {c.Title}" : $"Kündigungsfrist: {c.Title}";
        await notify.NotifyPrimaryOrAllAsync(c.ResponsibleUserId, title, $"{c.Number} – Frist {deadline:dd.MM.yyyy}",
            ticket != null ? $"tickets/{ticket.Id}" : $"contracts/{c.Id}");
        events.RaiseData();
        return string.Join(", ", result);
    }

    static string ReminderHtml(Contract c, DateTime? deadline, Ticket? ticket)
    {
        static string H(string? s) => WebUtility.HtmlEncode(s ?? "");
        var rows = new List<(string, string?)>
        {
            ("Vertrag", $"{c.Number} – {c.Title}"),
            ("Gruppe", string.Join(" / ", new[] { c.Group?.Name, c.SubGroup?.Name }.Where(x => x != null))),
            ("Vertragspartner", c.Company?.Name),
            ("Vertragsnummer", c.ContractNumber),
            ("Laufzeitende", c.CurrentTermEnd()?.ToString("dd.MM.yyyy")),
            ("Kündigungsfrist", c.IsDocumentKind ? null : c.NoticeText),
            (c.IsDocumentKind ? "Gültig bis" : "Kündigen bis spätestens", deadline?.ToString("dd.MM.yyyy")),
            ("Automatische Verlängerung", c.AutoRenewal ? $"ja, um {c.RenewalMonths} Monate" : "nein"),
            ("Kosten", c.Amount == null ? null : $"{c.Amount:N2} € {c.PaymentInterval}"),
            ("Objekte", string.Join(", ", c.ObjectLinks.Select(l => l.Object?.Name))),
            ("Ticket", ticket?.Number),
        };
        var table = string.Join("", rows.Where(r => !string.IsNullOrWhiteSpace(r.Item2))
            .Select(r => $"<tr><td style=\"padding:2px 12px 2px 0;color:#666\">{H(r.Item1)}</td><td style=\"padding:2px 0\"><b>{H(r.Item2)}</b></td></tr>"));
        var intro = c.IsDocumentKind
            ? "<p>das folgende Dokument läuft demnächst ab. Bitte rechtzeitig die Verlängerung bzw. Neuausstellung beantragen.</p>"
            : "<p>für den folgenden Vertrag endet demnächst die Kündigungsfrist. Bitte entscheiden, ob der Vertrag verlängert, neu verhandelt oder gekündigt werden soll.</p>";
        return $"<p>Hallo,</p>{intro}<table>{table}</table><p>Diese Erinnerung wurde automatisch von der Vertragsverwaltung versendet.</p>";
    }

    /// <summary>Legt ein Ticket „Vertragsverlängerung“ zum Vertrag an.</summary>
    public async Task<Ticket> CreateRenewalTicketAsync(int contractId, string? userId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var c = await db.Contracts.Include(x => x.Group).Include(x => x.Company).FirstAsync(x => x.Id == contractId);
        var deadline = c.NoticeDeadline();
        var label = c.IsDocumentKind ? "Dokument verlängern" : "Vertragsverlängerung";
        var desc = c.IsDocumentKind
            ? $"{c.Title} ({c.Number}) läuft am {deadline:dd.MM.yyyy} ab. Verlängerung/Neuausstellung beantragen."
            : $"Vertrag {c.Title} ({c.Number}) mit {c.Company?.Name ?? "–"}.\nKündigungsfrist: {c.NoticeText}, kündigen bis spätestens {deadline:dd.MM.yyyy}.\n" +
              $"Laufzeitende: {c.CurrentTermEnd():dd.MM.yyyy}{(c.AutoRenewal ? $", verlängert sich sonst um {c.RenewalMonths} Monate" : "")}.\n" +
              "Bitte prüfen: verlängern, neu verhandeln oder kündigen.";
        var t = await tickets.CreateQuickAsync(c.CompanyId, c.ContactId, userId ?? c.ResponsibleUserId, TicketSource.Vertrag, $"{label}: {c.Title}", desc);
        var te = await db.Tickets.FindAsync(t.Id);
        te!.ContractId = c.Id;
        te.Category = label;
        te.DueDate = deadline;
        await db.SaveChangesAsync();
        events.RaiseData();
        return te;
    }

    /// <summary>Vorschlag für die Kündigungs-E-Mail.</summary>
    public static EmailDraft CancellationDraft(Contract c, string? senderName)
    {
        static string H(string? s) => WebUtility.HtmlEncode(s ?? "");
        var end = c.CurrentTermEnd();
        var refs = string.Join("<br>", new[]
        {
            c.ContractNumber != null ? $"Vertragsnummer: {H(c.ContractNumber)}" : null,
            c.CustomerNumber != null ? $"Kundennummer: {H(c.CustomerNumber)}" : null,
            c.Holder != null ? $"Vertragsinhaber: {H(c.Holder)}" : null,
        }.Where(x => x != null));
        var body = $"""
            <p>Sehr geehrte Damen und Herren,</p>
            <p>hiermit kündigen wir den folgenden Vertrag fristgerecht zum {(end.HasValue ? end.Value.ToString("dd.MM.yyyy") : "nächstmöglichen Zeitpunkt")}, hilfsweise zum nächstmöglichen Zeitpunkt.</p>
            <p>{H(c.Title)}{(refs.Length > 0 ? "<br>" + refs : "")}</p>
            <p>Bitte bestätigen Sie uns den Eingang dieser Kündigung sowie das Vertragsende schriftlich.</p>
            <p>Einer Verlängerung oder Umstellung des Vertrags sowie werblichen Kontaktaufnahmen widersprechen wir.</p>
            <p>Mit freundlichen Grüßen</p>
            """;
        return new EmailDraft
        {
            To = c.CancellationEmail ?? c.Contact?.Email ?? "",
            Subject = $"Kündigung {c.Title}{(c.ContractNumber != null ? $" – Vertragsnummer {c.ContractNumber}" : "")}",
            BodyHtml = body,
            CompanyId = c.CompanyId
        };
    }

    /// <summary>Nach versendeter Kündigung: Status setzen und E-Mail als PDF-freie Notiz am Vertrag ablegen.</summary>
    public async Task MarkCancelledAsync(int contractId, EmailMessage? sent)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var c = await db.Contracts.Include(x => x.Group).FirstAsync(x => x.Id == contractId);
        c.CancellationEffectiveDate ??= c.CurrentTermEnd();
        c.Status = ContractStatus.Gekündigt;
        c.CancelledAt = DateTime.Now;
        c.UpdatedAt = DateTime.Now;
        if (sent != null)
        {
            var html = $"<p><b>Von:</b> {WebUtility.HtmlEncode(sent.From)}<br><b>An:</b> {WebUtility.HtmlEncode(sent.To)}<br><b>Datum:</b> {sent.Date:g}<br><b>Betreff:</b> {WebUtility.HtmlEncode(sent.Subject)}</p><hr>{sent.BodyHtml}";
            var data = System.Text.Encoding.UTF8.GetBytes($"<!DOCTYPE html><html><head><meta charset=\"utf-8\"></head><body>{html}</body></html>");
            db.ContractDocuments.Add(new ContractDocument
            {
                ContractId = c.Id, FileName = $"Kuendigung_{c.Number}_{DateTime.Now:yyyyMMdd}.html", ContentType = "text/html",
                Data = data, Size = data.Length, Description = "Versendete Kündigung", UserId = sent.SentByUserId
            });
        }
        await db.SaveChangesAsync();
        events.RaiseData();
    }
}

/// <summary>Prüft stündlich, ob Erinnerungen vor Ablauf von Kündigungsfristen fällig sind.</summary>
public class ContractReminderService(IServiceProvider sp, ILogger<ContractReminderService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = sp.CreateScope();
                var n = await scope.ServiceProvider.GetRequiredService<ContractService>().ProcessRemindersAsync(ct);
                if (n > 0) log.LogInformation("{Count} Vertragserinnerung(en) versendet", n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Vertragserinnerungen"); }
            await Task.Delay(TimeSpan.FromHours(1), ct);
        }
    }
}
