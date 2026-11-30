using Microsoft.EntityFrameworkCore;
using Vertragsverwaltung.Data;
using Vertragsverwaltung.Models;

namespace Vertragsverwaltung.Services;

/// <summary>Absender-Blacklist und Zuordnungsregeln für eingehende E-Mails.</summary>
public class SuggestionRuleService(IDbContextFactory<ApplicationDbContext> dbf, AppEvents events)
{
    // ---------- Blacklist ----------

    /// <summary>Normalisiert einen Eintrag: "max@firma.de" bleibt, "firma.de" / "*@firma.de" / "@firma.de" -> "@firma.de".</summary>
    public static string NormalizePattern(string pattern)
    {
        var p = pattern.Trim().Trim('<', '>').ToLowerInvariant();
        if (p.StartsWith("*@")) p = p[1..];
        if (!p.Contains('@')) p = "@" + p;
        return p;
    }

    public static bool Matches(string pattern, string email)
    {
        var e = email.Trim().ToLowerInvariant();
        var p = NormalizePattern(pattern);
        return p.StartsWith('@') ? e.EndsWith(p) : e == p;
    }

    public async Task<bool> IsBlacklistedAsync(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        await using var db = await dbf.CreateDbContextAsync();
        var list = await db.SenderBlacklist.Select(x => x.Pattern).ToListAsync();
        return list.Any(p => Matches(p, email));
    }

    /// <summary>Sperrt Adresse oder Domäne und lehnt alle offenen Vorschläge dieses Absenders ab.</summary>
    public async Task<int> BlockAsync(string pattern, string? note)
    {
        var p = NormalizePattern(pattern);
        if (p.Length < 3) throw new InvalidOperationException("Ungültige Adresse/Domäne.");
        await using var db = await dbf.CreateDbContextAsync();
        if (!await db.SenderBlacklist.AnyAsync(x => x.Pattern == p))
            db.SenderBlacklist.Add(new SenderBlacklistEntry { Pattern = p, Note = note });
        var open = await db.TicketSuggestions.Include(s => s.EmailMessage).Where(s => s.Status == SuggestionStatus.Offen).ToListAsync();
        int rejected = 0;
        foreach (var s in open.Where(s => s.EmailMessage != null && Matches(p, s.EmailMessage.From)))
        {
            s.Status = SuggestionStatus.Abgelehnt; rejected++;
        }
        await db.SaveChangesAsync();
        events.RaiseData();
        return rejected;
    }

    // ---------- Regeln ----------

    public static readonly (string Field, string Label)[] CompanyFields =
    {
        ("Name", "Firmenname"), ("Domains", "Domänen"), ("City", "Ort"), ("Zip", "PLZ"), ("Phone", "Telefon"), ("Website", "Website"), ("Notes", "Notizen")
    };

    public static readonly (string Field, string Label)[] ContactFields =
    {
        ("LastName", "Nachname"), ("FullName", "Vor- und Nachname"), ("Email", "E-Mail"), ("Phone", "Telefon"), ("Mobile", "Mobil"), ("Position", "Position"), ("Username", "Username")
    };

    public record RuleHit(SuggestionRule Rule, int? CompanyId, int? ContactId);

    static string? CompanyValue(Company c, string? f) => f switch
    {
        "Name" => c.Name, "Domains" => c.Domains, "City" => c.City, "Zip" => c.Zip, "Phone" => c.Phone, "Website" => c.Website, "Notes" => c.Notes, _ => null
    };

    static string? ContactValue(Contact c, string? f) => f switch
    {
        "LastName" => c.LastName, "FullName" => c.FullName, "Email" => c.Email, "Phone" => c.Phone, "Mobile" => c.Mobile, "Position" => c.Position, "Username" => c.Username, _ => null
    };

    /// <summary>Mehrwertige Felder (Domänen, Notizen) werden an ; , und Zeilenumbrüchen getrennt; zu kurze Werte (&lt; 3 Zeichen) werden ignoriert.</summary>
    static IEnumerable<string> Values(string? v) =>
        (v ?? "").Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(x => x.Length >= 3);

    static bool Contains(string text, string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);

    static string SearchText(SuggestionRule r, string from, string? fromName, string? subject, string? body) => r.SearchIn switch
    {
        RuleSearchIn.Absender => $"{fromName} <{from}>",
        RuleSearchIn.BetreffUndText => $"{subject}\n{body}",
        _ => subject ?? ""
    };

    /// <summary>Erste passende aktive Regel (nach Reihenfolge).</summary>
    public async Task<RuleHit?> EvaluateAsync(string from, string? fromName, string? subject, string? body)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var rules = await db.SuggestionRules.Where(r => r.Enabled).OrderBy(r => r.SortOrder).ThenBy(r => r.Id).ToListAsync();
        if (rules.Count == 0) return null;
        List<Company>? companies = null; List<Contact>? contacts = null;
        foreach (var r in rules)
        {
            var text = SearchText(r, from, fromName, subject, body);
            if (string.IsNullOrWhiteSpace(text)) continue;
            switch (r.MatchType)
            {
                case RuleMatchType.Schlagwort:
                    if (r.TargetCompanyId != null && (r.Keyword ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(k => Contains(text, k)))
                        return new(r, r.TargetCompanyId, null);
                    break;
                case RuleMatchType.Firmenfeld:
                    companies ??= await db.Companies.AsNoTracking().ToListAsync();
                    var co = companies.Where(c => r.TargetCompanyId == null || c.Id == r.TargetCompanyId)
                        .FirstOrDefault(c => Values(CompanyValue(c, r.FieldName)).Any(v => Contains(text, v)));
                    if (co != null) return new(r, co.Id, null);
                    break;
                case RuleMatchType.Ansprechpartnerfeld:
                    contacts ??= await db.Contacts.AsNoTracking().ToListAsync();
                    var ct = contacts.Where(c => r.TargetCompanyId == null || c.CompanyId == r.TargetCompanyId)
                        .FirstOrDefault(c => Values(ContactValue(c, r.FieldName)).Any(v => Contains(text, v)));
                    if (ct != null) return new(r, ct.CompanyId, ct.Id);
                    break;
            }
        }
        return null;
    }
}
