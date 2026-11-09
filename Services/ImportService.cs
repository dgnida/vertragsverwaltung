using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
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
        foreach (var r in rows)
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
            ct.Username = Get(r, "username", "benutzername", "benutzer", "login", "user") ?? ct.Username;
        }
        await db.SaveChangesAsync();
        events.RaiseData();
        return new(c, u, s, err);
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

    /// <summary>Wissensdatenbank: Titel, Kategorie, Stichworte, Betreff, Text. Vorhandene Artikel (gleicher Titel) werden aktualisiert.</summary>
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
