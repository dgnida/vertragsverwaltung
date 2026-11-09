using Microsoft.EntityFrameworkCore;
using QuickHelpDesk.Data;
using QuickHelpDesk.Models;

namespace QuickHelpDesk.Services;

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

    /// <summary>Vorschlag an ein bestehendes Ticket anhängen (E-Mail wird Teil des Ticket-Verlaufs).</summary>
    public async Task<Ticket> AttachSuggestionAsync(TicketSuggestion sug, int ticketId, bool createContact, string? userId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var s = await db.TicketSuggestions.Include(x => x.EmailMessage).FirstAsync(x => x.Id == sug.Id);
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

        if (s.EmailMessage != null) { s.EmailMessage.TicketId = t.Id; s.EmailMessage.CompanyId = t.CompanyId; }
        if (!t.IsOpen || t.Status == TicketStatus.Wartend) { t.Status = TicketStatus.InBearbeitung; t.ClosedAt = null; }
        t.ContactId ??= contactId;
        s.Status = SuggestionStatus.Angenommen;
        s.CreatedTicketId = t.Id;
        s.CompanyId = t.CompanyId; s.ContactId = contactId;
        await db.SaveChangesAsync();

        if (t.AssignedUserId != null && t.AssignedUserId != userId)
            await notify.NotifyAsync(t.AssignedUserId, $"Neue E-Mail zu {t.Number}", s.EmailMessage?.Subject, $"tickets/{t.Id}");
        events.RaiseData();
        return t;
    }

    /// <summary>Vorschlag annehmen: ggf. Firma/Ansprechpartner anlegen, Ticket erzeugen und E-Mail verknüpfen.</summary>
    /// <param name="asClosed">true = nur zur Dokumentation übernehmen: Ticket wird direkt als erledigt angelegt.</param>
    public async Task<Ticket> AcceptSuggestionAsync(TicketSuggestion sug, bool createCompany, bool createContact, string? userId, bool asClosed = false)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var s = await db.TicketSuggestions.Include(x => x.EmailMessage).FirstAsync(x => x.Id == sug.Id);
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
        var company = companyId != null ? await db.Companies.FindAsync(companyId) : null;
        var t = new Ticket
        {
            Title = string.IsNullOrWhiteSpace(sug.SuggestedTitle) ? "Support-Ticket" : sug.SuggestedTitle!,
            Description = s.EmailMessage?.BodyText,
            CompanyId = companyId, ContactId = contactId, Source = TicketSource.Email,
            AssignedUserId = asClosed ? userId : company?.PrimarySupportUserId ?? userId
        };
        if (asClosed) { t.Status = TicketStatus.Erledigt; t.ClosedAt = DateTime.Now; }
        db.Tickets.Add(t);
        await db.SaveChangesAsync();
        if (s.EmailMessage != null) { s.EmailMessage.TicketId = t.Id; s.EmailMessage.CompanyId = companyId; }
        s.Status = SuggestionStatus.Angenommen;
        s.CreatedTicketId = t.Id;
        s.CompanyId = companyId; s.ContactId = contactId;
        await db.SaveChangesAsync();
        events.RaiseData();
        return t;
    }
}
