using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using Vertragsverwaltung.Data;
using Vertragsverwaltung.Models;

namespace Vertragsverwaltung.Services;

public class DraftAttachment
{
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public byte[] Data { get; set; } = Array.Empty<byte>();
}

public class EmailDraft
{
    public string To { get; set; } = "";
    public string? Cc { get; set; }
    public string Subject { get; set; } = "";
    public string BodyHtml { get; set; } = "";
    public int? TicketId { get; set; }
    public int? CompanyId { get; set; }
    public int? ReplyToEmailId { get; set; }
    public List<DraftAttachment> Attachments { get; set; } = new();
}

public partial class MailService(IDbContextFactory<ApplicationDbContext> dbf, SettingsService settings,
    MatchingService matcher, NotificationHub notify, AppEvents events, ILogger<MailService> log,
    SuggestionRuleService rules, TicketService tickets)
{
    static string SmtpLogin(AppSettings s) => (string.IsNullOrWhiteSpace(s.SmtpUser) ? s.SenderAddress : s.SmtpUser)!.Trim();

    public static string TicketTag(int ticketId) => $"[T-{ticketId:00000}]";

    public async Task<EmailMessage> SendAsync(EmailDraft d, string? userId)
    {
        var s = await settings.GetForUserAsync(userId);
        if (string.IsNullOrEmpty(s.SmtpHost) || string.IsNullOrEmpty(s.SenderAddress))
            throw new InvalidOperationException("Kein persönliches E-Mail-Konto hinterlegt (Meine Einstellungen → E-Mail-Konto).");

        await using var db = await dbf.CreateDbContextAsync();
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(s.SenderName ?? s.SenderAddress, s.SenderAddress));
        msg.To.AddRange(InternetAddressList.Parse(d.To.Replace(';', ',')));
        if (!string.IsNullOrWhiteSpace(d.Cc)) msg.Cc.AddRange(InternetAddressList.Parse(d.Cc.Replace(';', ',')));

        var subject = d.Subject;
        if (d.TicketId.HasValue && !subject.Contains(TicketTag(d.TicketId.Value))) subject = $"{subject} {TicketTag(d.TicketId.Value)}";
        msg.Subject = subject;

        if (d.ReplyToEmailId.HasValue)
        {
            var orig = await db.Emails.FindAsync(d.ReplyToEmailId.Value);
            if (orig?.MessageId != null)
            {
                msg.InReplyTo = orig.MessageId;
                foreach (var r in (orig.References ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)) msg.References.Add(r);
                msg.References.Add(orig.MessageId);
            }
        }

        d.BodyHtml = StripLightTextColors(d.BodyHtml);
        var builder = new BodyBuilder { HtmlBody = d.BodyHtml, TextBody = HtmlToText(d.BodyHtml) };
        foreach (var a in d.Attachments) builder.Attachments.Add(a.FileName, a.Data, ContentType.Parse(a.ContentType));
        msg.Body = builder.ToMessageBody();
        msg.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(s.SenderAddress.Split('@').Last());

        using (var smtp = new SmtpClient())
        {
            await smtp.ConnectAsync(s.SmtpHost, s.SmtpPort, s.SmtpPort == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls);
            smtp.AuthenticationMechanisms.Remove("NTLM"); smtp.AuthenticationMechanisms.Remove("GSSAPI");
            await smtp.AuthenticateAsync(SmtpLogin(s), settings.Unprotect(s.SmtpPasswordEnc) ?? "");
            await smtp.SendAsync(msg);
            await smtp.DisconnectAsync(true);
        }

        if (s.SaveSentCopy) await SaveToSentAsync(s, msg);

        var e = new EmailMessage
        {
            Direction = MailDirection.Ausgehend, MessageId = msg.MessageId, InReplyTo = msg.InReplyTo,
            References = string.Join(' ', msg.References), From = s.SenderAddress, FromName = s.SenderName,
            To = d.To, Cc = d.Cc, Subject = subject, BodyHtml = d.BodyHtml, BodyText = builder.TextBody,
            Date = DateTime.Now, TicketId = d.TicketId, CompanyId = d.CompanyId, SentByUserId = userId,
            Attachments = d.Attachments.Select(a => new EmailAttachment { FileName = a.FileName, ContentType = a.ContentType, Data = a.Data }).ToList()
        };
        db.Emails.Add(e);
        await db.SaveChangesAsync();
        events.RaiseData();
        return e;
    }

    /// <summary>Legt die versendete Mail im Gesendet-Ordner des Absenderkontos ab (SMTP tut das nicht).
    /// Fehler werden nur protokolliert – der Versand selbst war bereits erfolgreich.</summary>
    async Task SaveToSentAsync(AppSettings s, MimeMessage msg)
    {
        try
        {
            var host = string.IsNullOrWhiteSpace(s.SentImapHost) ? s.ImapHost : s.SentImapHost;
            if (string.IsNullOrWhiteSpace(host)) return;
            using var imap = new ImapClient();
            await imap.ConnectAsync(host, s.SentImapPort > 0 ? s.SentImapPort : 993, SecureSocketOptions.Auto);
            imap.AuthenticationMechanisms.Remove("NTLM"); imap.AuthenticationMechanisms.Remove("GSSAPI");
            await imap.AuthenticateAsync(SmtpLogin(s), settings.Unprotect(s.SmtpPasswordEnc) ?? "");
            var folder = await FindSentFolderAsync(imap, s.SentFolder);
            if (folder == null) { log.LogWarning("Gesendet-Ordner nicht gefunden – Kopie nicht abgelegt"); return; }
            await folder.AppendAsync(msg, MessageFlags.Seen);
            await imap.DisconnectAsync(true);
        }
        catch (Exception ex) { log.LogError(ex, "Kopie in Gesendet-Ordner fehlgeschlagen"); }
    }

    static async Task<IMailFolder?> FindSentFolderAsync(ImapClient imap, string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
            return await imap.GetFolderAsync(name.Trim());
        if ((imap.Capabilities & (ImapCapabilities.SpecialUse | ImapCapabilities.XList)) != 0)
        {
            var sent = imap.GetFolder(SpecialFolder.Sent);
            if (sent != null) return sent;
        }
        var root = imap.GetFolder(imap.PersonalNamespaces[0]);
        var all = await root.GetSubfoldersAsync(true);
        string[] names = { "Gesendete Objekte", "Gesendet", "Sent Items", "Sent", "INBOX.Sent", "INBOX.Gesendet" };
        foreach (var n in names)
        {
            var f = all.FirstOrDefault(x => string.Equals(x.FullName, n, StringComparison.OrdinalIgnoreCase) || string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase));
            if (f != null) return f;
        }
        return null;
    }

    public async Task TestSmtpAsync(AppSettings s, string? password)
    {
        using var smtp = new SmtpClient();
        await smtp.ConnectAsync(s.SmtpHost, s.SmtpPort, s.SmtpPort == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls);
        smtp.AuthenticationMechanisms.Remove("NTLM"); smtp.AuthenticationMechanisms.Remove("GSSAPI");
            await smtp.AuthenticateAsync(SmtpLogin(s), password ?? "");
        await smtp.DisconnectAsync(true);
    }

    public async Task TestImapAsync(AppSettings s, string? password)
    {
        using var imap = new ImapClient();
        await imap.ConnectAsync(s.ImapHost, s.ImapPort, SecureSocketOptions.Auto);
        imap.AuthenticationMechanisms.Remove("NTLM"); imap.AuthenticationMechanisms.Remove("GSSAPI");
            await imap.AuthenticateAsync(s.ImapUser?.Trim(), password ?? "");
        await imap.DisconnectAsync(true);
    }

    /// <summary>Alle zu überwachenden Postfächer: das gemeinsame aus den Einstellungen und die persönlichen der Benutzer.</summary>
    public async Task<List<MailboxConfig>> GetMailboxesAsync()
    {
        var list = new List<MailboxConfig>();
        var s = await settings.GetAsync();
        if (s.ImapEnabled && !string.IsNullOrEmpty(s.ImapHost) && !string.IsNullOrEmpty(s.ImapUser))
            list.Add(new MailboxConfig
            {
                Label = $"Gemeinsames Postfach {s.ImapUser}", Host = s.ImapHost!, Port = s.ImapPort, User = s.ImapUser!.Trim(),
                Password = settings.Unprotect(s.ImapPasswordEnc), Folder = s.ImapFolder, SinceDate = s.ImapSinceDate,
                LastUid = s.ImapLastUid, UidValidity = s.ImapUidValidity, LastPoll = s.ImapLastPoll, LastError = s.ImapLastError
            });
        await using var db = await dbf.CreateDbContextAsync();
        foreach (var u in await db.Users.AsNoTracking().Where(u => u.ImapEnabled).ToListAsync())
        {
            var host = UserImapHost(u);
            var login = UserImapLogin(u);
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(login)) continue;
            list.Add(new MailboxConfig
            {
                Label = $"Postfach {u.Name} ({login})", OwnerUserId = u.Id, Host = host!, Port = u.ImapPort ?? 993, User = login!,
                Password = settings.Unprotect(u.ImapPasswordEnc ?? u.SmtpPasswordEnc), Folder = u.ImapFolder, SinceDate = u.ImapSinceDate,
                LastUid = u.ImapLastUid, UidValidity = u.ImapUidValidity, LastPoll = u.ImapLastPoll, LastError = u.ImapLastError
            });
        }
        return list;
    }

    /// <summary>IMAP-Server des persönlichen Postfachs (leer = Server für „Gesendet“).</summary>
    public static string? UserImapHost(ApplicationUser u) => (string.IsNullOrWhiteSpace(u.ImapHost) ? u.SentImapHost : u.ImapHost)?.Trim();
    /// <summary>IMAP-Benutzer des persönlichen Postfachs (leer = SMTP-Benutzer bzw. Absender-Adresse).</summary>
    public static string? UserImapLogin(ApplicationUser u) =>
        (!string.IsNullOrWhiteSpace(u.ImapUser) ? u.ImapUser : !string.IsNullOrWhiteSpace(u.SmtpUser) ? u.SmtpUser : u.SenderAddress)?.Trim();

    async Task SaveMailboxStateAsync(MailboxConfig m)
    {
        if (m.OwnerUserId == null)
        {
            await settings.SavePollStateAsync(new AppSettings
            {
                ImapLastPoll = m.LastPoll, ImapLastError = m.LastError, ImapLastUid = m.LastUid, ImapUidValidity = m.UidValidity, ImapSinceDate = m.SinceDate
            });
            return;
        }
        await using var db = await dbf.CreateDbContextAsync();
        await db.Users.Where(x => x.Id == m.OwnerUserId).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.ImapLastPoll, m.LastPoll)
            .SetProperty(x => x.ImapLastError, m.LastError)
            .SetProperty(x => x.ImapLastUid, m.LastUid)
            .SetProperty(x => x.ImapUidValidity, m.UidValidity)
            .SetProperty(x => x.ImapSinceDate, m.SinceDate));
    }

    /// <summary>Ruft alle überwachten Postfächer ab (gemeinsames und persönliche).</summary>
    /// <param name="rescanFrom">Erneut durchsuchen: ignoriert den UID-Merker und prüft alle Mails ab diesem Datum (vorhandene werden per Message-ID erkannt).</param>
    public async Task<PollResult> PollAsync(CancellationToken ct = default, DateTime? rescanFrom = null)
    {
        var boxes = await GetMailboxesAsync();
        if (boxes.Count == 0)
            return LastResult = new(0, new() { "Kein Postfach wird überwacht (Einstellungen → Gemeinsames Postfach bzw. Meine Einstellungen → E-Mail-Konto)." }, null);
        int count = 0;
        var lines = new List<string>();
        var errors = new List<string>();
        foreach (var box in boxes)
        {
            var r = await PollMailboxAsync(box, ct, rescanFrom);
            count += r.Count;
            if (boxes.Count > 1) lines.Add($"— {box.Label} —");
            lines.AddRange(r.Lines);
            if (r.Error != null) errors.Add(boxes.Count > 1 ? $"{box.Label}: {r.Error}" : r.Error);
        }
        return LastResult = new PollResult(count, lines, errors.Count == 0 ? null : string.Join(" | ", errors));
    }

    async Task<PollResult> PollMailboxAsync(MailboxConfig s, CancellationToken ct, DateTime? rescanFrom)
    {
        int count = 0;
        report = new();
        try
        {
            using var imap = new ImapClient();
            await imap.ConnectAsync(s.Host, s.Port, SecureSocketOptions.Auto, ct);
            imap.AuthenticationMechanisms.Remove("NTLM"); imap.AuthenticationMechanisms.Remove("GSSAPI");
            await imap.AuthenticateAsync(s.User, s.Password ?? "", ct);
            var folder = string.IsNullOrEmpty(s.Folder) || s.Folder == "INBOX" ? imap.Inbox : await imap.GetFolderAsync(s.Folder, ct);
            // Nur lesend öffnen: der Gelesen-Status im Postfach bleibt unverändert.
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

            // Startdatum: ohne Angabe gilt "ab erstem Abruf" – alte Mails werden nicht zu Vorschlägen.
            s.SinceDate ??= DateTime.Now;
            // UIDVALIDITY geändert (Ordner neu aufgebaut) -> UID-Merker verwerfen; Duplikate verhindert die Message-ID-Prüfung.
            if (s.UidValidity != folder.UidValidity) { s.UidValidity = folder.UidValidity; s.LastUid = null; }

            var from = rescanFrom ?? s.SinceDate.Value;
            SearchQuery query = SearchQuery.DeliveredAfter(from.Date.AddDays(-1));
            if (rescanFrom == null && s.LastUid is long last)
                query = query.And(SearchQuery.Uids(new UniqueIdRange(new UniqueId((uint)last + 1), UniqueId.MaxValue)));

            var uids = (await folder.SearchAsync(query, ct)).Where(u => rescanFrom != null || !(s.LastUid is long l && u.Id <= l)).OrderBy(u => u.Id).ToList();
            report.Add(rescanFrom != null
                ? $"Ordner „{folder.FullName}“: {folder.Count} Mail(s) insgesamt, {uids.Count} seit {from:d} werden erneut geprüft."
                : $"Ordner „{folder.FullName}“: {folder.Count} Mail(s) insgesamt, {uids.Count} neue seit dem letzten Abruf (Startdatum {s.SinceDate:g}).");
            string? mailError = null;
            foreach (var uid in uids)
            {
                var m = await folder.GetMessageAsync(uid, ct); // MailKit lädt per BODY.PEEK -> kein \Seen
                if (m.Date == DateTimeOffset.MinValue || m.Date.LocalDateTime >= from)
                {
                    try
                    {
                        if (await ProcessIncomingAsync(m, null, ownerUserId: s.OwnerUserId) != null) count++;
                    }
                    catch (Exception ex)
                    {
                        // UID nicht weiterschieben: die Mail wird beim nächsten Abruf erneut versucht
                        log.LogError(ex, "Verarbeitung der E-Mail {Subject} fehlgeschlagen", m.Subject);
                        mailError = $"„{m.Subject}“ von {m.From.Mailboxes.FirstOrDefault()?.Address}: {ex.GetBaseException().Message}";
                        Report("FEHLER " + mailError);
                        break;
                    }
                }
                else report.Add($"{m.From.Mailboxes.FirstOrDefault()?.Address} – „{m.Subject}“: übersprungen – Datum {m.Date.LocalDateTime:g} liegt vor dem Startdatum {from:g}");
                if (s.LastUid is not long prev || uid.Id > prev) s.LastUid = uid.Id;
            }
            await imap.DisconnectAsync(true, ct);
            s.LastError = mailError;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "IMAP-Abruf {Box} fehlgeschlagen", s.Label);
            s.LastError = ex.GetBaseException().Message;
            Report("FEHLER beim Abruf: " + s.LastError);
        }
        s.LastPoll = DateTime.Now;
        await SaveMailboxStateAsync(s);
        var result = new PollResult(count, report, s.LastError);
        report = null;
        return result;
    }

    /// <summary>Import einer .eml-Datei (z.B. per Drag &amp; Drop auf eine Firma oder ein Ticket).</summary>
    public async Task<EmailMessage?> ImportEmlAsync(Stream eml, int? companyId, int? ticketId)
    {
        var m = await MimeMessage.LoadAsync(eml);
        return await ProcessIncomingAsync(m, companyId, ticketId, createSuggestion: false);
    }

    // Dieselbe Mail kann in mehreren Postfächern liegen (Kunde schreibt an mehrere Mitarbeiter) –
    // Verarbeitung serialisieren, damit die Duplikatprüfung zuverlässig greift.
    static readonly SemaphoreSlim processLock = new(1, 1);

    /// <param name="ownerUserId">Inhaber des persönlichen Postfachs, aus dem die Mail stammt (wird benachrichtigt, wenn die Firma keinen vorrangigen Mitarbeiter hat).</param>
    public async Task<EmailMessage?> ProcessIncomingAsync(MimeMessage m, int? forcedCompanyId, int? forcedTicketId = null, bool createSuggestion = true, string? ownerUserId = null)
    {
        await processLock.WaitAsync();
        try { return await ProcessIncomingCoreAsync(m, forcedCompanyId, forcedTicketId, createSuggestion, ownerUserId); }
        finally { processLock.Release(); }
    }

    async Task<EmailMessage?> ProcessIncomingCoreAsync(MimeMessage m, int? forcedCompanyId, int? forcedTicketId, bool createSuggestion, string? ownerUserId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        string who = $"{m.From.Mailboxes.FirstOrDefault()?.Address} – „{m.Subject}“";
        // Duplikatprüfung (gleiche Mail an mehrere Mitarbeiter bzw. Postfächer): per Message-ID,
        // fehlt diese, über Absender + Betreff + Datum.
        {
            var fromAddr = m.From.Mailboxes.FirstOrDefault()?.Address ?? "";
            DateTime? date = m.Date == DateTimeOffset.MinValue ? null : m.Date.LocalDateTime;
            var existing = !string.IsNullOrEmpty(m.MessageId)
                ? await db.Emails.Where(x => x.MessageId == m.MessageId).Select(x => new { x.Id, x.TicketId, x.CompanyId }).FirstOrDefaultAsync()
                : date == null ? null
                : await db.Emails.Where(x => x.Direction == MailDirection.Eingehend && x.From == fromAddr && x.Subject == m.Subject && x.Date == date)
                    .Select(x => new { x.Id, x.TicketId, x.CompanyId }).FirstOrDefaultAsync();
            if (existing != null)
            {
                if (report != null)
                {
                    var sug = await db.TicketSuggestions.Where(x => x.EmailMessageId == existing.Id).Select(x => new { x.Status }).FirstOrDefaultAsync();
                    var where = existing.TicketId != null ? $"hängt an Ticket T-{existing.TicketId:00000}"
                        : sug != null ? $"Ticket-Vorschlag ist {sug.Status switch { SuggestionStatus.Offen => "offen", SuggestionStatus.Abgelehnt => "abgelehnt", SuggestionStatus.Zusammengefasst => "mit einem anderen Vorschlag zusammengefasst", _ => "angenommen" }}"
                        : existing.CompanyId != null ? "liegt ohne Ticket bei der Firma (E-Mails ohne Ticket)" : "liegt ohne Ticket und ohne Firma vor";
                    Report($"{who}: bereits vorhanden – {where}");
                }
                return null;
            }
        }

        var from = m.From.Mailboxes.FirstOrDefault();
        var e = new EmailMessage
        {
            Direction = MailDirection.Eingehend, MessageId = m.MessageId, InReplyTo = m.InReplyTo,
            References = string.Join(' ', m.References), From = from?.Address ?? "", FromName = from?.Name,
            To = string.Join(", ", m.To.Mailboxes.Select(x => x.Address)), Cc = string.Join(", ", m.Cc.Mailboxes.Select(x => x.Address)),
            Subject = m.Subject, BodyHtml = m.HtmlBody, BodyText = m.TextBody ?? HtmlToText(m.HtmlBody),
            Date = m.Date == DateTimeOffset.MinValue ? DateTime.Now : m.Date.LocalDateTime
        };
        foreach (var part in m.Attachments.OfType<MimePart>())
        {
            using var ms = new MemoryStream();
            await part.Content.DecodeToAsync(ms);
            e.Attachments.Add(new EmailAttachment { FileName = part.FileName ?? "anhang", ContentType = part.ContentType.MimeType, Data = ms.ToArray() });
        }

        // Thread-Zuordnung zu bestehendem Ticket
        int? ticketId = forcedTicketId;
        if (ticketId == null)
        {
            var refs = m.References.Append(m.InReplyTo).Where(x => !string.IsNullOrEmpty(x)).ToList();
            if (refs.Count > 0)
                ticketId = await db.Emails.Where(x => x.TicketId != null && refs.Contains(x.MessageId!)).Select(x => x.TicketId).FirstOrDefaultAsync();
            if (ticketId == null)
            {
                var tm = TagRegex().Match(m.Subject ?? "");
                if (tm.Success && int.TryParse(tm.Groups[1].Value, out var tid) && await db.Tickets.AnyAsync(t => t.Id == tid)) ticketId = tid;
            }
        }

        // Gesperrte Absender: neue Mails (ohne Bezug zu einem bestehenden Ticket) werden ignoriert
        if (ticketId == null && createSuggestion && await rules.IsBlacklistedAsync(e.From))
        {
            log.LogInformation("E-Mail von gesperrtem Absender {From} ignoriert", e.From);
            Report($"{who}: ignoriert – Absender steht auf der Sperrliste");
            return null;
        }

        var match = await matcher.MatchEmailAsync(e.From);
        // Zuordnungsregeln haben Vorrang vor der Absender-Zuordnung
        var hit = ticketId == null && createSuggestion && forcedCompanyId == null
            ? await rules.EvaluateAsync(e.From, e.FromName, e.Subject, e.BodyText) : null;
        if (hit != null)
        {
            var contact = hit.ContactId != null ? await db.Contacts.FindAsync(hit.ContactId)
                : match.Contact?.CompanyId == hit.CompanyId ? match.Contact
                : await db.Contacts.FirstOrDefaultAsync(c => c.CompanyId == hit.CompanyId && c.Email != null && c.Email.ToLower() == e.From.ToLower());
            match = new MatchingService.MatchResult(hit.CompanyId != null ? await db.Companies.FindAsync(hit.CompanyId) : null, contact);
        }
        e.CompanyId = forcedCompanyId ?? match.Company?.Id;
        e.TicketId = ticketId;
        db.Emails.Add(e);
        await db.SaveChangesAsync();

        if (ticketId != null)
        {
            var t = await db.Tickets.FindAsync(ticketId);
            if (t != null)
            {
                if (!t.IsOpen) t.Status = TicketStatus.InBearbeitung;
                if (t.Status == TicketStatus.Wartend) t.Status = TicketStatus.InBearbeitung;
                await db.SaveChangesAsync();
                await notify.NotifyPrimaryOrAllAsync(t.AssignedUserId, $"Neue Antwort zu {t.Number}", e.Subject, $"tickets/{t.Id}");
                Report($"{who}: als Antwort dem bestehenden Ticket {t.Number} zugeordnet (kein Vorschlag)");
            }
        }
        else if (createSuggestion)
        {
            var sug = new TicketSuggestion { EmailMessageId = e.Id, SuggestedTitle = e.Subject, CompanyId = match.Company?.Id, ContactId = match.Contact?.Id };
            if (match.Contact == null)
            {
                var (first, last) = MatchingService.GuessPersonName(e.FromName, e.From);
                sug.NewContactFirstName = first; sug.NewContactLastName = last; sug.NewContactEmail = e.From;
                sug.NewContactPhone = MatchingService.ExtractPhone(e.BodyText);
            }
            if (match.Company == null && !MatchingService.IsFreeMail(e.From))
            {
                var dom = MatchingService.Domain(e.From);
                sug.NewCompanyDomain = dom;
                sug.NewCompanyName = MatchingService.GuessCompanyName(dom);
            }
            string? notifyUser = null;
            if (match.Company != null) notifyUser = (await db.Companies.FindAsync(match.Company.Id))?.PrimarySupportUserId;
            notifyUser ??= ownerUserId; // aus persönlichem Postfach: Inhaber benachrichtigen
            sug.NotifyUserId = notifyUser;
            db.TicketSuggestions.Add(sug);
            await db.SaveChangesAsync();
            if (hit != null && hit.Rule.AutoCreateTicket && sug.CompanyId != null)
            {
                // Regel mit automatischer Übernahme: Ticket direkt anlegen (optional sofort erledigt)
                var t = await tickets.AcceptSuggestionAsync(sug, createCompany: false, createContact: hit.Rule.CreateContact, userId: null, asClosed: hit.Rule.AutoClose);
                if (!hit.Rule.AutoClose)
                    await notify.NotifyPrimaryOrAllAsync(t.AssignedUserId, $"Neues Ticket {t.Number} (Regel „{hit.Rule.Name}“)", $"{e.FromName ?? e.From}: {e.Subject}", $"tickets/{t.Id}");
                e.TicketId = t.Id;
                Report($"{who}: Regel „{hit.Rule.Name}“ – Ticket {t.Number} direkt angelegt{(hit.Rule.AutoClose ? " (erledigt)" : "")}");
            }
            else
            {
                await notify.NotifyPrimaryOrAllAsync(notifyUser, "Neuer Ticket-Vorschlag", $"{e.FromName ?? e.From}: {e.Subject}", $"suggestions?s={sug.Id}");
                Report($"{who}: Ticket-Vorschlag erstellt{(hit != null ? $" (Regel „{hit.Rule.Name}“)" : "")}");
            }
        }
        else Report($"{who}: importiert");
        events.RaiseData();
        return e;
    }

    // Abrufprotokoll (nur während PollAsync gefüllt)
    List<string>? report;
    void Report(string line)
    {
        if (report == null) return;
        report.Add(line);
        lock (recent)
        {
            recent.Insert(0, (DateTime.Now, line));
            if (recent.Count > 100) recent.RemoveAt(recent.Count - 1);
        }
    }

    static readonly List<(DateTime At, string Line)> recent = new();

    /// <summary>Was mit den zuletzt abgerufenen Mails passiert ist (automatischer und manueller Abruf, max. 100 Einträge seit Programmstart).</summary>
    public static List<(DateTime At, string Line)> RecentPollLog { get { lock (recent) return recent.ToList(); } }

    public record PollResult(int Count, List<string> Lines, string? Error);

    public static PollResult? LastResult { get; private set; }

    public static string HtmlToText(string? html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var t = Regex.Replace(html, @"<(br|/p|/div|/li|/tr)[^>]*>", "\n", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, "<style.*?</style>|<script.*?</script>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        t = Regex.Replace(t, "<[^>]+>", "");
        t = System.Net.WebUtility.HtmlDecode(t);
        return Regex.Replace(t, @"\n{3,}", "\n\n").Trim();
    }

    /// <summary>Entfernt helle Schriftfarben (weiß, mintgrün …), die beim Kopieren/Einfügen im Dunkelmodus in den Text geraten –
    /// beim Empfänger (heller Hintergrund) wäre dieser Text sonst kaum lesbar. Dunkle Farben (z. B. rote Hinweise) bleiben erhalten.</summary>
    public static string StripLightTextColors(string? html)
    {
        if (string.IsNullOrEmpty(html)) return html ?? "";
        html = Regex.Replace(html, @"(?<![\w-])color\s*:\s*([^;""']+);?", m => IsLightColor(m.Groups[1].Value) ? "" : m.Value, RegexOptions.IgnoreCase);
        html = Regex.Replace(html, @"\scolor\s*=\s*[""']?([^""'\s>]+)[""']?", m => IsLightColor(m.Groups[1].Value) ? "" : m.Value, RegexOptions.IgnoreCase);
        return Regex.Replace(html, @"\sstyle\s*=\s*""\s*""", "", RegexOptions.IgnoreCase);
    }

    static bool IsLightColor(string value)
    {
        var v = value.Trim().ToLowerInvariant().Replace("!important", "").Trim();
        double r, g, b;
        var rgb = Regex.Match(v, @"^rgba?\(\s*(\d+)[\s,]+(\d+)[\s,]+(\d+)");
        if (rgb.Success) { r = double.Parse(rgb.Groups[1].Value); g = double.Parse(rgb.Groups[2].Value); b = double.Parse(rgb.Groups[3].Value); }
        else if (Regex.IsMatch(v, "^#[0-9a-f]{3}$")) { r = Convert.ToInt32(new string(v[1], 2), 16); g = Convert.ToInt32(new string(v[2], 2), 16); b = Convert.ToInt32(new string(v[3], 2), 16); }
        else if (Regex.IsMatch(v, "^#[0-9a-f]{6}")) { r = Convert.ToInt32(v[1..3], 16); g = Convert.ToInt32(v[3..5], 16); b = Convert.ToInt32(v[5..7], 16); }
        else if (v.StartsWith("var(")) return true; // Theme-Variablen sind beim Empfänger ohnehin unbekannt
        else return v is "white" or "whitesmoke" or "snow" or "ivory" or "mintcream" or "honeydew" or "azure" or "aquamarine" or "lightgreen" or "palegreen" or "lightcyan" or "aliceblue" or "ghostwhite";
        var lum = (0.299 * r + 0.587 * g + 0.114 * b) / 255;
        return lum > 0.7;
    }

    [GeneratedRegex(@"\[T-(\d+)\]")]
    private static partial Regex TagRegex();
}

/// <summary>Ein überwachtes Postfach (gemeinsam oder persönlich) inkl. Abrufstatus.</summary>
public class MailboxConfig
{
    public string Label { get; set; } = "";
    /// <summary>null = gemeinsames Postfach aus den Einstellungen.</summary>
    public string? OwnerUserId { get; set; }
    public string Host { get; set; } = "";
    public int Port { get; set; } = 993;
    public string User { get; set; } = "";
    public string? Password { get; set; }
    public string? Folder { get; set; }
    public DateTime? SinceDate { get; set; }
    public long? LastUid { get; set; }
    public long? UidValidity { get; set; }
    public DateTime? LastPoll { get; set; }
    public string? LastError { get; set; }
}

public class MailPollingService(IServiceProvider sp, ILogger<MailPollingService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), ct);
        while (!ct.IsCancellationRequested)
        {
            int minutes = 2;
            try
            {
                using var scope = sp.CreateScope();
                var s = await scope.ServiceProvider.GetRequiredService<SettingsService>().GetAsync();
                minutes = Math.Max(1, s.ImapPollMinutes);
                await scope.ServiceProvider.GetRequiredService<MailService>().PollAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Mail-Polling"); }
            await Task.Delay(TimeSpan.FromMinutes(minutes), ct);
        }
    }
}
