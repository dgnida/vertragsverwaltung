using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Vertragsverwaltung.Data;
using Vertragsverwaltung.Models;

namespace Vertragsverwaltung.Services;

/// <summary>CSV-Import (Trennzeichen ; oder , automatisch, erste Zeile = Spaltenüberschriften, deutsch oder englisch).</summary>
public class ImportService(IDbContextFactory<ApplicationDbContext> dbf, AppEvents events, AiService ai)
{
    /// <summary>Leitet Vor- und Nachname aus einer Adresse nach dem Schema vorname.nachname@domain ab (sonst null).</summary>
    public static (string First, string Last)? NameFromEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var at = email.IndexOf('@');
        if (at <= 0) return null;
        var parts = email[..at].Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        static string Cap(string s) => string.Join("-", s.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant()));
        var first = Cap(parts[0]); var last = Cap(parts[^1]);
        if (first.Length < 2 || last.Length < 2 || first.Any(char.IsDigit) || last.Any(char.IsDigit)) return null;
        return (first, last);
    }

    public record ImportResult(int Created, int Updated, int Skipped, List<string> Errors, List<ContactConflict>? Conflicts = null);

    /// <summary>Abweichung zwischen vorhandenem und importiertem Wert; UseNew wird in der Auswahlmaske gesetzt.</summary>
    public class ContactConflict
    {
        public int ContactId { get; set; }
        public string ContactLabel { get; set; } = "";
        public string Field { get; set; } = "";
        public string Label { get; set; } = "";
        public string? OldValue { get; set; }
        public string? NewValue { get; set; }
        public bool UseNew { get; set; }
        internal Contact? Pending;
    }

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

    public Task<ImportResult> ImportCompaniesAsync(string csv) => ImportCompaniesAsync(ParseCsv(csv));

    public async Task<ImportResult> ImportCompaniesAsync(List<Dictionary<string, string>> rows)
    {
        await using var db = await dbf.CreateDbContextAsync();
        int c = 0, u = 0, s = 0; var err = new List<string>();
        foreach (var r in rows)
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

    public Task<ImportResult> ImportContactsAsync(string csv, int? fixedCompanyId = null) => ImportContactsAsync(ParseCsv(csv), fixedCompanyId);

    public async Task<ImportResult> ImportContactsAsync(List<Dictionary<string, string>> rows, int? fixedCompanyId = null)
    {
        await using var db = await dbf.CreateDbContextAsync();
        int c = 0, u = 0, s = 0; var err = new List<string>();
        var conflicts = new List<ContactConflict>();
        var needSalutation = new HashSet<Contact>();
        // E-Mail ist firmenübergreifend eindeutig (Groß-/Kleinschreibung egal) – auch innerhalb der Importdatei
        var byEmail = (await db.Contacts.Include(x => x.Company).Where(x => x.Email != null).ToListAsync())
            .GroupBy(x => x.Email!.Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.OrderBy(x => x.Id).First());
        var companies = await db.Companies.ToListAsync();

        Company GetOrCreateCompany(string name)
        {
            var co = companies.FirstOrDefault(x => x.Name.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (co == null) { co = new Company { Name = name.Trim() }; db.Companies.Add(co); companies.Add(co); }
            return co;
        }

        foreach (var r in rows)
        {
            var last = Get(r, "nachname", "name", "lastname", "last name")?.Trim();
            var email = Get(r, "email", "e-mail", "mail")?.Trim();
            var cname = Get(r, "firma", "company", "unternehmen")?.Trim();
            var first = Get(r, "vorname", "firstname", "first name")?.Trim();
            var salutation = Get(r, "anrede", "salutation")?.Trim();
            if (string.IsNullOrWhiteSpace(first)) first = null;
            if (string.IsNullOrWhiteSpace(last)) last = null;
            var derived = new HashSet<string>();
            if ((first == null || last == null) && NameFromEmail(email) is { } guess)
            {
                if (first == null) { first = guess.First; derived.Add("FirstName"); }
                if (last == null) { last = guess.Last; derived.Add("LastName"); }
            }
            var values = new (string Field, string Label, string? Value)[]
            {
                ("LastName", "Nachname", last),
                ("FirstName", "Vorname", first),
                ("Salutation", "Anrede", salutation),
                ("Phone", "Telefon", Get(r, "telefon", "phone", "tel")?.Trim()),
                ("Mobile", "Mobil", Get(r, "mobil", "handy", "mobile")?.Trim()),
                ("Position", "Position", Get(r, "position", "funktion", "title")?.Trim()),
                ("Username", "Username", Get(r, "username", "benutzername", "benutzer", "login", "user")?.Trim()),
            };

            if (email != null && byEmail.TryGetValue(email.ToLowerInvariant(), out var ct))
            {
                // Vorhandener Ansprechpartner: leere Felder ergänzen, echte Abweichungen zur Auswahl sammeln
                u++;
                var label = $"{ct.FullName} <{ct.Email}>";
                foreach (var (field, lbl, val) in values)
                {
                    if (string.IsNullOrWhiteSpace(val)) continue;
                    var old = GetField(ct, field);
                    if (string.IsNullOrWhiteSpace(old)) { SetField(ct, field, val); if (derived.Contains(field) && string.IsNullOrWhiteSpace(ct.Salutation)) needSalutation.Add(ct); }
                    else if (!derived.Contains(field) && !SameValue(field, old, val))
                        conflicts.Add(new ContactConflict { ContactId = ct.Id, ContactLabel = label, Field = field, Label = lbl, OldValue = old, NewValue = val, Pending = ct });
                }
                var targetCompany = fixedCompanyId != null ? companies.FirstOrDefault(x => x.Id == fixedCompanyId)?.Name : cname;
                var oldCompany = companies.FirstOrDefault(x => x.Id == ct.CompanyId)?.Name ?? ct.Company?.Name;
                if (targetCompany != null && !string.Equals(targetCompany.Trim(), oldCompany?.Trim(), StringComparison.OrdinalIgnoreCase))
                    conflicts.Add(new ContactConflict { ContactId = ct.Id, ContactLabel = label, Field = "Company", Label = "Firma", OldValue = oldCompany, NewValue = targetCompany, Pending = ct });
                continue;
            }

            if (last == null) { s++; continue; }
            int? companyId = fixedCompanyId;
            Company? newCo = null;
            if (companyId == null)
            {
                if (cname == null) { s++; err.Add($"{last}: keine Firma"); continue; }
                newCo = GetOrCreateCompany(cname);
            }
            ct = new Contact { LastName = last, Email = email };
            if (newCo != null) ct.Company = newCo; else ct.CompanyId = companyId!.Value;
            foreach (var (field, _, val) in values) if (!string.IsNullOrWhiteSpace(val)) SetField(ct, field, val);
            db.Contacts.Add(ct); c++;
            if (derived.Count > 0 && string.IsNullOrWhiteSpace(salutation) && !string.IsNullOrWhiteSpace(ct.FirstName)) needSalutation.Add(ct);
            if (email != null) byEmail[email.ToLowerInvariant()] = ct;
        }
        // Anrede für aus der E-Mail-Adresse abgeleitete Namen per KI bestimmen (falls KI eingerichtet)
        if (needSalutation.Count > 0)
        {
            try
            {
                if (await ai.IsConfiguredAsync())
                {
                    var map = await ai.GuessSalutationsAsync(needSalutation.Select(x => x.FirstName!).Distinct(StringComparer.OrdinalIgnoreCase));
                    foreach (var x in needSalutation)
                        if (string.IsNullOrWhiteSpace(x.Salutation) && map.TryGetValue(x.FirstName!, out var sal)) x.Salutation = sal;
                }
            }
            catch (Exception ex) { err.Add("Anrede per KI nicht ermittelt: " + ex.Message); }
        }
        await db.SaveChangesAsync();
        foreach (var x in conflicts) { x.ContactId = x.Pending!.Id; x.ContactLabel = $"{x.Pending.FullName} <{x.Pending.Email}>"; }
        events.RaiseData();
        return new(c, u, s, err, conflicts);
    }

    /// <summary>Übernimmt die in der Auswahlmaske gewählten neuen Werte.</summary>
    public async Task<int> ApplyContactConflictsAsync(IEnumerable<ContactConflict> chosen)
    {
        await using var db = await dbf.CreateDbContextAsync();
        int n = 0;
        foreach (var x in chosen.Where(x => x.UseNew))
        {
            var ct = await db.Contacts.FindAsync(x.ContactId);
            if (ct == null) continue;
            if (x.Field == "Company")
            {
                var name = x.NewValue!.Trim();
                var co = (await db.Companies.ToListAsync()).FirstOrDefault(c => c.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
                if (co == null) { co = new Company { Name = name }; db.Companies.Add(co); await db.SaveChangesAsync(); }
                ct.CompanyId = co.Id;
            }
            else SetField(ct, x.Field, x.NewValue);
            n++;
        }
        await db.SaveChangesAsync();
        events.RaiseData();
        return n;
    }

    static bool SameValue(string field, string a, string b) =>
        field is "Phone" or "Mobile"
            ? MatchingService.NormalizePhone(a) == MatchingService.NormalizePhone(b)
            : string.Equals(System.Text.RegularExpressions.Regex.Replace(a.Trim(), @"\s+", " "), System.Text.RegularExpressions.Regex.Replace(b.Trim(), @"\s+", " "), StringComparison.Ordinal);

    static string? GetField(Contact c, string f) => f switch
    {
        "LastName" => c.LastName, "FirstName" => c.FirstName, "Salutation" => c.Salutation, "Phone" => c.Phone,
        "Mobile" => c.Mobile, "Position" => c.Position, "Username" => c.Username, _ => null
    };

    static void SetField(Contact c, string f, string? v)
    {
        switch (f)
        {
            case "LastName": c.LastName = v ?? c.LastName; break;
            case "FirstName": c.FirstName = v; break;
            case "Salutation": c.Salutation = v; break;
            case "Phone": c.Phone = v; break;
            case "Mobile": c.Mobile = v; break;
            case "Position": c.Position = v; break;
            case "Username": c.Username = v; break;
        }
    }

    public async Task<ImportResult> ImportTicketsAsync(List<Dictionary<string, string>> rows)
    {
        await using var db = await dbf.CreateDbContextAsync();
        int c = 0, s = 0; var err = new List<string>();
        foreach (var r in rows)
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

    /// <summary>Wissensdatenbank: Titel, Kategorie, Unterkategorie, Produkt, Stichworte, Betreff, Text. Vorhandene Artikel (gleicher Titel) werden aktualisiert.</summary>
    public async Task<ImportResult> ImportKnowledgeAsync(List<Dictionary<string, string>> rows)
    {
        await using var db = await dbf.CreateDbContextAsync();
        int c = 0, u = 0, s = 0; var err = new List<string>();
        foreach (var r in rows)
        {
            var title = Get(r, "titel", "title", "name", "überschrift");
            if (title == null) { s++; continue; }
            var a = await db.KnowledgeArticles.FirstOrDefaultAsync(x => x.Title == title);
            if (a == null) { a = new KnowledgeArticle { Title = title }; db.KnowledgeArticles.Add(a); c++; } else u++;
            a.Category = Get(r, "kategorie", "category", "rubrik") ?? a.Category;
            a.SubCategory = Get(r, "unterkategorie", "unter-kategorie", "unter kategorie", "subkategorie", "subcategory") ?? a.SubCategory;
            a.Product = Get(r, "produkt", "product") ?? a.Product;
            a.Keywords = Get(r, "stichworte", "stichwörter", "schlagworte", "keywords", "tags") ?? a.Keywords;
            a.Subject = Get(r, "betreff", "subject") ?? a.Subject;
            var body = Get(r, "text", "inhalt", "body", "beschreibung", "antwort", "content");
            if (body != null) a.Body = Regex.IsMatch(body, @"<\w+[^>]*>") ? body : TextToHtml(body);
            a.UpdatedAt = DateTime.Now;
        }
        await db.SaveChangesAsync();
        events.RaiseData();
        return new(c, u, s, err);
    }

    static string TextToHtml(string t) =>
        string.Join("", System.Net.WebUtility.HtmlEncode(t.Replace("\r\n", "\n"))
            .Split("\n\n").Select(p => $"<p>{p.Replace("\n", "<br>")}</p>"));

    /// <summary>Liest CSV oder Excel (.xlsx) anhand Dateiname/Inhalt.</summary>
    public static List<Dictionary<string, string>> ParseFile(string fileName, byte[] data)
    {
        bool isZip = data.Length > 4 && data[0] == (byte)'P' && data[1] == (byte)'K';
        if (isZip) return XlsxReader.Read(data);
        if (fileName.EndsWith(".xls", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Das alte Excel-Format .xls wird nicht unterstützt – bitte in Excel als .xlsx speichern.");
        return ParseCsv(DecodeText(data));
    }

    /// <summary>UTF-8, sonst Windows-1252 (Excel-CSV).</summary>
    public static string DecodeText(byte[] data)
    {
        try { return new UTF8Encoding(false, true).GetString(data).TrimStart('﻿'); }
        catch { return Encoding.Latin1.GetString(data); }
    }
}

/// <summary>Minimaler .xlsx-Leser (erstes Tabellenblatt, erste nicht leere Zeile = Spaltenüberschriften) ohne Fremdbibliothek.</summary>
public static class XlsxReader
{
    static readonly System.Xml.Linq.XNamespace M = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    static readonly System.Xml.Linq.XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    static readonly System.Xml.Linq.XNamespace PR = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static List<Dictionary<string, string>> Read(byte[] data)
    {
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(data), System.IO.Compression.ZipArchiveMode.Read);
        System.Xml.Linq.XDocument? Load(string path)
        {
            var e = zip.Entries.FirstOrDefault(x => x.FullName.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (e == null) return null;
            using var s = e.Open();
            return System.Xml.Linq.XDocument.Load(s);
        }

        var shared = Load("xl/sharedStrings.xml")?.Root?.Elements(M + "si")
            .Select(si => string.Concat(si.Descendants(M + "t").Select(t => t.Value))).ToList() ?? new();

        // Zellstile mit Datums-Zahlenformat erkennen
        var dateStyles = new HashSet<int>();
        var styles = Load("xl/styles.xml");
        if (styles?.Root != null)
        {
            var customDate = styles.Root.Element(M + "numFmts")?.Elements(M + "numFmt")
                .Where(f => Regex.IsMatch(Regex.Replace((string?)f.Attribute("formatCode") ?? "", "\\[.*?\\]|\".*?\"", ""), "[dmyhsDMYHSjJtT]"))
                .Select(f => (int?)f.Attribute("numFmtId") ?? -1).ToHashSet() ?? new HashSet<int>();
            var xfs = styles.Root.Element(M + "cellXfs")?.Elements(M + "xf").ToList() ?? new();
            for (int i = 0; i < xfs.Count; i++)
            {
                var id = (int?)xfs[i].Attribute("numFmtId") ?? 0;
                if ((id >= 14 && id <= 22) || (id >= 45 && id <= 47) || customDate.Contains(id)) dateStyles.Add(i);
            }
        }

        // Erstes Tabellenblatt über workbook.xml + Relationen ermitteln
        var sheetPath = "xl/worksheets/sheet1.xml";
        var rid = (string?)Load("xl/workbook.xml")?.Root?.Element(M + "sheets")?.Elements(M + "sheet").FirstOrDefault()?.Attribute(R + "id");
        var target = (string?)Load("xl/_rels/workbook.xml.rels")?.Root?.Elements(PR + "Relationship")
            .FirstOrDefault(r => (string?)r.Attribute("Id") == rid)?.Attribute("Target");
        if (!string.IsNullOrEmpty(target)) sheetPath = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
        var sheet = Load(sheetPath) ?? throw new InvalidOperationException("Kein Tabellenblatt in der Excel-Datei gefunden.");

        var de = CultureInfo.GetCultureInfo("de-DE");
        var table = new List<Dictionary<int, string>>();
        foreach (var row in sheet.Descendants(M + "row"))
        {
            var cells = new Dictionary<int, string>();
            int next = 0;
            foreach (var c in row.Elements(M + "c"))
            {
                var col = ColumnIndex((string?)c.Attribute("r")) ?? next;
                next = col + 1;
                var type = (string?)c.Attribute("t");
                var v = c.Element(M + "v")?.Value;
                string val;
                if (type == "s") val = int.TryParse(v, out var si) && si < shared.Count ? shared[si] : "";
                else if (type == "inlineStr") val = string.Concat(c.Descendants(M + "t").Select(t => t.Value));
                else if (type == "b") val = v == "1" ? "ja" : "nein";
                else if ((type == null || type == "n") && v != null && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
                {
                    if (int.TryParse((string?)c.Attribute("s"), out var st) && dateStyles.Contains(st))
                    {
                        var dt = DateTime.FromOADate(num);
                        val = dt.TimeOfDay == TimeSpan.Zero ? dt.ToString("dd.MM.yyyy") : dt.ToString("dd.MM.yyyy HH:mm");
                    }
                    else val = num.ToString(de); // PLZ, Nummern ohne wissenschaftliche Notation
                }
                else val = v ?? "";
                cells[col] = val;
            }
            table.Add(cells);
        }
        var headerIdx = table.FindIndex(r => r.Values.Any(v => !string.IsNullOrWhiteSpace(v)));
        if (headerIdx < 0) return new();
        var header = table[headerIdx].ToDictionary(k => k.Key, k => k.Value.Trim().ToLowerInvariant());
        var result = new List<Dictionary<string, string>>();
        foreach (var r in table.Skip(headerIdx + 1))
        {
            if (r.Values.All(string.IsNullOrWhiteSpace)) continue;
            var d = new Dictionary<string, string>();
            foreach (var (col, name) in header)
                if (!string.IsNullOrEmpty(name) && !d.ContainsKey(name)) d[name] = r.TryGetValue(col, out var v) ? v.Trim() : "";
            result.Add(d);
        }
        return result;
    }

    static int? ColumnIndex(string? cellRef)
    {
        if (string.IsNullOrEmpty(cellRef)) return null;
        int n = 0, i = 0;
        for (; i < cellRef.Length && char.IsLetter(cellRef[i]); i++) n = n * 26 + (char.ToUpperInvariant(cellRef[i]) - 'A' + 1);
        return i == 0 ? null : n - 1;
    }
}
