using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using QuickHelpDesk.Data;
using QuickHelpDesk.Models;

namespace QuickHelpDesk.Services;

/// <summary>CSV-Import (Trennzeichen ; oder , automatisch, erste Zeile = Spaltenüberschriften, deutsch oder englisch).</summary>
public class ImportService(IDbContextFactory<ApplicationDbContext> dbf, AppEvents events)
{
    public record ImportResult(int Created, int Updated, int Skipped, List<string> Errors);

    public static List<Dictionary<string, string>> ParseCsv(string content)
    {
        var lines = SplitRecords(content);
        if (lines.Count == 0) return new();
        var sep = lines[0].Count(c => c == ';') >= lines[0].Count(c => c == ',') ? ';' : ',';
        var header = SplitLine(lines[0], sep).Select(h => h.Trim().ToLowerInvariant()).ToList();
        var rows = new List<Dictionary<string, string>>();
        foreach (var l in lines.Skip(1))
        {
            if (string.IsNullOrWhiteSpace(l)) continue;
            var vals = SplitLine(l, sep);
            var d = new Dictionary<string, string>();
            for (int i = 0; i < header.Count; i++) d[header[i]] = i < vals.Count ? vals[i].Trim() : "";
            rows.Add(d);
        }
        return rows;
    }

    static List<string> SplitRecords(string s)
    {
        var res = new List<string>(); var sb = new StringBuilder(); bool q = false;
        foreach (var c in s)
        {
            if (c == '"') q = !q;
            if ((c == '\n') && !q) { res.Add(sb.ToString().TrimEnd('\r')); sb.Clear(); }
            else sb.Append(c);
        }
        if (sb.Length > 0) res.Add(sb.ToString().TrimEnd('\r'));
        return res;
    }

    static List<string> SplitLine(string line, char sep)
    {
        var res = new List<string>(); var sb = new StringBuilder(); bool q = false;
        for (int i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"') { if (q && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; } else q = !q; }
            else if (c == sep && !q) { res.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        res.Add(sb.ToString());
        return res;
    }

    static string? Get(Dictionary<string, string> r, params string[] keys)
    {
        foreach (var k in keys) if (r.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v)) return v;
        return null;
    }

    public async Task<ImportResult> ImportCompaniesAsync(string csv)
    {
        await using var db = await dbf.CreateDbContextAsync();
        int c = 0, u = 0, s = 0; var err = new List<string>();
        foreach (var r in ParseCsv(csv))
        {
            var name = Get(r, "name", "firma", "firmenname", "company");
            if (name == null) { s++; continue; }
            var co = await db.Companies.FirstOrDefaultAsync(x => x.Name == name);
            if (co == null) { co = new Company { Name = name }; db.Companies.Add(co); c++; } else u++;
            co.Domains = Get(r, "domains", "domain", "domäne", "domaene") ?? co.Domains;
            co.Phone = Get(r, "telefon", "phone", "tel") ?? co.Phone;
            co.Street = Get(r, "straße", "strasse", "street", "adresse") ?? co.Street;
            co.Zip = Get(r, "plz", "zip", "postleitzahl") ?? co.Zip;
            co.City = Get(r, "ort", "stadt", "city") ?? co.City;
            co.Website = Get(r, "website", "web", "homepage", "url") ?? co.Website;
            co.Notes = Get(r, "notizen", "bemerkung", "notes") ?? co.Notes;
            if (string.IsNullOrEmpty(co.Domains) && !string.IsNullOrEmpty(co.Website))
                co.Domains = co.Website.Replace("https://", "").Replace("http://", "").Replace("www.", "").TrimEnd('/');
        }
        await db.SaveChangesAsync();
        events.RaiseData();
        return new(c, u, s, err);
    }

    public async Task<ImportResult> ImportContactsAsync(string csv, int? fixedCompanyId = null)
    {
        await using var db = await dbf.CreateDbContextAsync();
        int c = 0, u = 0, s = 0; var err = new List<string>();
        foreach (var r in ParseCsv(csv))
        {
            var last = Get(r, "nachname", "name", "lastname", "last name");
            if (last == null) { s++; continue; }
            int? companyId = fixedCompanyId;
            if (companyId == null)
            {
                var cname = Get(r, "firma", "company", "unternehmen");
                if (cname == null) { s++; err.Add($"{last}: keine Firma"); continue; }
                var co = await db.Companies.FirstOrDefaultAsync(x => x.Name == cname);
                if (co == null) { co = new Company { Name = cname }; db.Companies.Add(co); await db.SaveChangesAsync(); }
                companyId = co.Id;
            }
            var email = Get(r, "email", "e-mail", "mail");
            var ct = email != null ? await db.Contacts.FirstOrDefaultAsync(x => x.Email == email) : null;
            if (ct == null) { ct = new Contact { CompanyId = companyId.Value, LastName = last }; db.Contacts.Add(ct); c++; } else u++;
            ct.LastName = last;
            ct.FirstName = Get(r, "vorname", "firstname", "first name") ?? ct.FirstName;
            ct.Salutation = Get(r, "anrede", "salutation") ?? ct.Salutation;
            ct.Email = email ?? ct.Email;
            ct.Phone = Get(r, "telefon", "phone", "tel") ?? ct.Phone;
            ct.Mobile = Get(r, "mobil", "handy", "mobile") ?? ct.Mobile;
            ct.Position = Get(r, "position", "funktion", "title") ?? ct.Position;
        }
        await db.SaveChangesAsync();
        events.RaiseData();
        return new(c, u, s, err);
    }

    public async Task<ImportResult> ImportTicketsAsync(string csv)
    {
        await using var db = await dbf.CreateDbContextAsync();
        int c = 0, s = 0; var err = new List<string>();
        foreach (var r in ParseCsv(csv))
        {
            var title = Get(r, "titel", "title", "betreff", "subject");
            if (title == null) { s++; continue; }
            var t = new Ticket { Title = title, Source = TicketSource.Import, Description = Get(r, "beschreibung", "description", "text") };
            var cname = Get(r, "firma", "company");
            if (cname != null) t.CompanyId = (await db.Companies.FirstOrDefaultAsync(x => x.Name == cname))?.Id;
            var mail = Get(r, "ansprechpartner", "email", "contact");
            if (mail != null) t.ContactId = (await db.Contacts.FirstOrDefaultAsync(x => x.Email == mail))?.Id;
            if (Enum.TryParse<TicketStatus>(Get(r, "status") ?? "", true, out var st)) t.Status = st;
            if (Enum.TryParse<TicketPriority>(Get(r, "priorität", "prioritaet", "priority") ?? "", true, out var pr)) t.Priority = pr;
            t.Category = Get(r, "kategorie", "category");
            if (DateTime.TryParse(Get(r, "fällig", "faellig", "termin", "due", "duedate") ?? "", CultureInfo.GetCultureInfo("de-DE"), DateTimeStyles.None, out var due)) t.DueDate = due;
            if (DateTime.TryParse(Get(r, "erstellt", "created") ?? "", CultureInfo.GetCultureInfo("de-DE"), DateTimeStyles.None, out var cr)) t.CreatedAt = cr;
            db.Tickets.Add(t); c++;
        }
        await db.SaveChangesAsync();
        events.RaiseData();
        return new(c, 0, s, err);
    }
}
