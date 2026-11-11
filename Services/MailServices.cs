using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using QuickHelpDesk.Data;
using QuickHelpDesk.Models;

namespace QuickHelpDesk.Services;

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
            throw new InvalidOperationException("Kein Versandkonto konfiguriert (Einstellungen).");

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

    /// <summary>Holt ungelesene Mails aus dem Ã¼berwachten Postfach.</summary>
    /// <param name="rescanFrom">Erneut durchsuchen: ignoriert den UID-Merker und prüft alle Mails ab diesem Datum (vorhandene werden per Message-ID erkannt).</param>
    public async Task<PollResult> PollAsync(CancellationToken ct = default, DateTime? rescanFrom = null)
    {
        var s = await settings.GetAsync();
        if (!s.ImapEnabled || string.IsNullOrEmpty(s.ImapHost) || string.IsNullOrEmpty(s.ImapUser))
            return LastResult = new(0, new() { "Postfach-Überwachung ist in den Einstellungen nicht aktiviert oder unvollständig." }, null);
        int count = 0;
        report = new();
        try
        {
            using var imap = new ImapClient();
            await imap.ConnectAsync(s.ImapHost, s.ImapPort, SecureSocketOptions.Auto, ct);
            imap.AuthenticationMechanisms.Remove("NTLM"); imap.AuthenticationMechanisms.Remove("GSSAPI");
            await imap.AuthenticateAsync(s.ImapUser?.Trim(), settings.Unprotect(s.ImapPasswordEnc) ?? "", ct);
            var folder = string.IsNullOrEmpty(s.ImapFolder) || s.ImapFolder == "INBOX" ? imap.Inbox : await imap.GetFolderAsync(s.ImapFolder, ct);
            // Nur lesend öffnen: der Gelesen-Status im Postfach bleibt unverändert (gemeinsam genutzte Postfächer).
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

            // Startdatum: ohne Angabe gilt "ab erstem Abruf" – alte Mails werden nicht zu Vorschlägen.
            s.ImapSinceDate ??= DateTime.Now;
            // UIDVALIDITY geändert (Ordner neu aufgebaut) -> UID-Merker verwerfen; Duplikate verhindert die Message-ID-Prüfung.
            if (s.ImapUidValidity != folder.UidValidity) { s.ImapUidValidity = folder.UidValidity; s.ImapLastUid = null; }

            var from = rescanFrom ?? s.ImapSinceDate.Value;
            SearchQuery query = SearchQuery.DeliveredAfter(from.Date.AddDays(-1));
            if (rescanFrom == null && s.ImapLastUid is long last)
                query = query.And(SearchQuery.Uids(new UniqueIdRange(new UniqueId((uint)last + 1), UniqueId.MaxValue)));

            var uids = (await folder.SearchAsync(query, ct)).Where(u => rescanFrom != null || !(s.ImapLastUid is long l && u.Id <= l)).OrderBy(u => u.Id).ToList();
            report.Add(rescanFrom != null
                ? $"Ordner „{folder.FullName}“: {folder.Count} Mail(s) insgesamt, {uids.Count} seit {from:d} werden erneut geprüft."
                : $"Ordner „{folder.FullName}“: {folder.Count} Mail(s) insgesamt, {uids.Count} neue seit dem letzten Abruf (Startdatum {s.ImapSinceDate:g}).");
            string? mailError = null;
            foreach (var uid in uids)
            {
                var m = await folder.GetMessageAsync(uid, ct); // MailKit lädt per BODY.PEEK -> kein \Seen
                if (m.Date == DateTimeOffset.MinValue || m.Date.LocalDateTime >= from)
                {
                    try
                    {
                        if (await ProcessIncomingAsync(m, null) != null) count++;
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
                if (s.ImapLastUid is not long prev || uid.Id > prev) s.ImapLastUid = uid.Id;
            }
            await imap.DisconnectAsync(true, ct);
            s.ImapLastError = mailError;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "IMAP-Abruf fehlgeschlagen");
            s.ImapLastError = ex.GetBaseException().Message;
            Report("FEHLER beim Abruf: " + s.ImapLastError);
        }
        s.ImapLastPoll = DateTime.Now;
        await settings.SavePollStateAsync(s);
        var result = new PollResult(count, report, s.ImapLastError);
        report = null;
        return LastResult = result;
    }

    /// <summary>Import einer .eml-Datei (z.B. per Drag &amp; Drop auf eine Firma oder ein Ticket).</summary>
    public async Task<EmailMessage?> ImportEmlAsync(Stream eml, int? companyId, int? ticketId)
    {
        var m = await MimeMessage.LoadAsync(eml);
        return await ProcessIncomingAsync(m, companyId, ticketId, createSuggestion: false);
    }

    public async Task<EmailMessage?> ProcessIncomingAsync(MimeMessage m, int? forcedCompanyId, int? forcedTicketId = null, bool createSuggestion = true)
    {
        await using var db = await dbf.CreateDbContextAsync();
        string who = $"{m.From.Mailboxes.FirstOrDefault()?.Address} – „{m.Subject}“";
        if (!string.IsNullOrEmpty(m.MessageId))
        {
            var existing = await db.Emails.Where(x => x.MessageId == m.MessageId).Select(x => new { x.Id, x.TicketId, x.CompanyId }).FirstOrDefaultAsync();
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

    [GeneratedRegex(@"\[T-(\d+)\]")]
    private static partial Regex TagRegex();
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
