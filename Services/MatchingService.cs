using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Vertragsverwaltung.Data;
using Vertragsverwaltung.Models;

namespace Vertragsverwaltung.Services;

/// <summary>Ordnet E-Mail-Adressen und Telefonnummern Firmen/Ansprechpartnern zu.</summary>
public partial class MatchingService(IDbContextFactory<ApplicationDbContext> dbf)
{
    static readonly HashSet<string> FreeMail = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com","googlemail.com","gmx.de","gmx.net","gmx.at","gmx.ch","web.de","t-online.de","yahoo.com","yahoo.de",
        "outlook.com","outlook.de","hotmail.com","hotmail.de","live.com","live.de","icloud.com","me.com","aol.com",
        "freenet.de","arcor.de","posteo.de","mailbox.org","proton.me","protonmail.com","online.de","ionos.de"
    };

    public static string Domain(string email) => email.Contains('@') ? email.Split('@')[1].Trim().ToLowerInvariant() : "";
    public static bool IsFreeMail(string email) => FreeMail.Contains(Domain(email));

    /// <summary>Normalisiert Telefonnummern: nur Ziffern, ohne Länder-/Verkehrsausscheidungsziffer (DE).</summary>
    public static string NormalizePhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) return "";
        var p = phone.Trim();
        p = Regex.Replace(p, @"\(0\)", "");
        var digits = new string(p.Where(char.IsDigit).ToArray());
        if (p.StartsWith('+')) digits = "00" + digits;
        if (digits.StartsWith("0049")) digits = digits[4..];
        else if (digits.StartsWith("00")) return digits; // Ausland
        else if (digits.StartsWith('0')) digits = digits[1..];
        return digits;
    }

    public record MatchResult(Company? Company, Contact? Contact);

    public async Task<MatchResult> MatchEmailAsync(string email)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var e = email.Trim().ToLowerInvariant();
        var contact = await db.Contacts.Include(c => c.Company).FirstOrDefaultAsync(c => c.Email != null && c.Email.ToLower() == e);
        if (contact != null) return new(contact.Company, contact);
        var dom = Domain(e);
        if (string.IsNullOrEmpty(dom) || IsFreeMail(e)) return new(null, null);
        var companies = await db.Companies.Where(c => c.Domains != null && c.Domains.ToLower().Contains(dom)).ToListAsync();
        var company = companies.FirstOrDefault(c => c.Domains!.Split(';', ',', ' ').Any(d => d.Trim().Equals(dom, StringComparison.OrdinalIgnoreCase)));
        if (company == null)
        {
            // Fallback: Domäne aus E-Mail-Adressen vorhandener Ansprechpartner
            var c2 = await db.Contacts.Include(c => c.Company).FirstOrDefaultAsync(c => c.Email != null && c.Email.ToLower().EndsWith("@" + dom));
            company = c2?.Company;
        }
        return new(company, null);
    }

    public async Task<MatchResult> MatchPhoneAsync(string number)
    {
        var n = NormalizePhone(number);
        if (n.Length < 5) return new(null, null);
        await using var db = await dbf.CreateDbContextAsync();
        // In SQLite lässt sich die Normalisierung nicht übersetzen -> im Speicher (für übliche Datenmengen ausreichend)
        var contacts = await db.Contacts.Include(c => c.Company).Where(c => c.Phone != null || c.Mobile != null).ToListAsync();
        var contact = contacts.FirstOrDefault(c => NormalizePhone(c.Phone) == n || NormalizePhone(c.Mobile) == n);
        if (contact != null) return new(contact.Company, contact);
        var companies = await db.Companies.Where(c => c.Phone != null).ToListAsync();
        var company = companies.FirstOrDefault(c => NormalizePhone(c.Phone) == n);
        // Zentrale mit Durchwahl: gleicher Präfix (Nummer ohne die letzten Ziffern)
        company ??= companies.Where(c => NormalizePhone(c.Phone).Length >= 6)
                             .FirstOrDefault(c => n.StartsWith(TrimExtension(NormalizePhone(c.Phone))));
        return new(company, null);
    }

    static string TrimExtension(string normalized) => normalized.Length > 7 ? normalized[..^2] : normalized;

    /// <summary>Firmenname aus Domäne raten: "mueller-gmbh.de" -> "Mueller GmbH".</summary>
    public static string GuessCompanyName(string domain)
    {
        var name = domain.Split('.')[0];
        if (domain.Split('.').Length > 2) name = domain.Split('.')[^2];
        name = name.Replace('-', ' ').Replace('_', ' ');
        var ti = CultureInfo.GetCultureInfo("de-DE").TextInfo;
        name = ti.ToTitleCase(name);
        return Regex.Replace(name, @"\b(Gmbh|Ag|Kg|Ug|Ohg|Mbh)\b", m => m.Value.ToUpperInvariant() switch
        {
            "GMBH" => "GmbH", "MBH" => "mbH", var x => x
        });
    }

    /// <summary>Name aus Anzeigename oder lokalem Teil ("max.mustermann@") ableiten.</summary>
    public static (string? First, string Last) GuessPersonName(string? displayName, string email)
    {
        var src = displayName;
        if (string.IsNullOrWhiteSpace(src) || src.Contains('@'))
            src = email.Split('@')[0].Replace('.', ' ').Replace('_', ' ').Replace('-', ' ');
        src = src.Trim().Trim('"', '\'');
        if (src.Contains(','))
        {
            var p = src.Split(',', 2);
            return (Cap(p[1].Trim()), Cap(p[0].Trim()));
        }
        var parts = src.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) return (null, Cap(parts[0]));
        return (Cap(string.Join(' ', parts[..^1])), Cap(parts[^1]));
    }

    static string Cap(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];

    /// <summary>Sucht eine Telefonnummer in der Signatur.</summary>
    public static string? ExtractPhone(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var m = PhoneRegex().Match(text);
        return m.Success ? m.Groups["num"].Value.Trim() : null;
    }

    [GeneratedRegex(@"(?:Tel(?:efon)?\.?|Phone|Fon|T\.|Mobil|Mobile|M\.)\s*:?\s*(?<num>\+?[\d][\d\s/\-\(\)]{6,}\d)", RegexOptions.IgnoreCase)]
    private static partial Regex PhoneRegex();
}
