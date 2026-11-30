using Microsoft.EntityFrameworkCore;
using Vertragsverwaltung.Data;
using Vertragsverwaltung.Models;

namespace Vertragsverwaltung.Services;

public class TicketService(IDbContextFactory<ApplicationDbContext> dbf, SettingsService settings, NotificationHub notify, AppEvents events)
{
    /// <summary>Ein-Klick-Ticket: Standardtitel, Standard-Ansprechpartner, aktueller Benutzer.</summary>
    public async Task<Ticket> CreateQuickAsync(int? companyId, int? contactId, string? userId, TicketSource source = TicketSource.Manuell, string? title = null, string? description = null)
    {
        var s = await settings.GetAsync();
        await using var db = await dbf.CreateDbContextAsync();
        Company? company = companyId.HasValue ? await db.Companies.Include(c => c.Contacts).FirstOrDefaultAsync(c => c.Id == companyId) : null;
        contactId ??= company?.DefaultContactId ?? (company?.Contacts.Count == 1 ? company.Contacts[0].Id : null);
        var t = new Ticket
        {
            Title = title ?? s.DefaultTicketTitle ?? "Support-Ticket",
            Description = description,
            CompanyId = companyId,
            ContactId = contactId,
            AssignedUserId = userId ?? company?.PrimarySupportUserId,
            Source = source
        };
        db.Tickets.Add(t);
        await db.SaveChangesAsync();
        if (company?.PrimarySupportUserId != null && company.PrimarySupportUserId != userId)
            await notify.NotifyAsync(company.PrimarySupportUserId, $"Neues Ticket {t.Number}", $"{company.Name}: {t.Title}", $"tickets/{t.Id}");
        events.RaiseData();
        return t;
    }

    /// <summary>
    /// Ticket endgültig löschen. Notizen werden mitgelöscht; E-Mails und Anrufe bleiben erhalten,
    /// verlieren aber die Verknüpfung. Zugehörige Vorschläge gelten als abgelehnt.
    /// </summary>
    public async Task DeleteAsync(int ticketId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var t = await db.Tickets.FirstOrDefaultAsync(x => x.Id == ticketId);
        if (t == null) return;
        foreach (var e in await db.Emails.Where(x => x.TicketId == ticketId).ToListAsync()) e.TicketId = null;
        foreach (var c in await db.CallLogs.Where(x => x.TicketId == ticketId).ToListAsync()) c.TicketId = null;
        foreach (var s in await db.TicketSuggestions.Where(x => x.CreatedTicketId == ticketId).ToListAsync())
        {
            s.CreatedTicketId = null;
            if (s.Status == SuggestionStatus.Angenommen) s.Status = SuggestionStatus.Abgelehnt;
        }
        db.TicketNotes.RemoveRange(db.TicketNotes.Where(n => n.TicketId == ticketId));
        db.TicketFiles.RemoveRange(db.TicketFiles.Where(f => f.TicketId == ticketId));
        db.Tickets.Remove(t);
        await db.SaveChangesAsync();
        events.RaiseData();
    }

    /// <summary>Vorschlag an ein bestehendes Ticket anhängen (E-Mail wird Teil des Ticket-Verlaufs).</summary>
    public async Task<Ticket> AttachSuggestionAsync(TicketSuggestion sug, int ticketId, bool createContact, string? userId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var s = await db.TicketSuggestions.Include(x => x.EmailMessage).Include(x => x.CallLog).FirstAsync(x => x.Id == sug.Id);
        var t = await db.Tickets.FirstAsync(x => x.Id == ticketId);

        // Absender ggf. als Ansprechpartner der Ticket-Firma aufnehmen
        int? contactId = sug.ContactId;
        if (contactId == null && createContact && t.CompanyId != null && !string.IsNullOrWhiteSpace(sug.NewContactLastName))
        {
            var ct = new Contact
            {
                CompanyId = t.CompanyId.Value, FirstName = sug.NewContactFirstName, LastName = sug.NewContactLastName!,
                Email = sug.NewContactEmail, Phone = sug.NewContactPhone
            };
            db.Contacts.Add(ct);
            await db.SaveChangesAsync();
            contactId = ct.Id;
        }
        else await RememberPhoneAsync(db, s, contactId);

        if (s.EmailMessage != null) { s.EmailMessage.TicketId = t.Id; s.EmailMessage.CompanyId = t.CompanyId; }
        LinkCall(s, t.Id, t.CompanyId, contactId);
        if (s.CallLog != null)
        {
            // Eingegebenen Titel mit übernehmen (sonst steht im Ticket nur „Eingehender Anruf von …“)
            var title = sug.SuggestedTitle?.Trim();
            var text = string.IsNullOrEmpty(title) ? s.SourceText : $"{title}\n{s.SourceText}";
            s.SuggestedTitle = title;
            db.TicketNotes.Add(new TicketNote { TicketId = t.Id, UserId = userId, Text = text });
        }
        await LinkMergedAsync(db, s.Id, t.Id, t.CompanyId);
        if (!t.IsOpen || t.Status == TicketStatus.Wartend) { t.Status = TicketStatus.InBearbeitung; t.ClosedAt = null; }
        t.ContactId ??= contactId;
        s.Status = SuggestionStatus.Angenommen;
        s.CreatedTicketId = t.Id;
        s.CompanyId = t.CompanyId; s.ContactId = contactId;
        await db.SaveChangesAsync();

        if (t.AssignedUserId != null && t.AssignedUserId != userId)
            await notify.NotifyAsync(t.AssignedUserId, s.CallLog != null && s.EmailMessage == null ? $"Neuer Anruf zu {t.Number}" : $"Neue E-Mail zu {t.Number}",
                s.EmailMessage?.Subject ?? s.CallLog?.CallerNumber, $"tickets/{t.Id}");
        events.RaiseData();
        return t;
    }

    /// <summary>Vorschlag annehmen: ggf. Firma/Ansprechpartner anlegen, Ticket erzeugen und E-Mail verknüpfen.</summary>
    /// <param name="asClosed">true = nur zur Dokumentation übernehmen: Ticket wird direkt als erledigt angelegt.</param>
    public async Task<Ticket> AcceptSuggestionAsync(TicketSuggestion sug, bool createCompany, bool createContact, string? userId, bool asClosed = false)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var s = await db.TicketSuggestions.Include(x => x.EmailMessage).Include(x => x.CallLog).FirstAsync(x => x.Id == sug.Id);
        int? companyId = sug.CompanyId;
        if (companyId == null && createCompany && !string.IsNullOrWhiteSpace(sug.NewCompanyName))
        {
            var c = new Company { Name = sug.NewCompanyName!, Domains = sug.NewCompanyDomain, PrimarySupportUserId = userId };
            db.Companies.Add(c);
            await db.SaveChangesAsync();
            companyId = c.Id;
        }
        int? contactId = sug.ContactId;
        if (contactId == null && createContact && companyId != null && !string.IsNullOrWhiteSpace(sug.NewContactLastName))
        {
            var ct = new Contact
            {
                CompanyId = companyId.Value, FirstName = sug.NewContactFirstName, LastName = sug.NewContactLastName!,
                Email = sug.NewContactEmail, Phone = sug.NewContactPhone
            };
            db.Contacts.Add(ct);
            await db.SaveChangesAsync();
            contactId = ct.Id;
            var comp = await db.Companies.FindAsync(companyId);
            if (comp != null && comp.DefaultContactId == null) comp.DefaultContactId = ct.Id;
        }
        else await RememberPhoneAsync(db, s, contactId);
        var company = companyId != null ? await db.Companies.FindAsync(companyId) : null;
        var merged = await db.TicketSuggestions.Include(x => x.EmailMessage).Include(x => x.CallLog).Where(x => x.MergedIntoId == s.Id).ToListAsync();
        var bodies = merged.Append(s).OrderBy(x => x.SourceDate)
            .Select(x => merged.Count == 0 ? x.SourceText
                : x.EmailMessage is { } m ? $"--- {m.Date:g} · {m.FromName ?? m.From}: {m.Subject} ---\n{m.BodyText}"
                : $"--- {x.SourceText} ---");
        var t = new Ticket
        {
            Title = string.IsNullOrWhiteSpace(sug.SuggestedTitle) ? "Support-Ticket" : sug.SuggestedTitle!,
            Description = string.Join("\n\n", bodies),
            CompanyId = companyId, ContactId = contactId,
            Source = s.EmailMessage == null && s.CallLog != null ? TicketSource.Telefon : TicketSource.Email,
            AssignedUserId = asClosed ? userId : company?.PrimarySupportUserId ?? userId
        };
        if (asClosed) { t.Status = TicketStatus.Erledigt; t.ClosedAt = DateTime.Now; }
        db.Tickets.Add(t);
        await db.SaveChangesAsync();
        if (s.EmailMessage != null) { s.EmailMessage.TicketId = t.Id; s.EmailMessage.CompanyId = companyId; }
        LinkCall(s, t.Id, companyId, contactId);
        await LinkMergedAsync(db, s.Id, t.Id, companyId);
        s.Status = SuggestionStatus.Angenommen;
        s.CreatedTicketId = t.Id;
        s.CompanyId = companyId; s.ContactId = contactId;
        await db.SaveChangesAsync();
        events.RaiseData();
        return t;
    }

    /// <summary>E-Mails der in diesen Vorschlag zusammengefassten Vorschläge ebenfalls dem Ticket zuordnen.</summary>
    static async Task LinkMergedAsync(ApplicationDbContext db, int suggestionId, int ticketId, int? companyId)
    {
        var merged = await db.TicketSuggestions.Include(x => x.EmailMessage).Include(x => x.CallLog).Where(x => x.MergedIntoId == suggestionId).ToListAsync();
        foreach (var m in merged)
        {
            if (m.EmailMessage != null) { m.EmailMessage.TicketId = ticketId; m.EmailMessage.CompanyId = companyId; }
            LinkCall(m, ticketId, companyId, null);
            m.CreatedTicketId = ticketId;
        }
    }

    /// <summary>Anruf-Log dem Ticket bzw. der Firma/dem Ansprechpartner zuordnen.</summary>
    static void LinkCall(TicketSuggestion s, int ticketId, int? companyId, int? contactId)
    {
        if (s.CallLog == null) return;
        s.CallLog.TicketId = ticketId;
        s.CallLog.CompanyId = companyId;
        s.CallLog.ContactId ??= contactId;
    }

    /// <summary>
    /// Anruf von bisher unbekannter Nummer einem bestehenden Ansprechpartner zugeordnet:
    /// Nummer dort hinterlegen (Telefon, sonst Mobil), damit der nächste Anruf direkt erkannt wird.
    /// </summary>
    static async Task RememberPhoneAsync(ApplicationDbContext db, TicketSuggestion s, int? contactId)
    {
        if (contactId == null || s.CallLog == null) return;
        var c = await db.Contacts.FindAsync(contactId);
        if (c == null) return;
        var n = MatchingService.NormalizePhone(s.CallLog.CallerNumber);
        if (n.Length < 5 || MatchingService.NormalizePhone(c.Phone) == n || MatchingService.NormalizePhone(c.Mobile) == n) return;
        if (string.IsNullOrWhiteSpace(c.Phone)) c.Phone = s.CallLog.CallerNumber;
        else if (string.IsNullOrWhiteSpace(c.Mobile)) c.Mobile = s.CallLog.CallerNumber;
    }

    /// <summary>Mehrere offene Vorschläge zu einem zusammenfassen. Der älteste bleibt als Vorschlag bestehen.</summary>
    public async Task<TicketSuggestion> MergeSuggestionsAsync(IEnumerable<int> ids)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var idList = ids.Distinct().ToList();
        var list = await db.TicketSuggestions.Include(x => x.EmailMessage).Include(x => x.CallLog)
            .Where(x => idList.Contains(x.Id) && x.Status == SuggestionStatus.Offen).ToListAsync();
        if (list.Count < 2) throw new InvalidOperationException("Bitte mindestens zwei offene Vorschläge auswählen.");
        var primary = list.OrderBy(x => x.SourceDate).First();
        // Zuordnungen vom ersten Vorschlag übernehmen, der eine hat
        primary.CompanyId ??= list.FirstOrDefault(x => x.CompanyId != null)?.CompanyId;
        primary.ContactId ??= list.FirstOrDefault(x => x.ContactId != null && x.CompanyId == primary.CompanyId)?.ContactId;
        foreach (var o in list.Where(x => x.Id != primary.Id))
        {
            o.Status = SuggestionStatus.Zusammengefasst;
            o.MergedIntoId = primary.Id;
        }
        // Bereits früher in einen der Vorschläge zusammengefasste auf den neuen Hauptvorschlag umhängen
        var otherIds = list.Where(x => x.Id != primary.Id).Select(x => x.Id).ToList();
        foreach (var c in await db.TicketSuggestions.Where(x => x.MergedIntoId != null && otherIds.Contains(x.MergedIntoId.Value)).ToListAsync())
            c.MergedIntoId = primary.Id;
        await db.SaveChangesAsync();
        events.RaiseData();
        return primary;
    }
}
