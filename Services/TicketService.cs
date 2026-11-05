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

    /// <summary>Vorschlag annehmen: ggf. Firma/Ansprechpartner anlegen, Ticket erzeugen und E-Mail verknüpfen.</summary>
    public async Task<Ticket> AcceptSuggestionAsync(TicketSuggestion sug, bool createCompany, bool createContact, string? userId)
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
            AssignedUserId = company?.PrimarySupportUserId ?? userId
        };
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
