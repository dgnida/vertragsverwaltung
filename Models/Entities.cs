using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;

namespace Vertragsverwaltung.Models;

public class ApplicationUser : IdentityUser
{
    public string? DisplayName { get; set; }
    /// <summary>NFON-Nebenstelle des Mitarbeiters (Anrufzuordnung und Click-to-Call).</summary>
    public string? PhoneExtension { get; set; }

    // Persönliches Versand-Konto (SMTP). Leere Absender-Adresse = globales Konto aus den Einstellungen.
    public string? SmtpHost { get; set; }
    public int? SmtpPort { get; set; }
    public string? SmtpUser { get; set; }
    public string? SmtpPasswordEnc { get; set; }
    public string? SenderAddress { get; set; }
    public string? SenderName { get; set; }
    public string? Signature { get; set; }
    public bool? SaveSentCopy { get; set; }
    public string? SentImapHost { get; set; }
    public int? SentImapPort { get; set; }
    public string? SentFolder { get; set; }

    // Persönliches Postfach überwachen (IMAP) -> Ticket-Vorschläge. Leere Felder = Werte des Versand-Kontos.
    public bool ImapEnabled { get; set; }
    public string? ImapHost { get; set; }
    public int? ImapPort { get; set; }
    public string? ImapUser { get; set; }
    public string? ImapPasswordEnc { get; set; }
    public string? ImapFolder { get; set; }
    public DateTime? ImapSinceDate { get; set; }
    public long? ImapLastUid { get; set; }
    public long? ImapUidValidity { get; set; }
    public DateTime? ImapLastPoll { get; set; }
    public string? ImapLastError { get; set; }

    /// <summary>Persönliche Click-to-Call-Vorlage (leer = globale Vorlage).</summary>
    public string? ClickToCallTemplate { get; set; }

    // Dashboard-Ansicht merken
    public int? DashboardCalendarView { get; set; }
    public bool DashboardOnlyMine { get; set; }

    public string Name => string.IsNullOrWhiteSpace(DisplayName) ? (UserName ?? "") : DisplayName!;
}

public class Company
{
    public int Id { get; set; }
    [Required] public string Name { get; set; } = "";
    /// <summary>E-Mail-DomÃ¤nen, durch ; getrennt (z.B. "firma.de;firma.com").</summary>
    public string? Domains { get; set; }
    public string? Phone { get; set; }
    public string? Street { get; set; }
    public string? Zip { get; set; }
    public string? City { get; set; }
    public string? Website { get; set; }
    public string? Notes { get; set; }
    public string? PrimarySupportUserId { get; set; }
    public ApplicationUser? PrimarySupportUser { get; set; }
    public int? DefaultContactId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public List<Contact> Contacts { get; set; } = new();
    public List<Ticket> Tickets { get; set; } = new();
}

public class Contact
{
    public int Id { get; set; }
    public int CompanyId { get; set; }
    public Company? Company { get; set; }
    public string? Salutation { get; set; }
    public string? FirstName { get; set; }
    [Required] public string LastName { get; set; } = "";
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Mobile { get; set; }
    public string? Position { get; set; }
    /// <summary>Benutzername des Ansprechpartners (z.B. Login in Kundensystemen); auch für Zuordnungsregeln.</summary>
    public string? Username { get; set; }
    public string FullName => $"{FirstName} {LastName}".Trim();
}

public enum TicketStatus { Neu, InBearbeitung, Wartend, Erledigt, Geschlossen }
public enum TicketPriority { Niedrig, Normal, Hoch, Kritisch }
public enum TicketSource { Manuell, Email, Telefon, Import, Vertrag }

public class Ticket
{
    public int Id { get; set; }
    public string Number => $"T-{Id:00000}";
    [Required] public string Title { get; set; } = "Support-Ticket";
    public string? Description { get; set; }
    public TicketStatus Status { get; set; } = TicketStatus.Neu;
    public TicketPriority Priority { get; set; } = TicketPriority.Normal;
    public TicketSource Source { get; set; } = TicketSource.Manuell;
    public int? CompanyId { get; set; }
    public Company? Company { get; set; }
    public int? ContactId { get; set; }
    public Contact? Contact { get; set; }
    public string? AssignedUserId { get; set; }
    public ApplicationUser? AssignedUser { get; set; }
    public string? Category { get; set; }
    public DateTime? DueDate { get; set; }
    public DateTime? DueDateEnd { get; set; }
    public double? TimeSpentHours { get; set; }
    /// <summary>Vertrag, zu dem das Ticket gehört (z.B. Vertragsverlängerung).</summary>
    public int? ContractId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime? ClosedAt { get; set; }
    public List<EmailMessage> Emails { get; set; } = new();
    public List<TicketNote> Notes { get; set; } = new();
    public List<TicketFile> Files { get; set; } = new();
    public bool IsOpen => Status != TicketStatus.Erledigt && Status != TicketStatus.Geschlossen;
}

public class TicketNote
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public string? UserId { get; set; }
    public ApplicationUser? User { get; set; }
    public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

/// <summary>Datei, die direkt an ein Ticket angehängt ist (unabhängig von E-Mails).</summary>
public class TicketFile
{
    public int Id { get; set; }
    public int TicketId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public byte[] Data { get; set; } = Array.Empty<byte>();
    public long Size { get; set; }
    public string? UserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public enum MailDirection { Eingehend, Ausgehend }

public class EmailMessage
{
    public int Id { get; set; }
    public MailDirection Direction { get; set; }
    public string? MessageId { get; set; }
    public string? InReplyTo { get; set; }
    public string? References { get; set; }
    public string From { get; set; } = "";
    public string? FromName { get; set; }
    public string? To { get; set; }
    public string? Cc { get; set; }
    public string? Subject { get; set; }
    public string? BodyHtml { get; set; }
    public string? BodyText { get; set; }
    public DateTime Date { get; set; } = DateTime.Now;
    public int? TicketId { get; set; }
    public Ticket? Ticket { get; set; }
    public int? CompanyId { get; set; }
    public Company? Company { get; set; }
    public string? SentByUserId { get; set; }
    public List<EmailAttachment> Attachments { get; set; } = new();
}

public class EmailAttachment
{
    public int Id { get; set; }
    public int EmailMessageId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public byte[] Data { get; set; } = Array.Empty<byte>();
}

public enum AiProvider { Anthropic, OpenAI, Gemini }

public enum SuggestionStatus { Offen, Angenommen, Abgelehnt, Zusammengefasst }

public class TicketSuggestion
{
    public int Id { get; set; }
    /// <summary>Quelle des Vorschlags: entweder eine E-Mail oder ein Anruf.</summary>
    public int? EmailMessageId { get; set; }
    public EmailMessage? EmailMessage { get; set; }
    public int? CallLogId { get; set; }
    public CallLog? CallLog { get; set; }
    public SuggestionStatus Status { get; set; } = SuggestionStatus.Offen;
    public int? CompanyId { get; set; }
    public Company? Company { get; set; }
    public int? ContactId { get; set; }
    public Contact? Contact { get; set; }
    public string? NewCompanyName { get; set; }
    public string? NewCompanyDomain { get; set; }
    public string? NewContactFirstName { get; set; }
    public string? NewContactLastName { get; set; }
    public string? NewContactEmail { get; set; }
    public string? NewContactPhone { get; set; }
    public string? SuggestedTitle { get; set; }
    public string? NotifyUserId { get; set; }
    public int? CreatedTicketId { get; set; }
    /// <summary>Gesetzt, wenn dieser Vorschlag in einem anderen Vorschlag aufgegangen ist.</summary>
    public int? MergedIntoId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>Zeitpunkt der Quelle (E-Mail-Datum bzw. Anrufzeit).</summary>
    public DateTime SourceDate => EmailMessage?.Date ?? CallLog?.At ?? CreatedAt;

    /// <summary>Text für die Ticket-Beschreibung.</summary>
    public string SourceText => EmailMessage?.BodyText
        ?? (CallLog != null ? $"Eingehender Anruf von {CallLog.CallerNumber} am {CallLog.At:g}" : "");
}

public class KnowledgeArticle
{
    public int Id { get; set; }
    [Required] public string Title { get; set; } = "";
    public string? Category { get; set; }
    /// <summary>Unter-Kategorie (abhängig von der Kategorie)</summary>
    public string? SubCategory { get; set; }
    public string? Product { get; set; }
    public string? Keywords { get; set; }
    public string? Subject { get; set; }
    public string Body { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

public class AppNotification
{
    public int Id { get; set; }
    public string UserId { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Message { get; set; }
    public string? Link { get; set; }
    public bool IsRead { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public class ChatMessage
{
    public int Id { get; set; }
    public string FromUserId { get; set; } = "";
    public string FromName { get; set; } = "";
    /// <summary>null = an alle</summary>
    public string? ToUserId { get; set; }
    public string Text { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public class CallLog
{
    public int Id { get; set; }
    public string CallerNumber { get; set; } = "";
    public string? CalledNumber { get; set; }
    public string? Extension { get; set; }
    public string? UserId { get; set; }
    public DateTime At { get; set; } = DateTime.Now;
    public int? CompanyId { get; set; }
    public Company? Company { get; set; }
    public int? ContactId { get; set; }
    public Contact? Contact { get; set; }
    public int? TicketId { get; set; }
}

/// <summary>Einzeilige Konfiguration (Id = 1). PasswÃ¶rter/SchlÃ¼ssel per DataProtection verschlÃ¼sselt.</summary>
public class AppSettings
{
    public int Id { get; set; } = 1;
    // Versand-Konto (SMTP)
    public string? SmtpHost { get; set; } = "smtp.ionos.de";
    public int SmtpPort { get; set; } = 587;
    public string? SmtpUser { get; set; }
    public string? SmtpPasswordEnc { get; set; }
    public string? SenderAddress { get; set; }
    public string? SenderName { get; set; } = "Technischer Support";
    public string? Signature { get; set; }
    /// <summary>Nach dem Versand eine Kopie per IMAP im Ordner "Gesendet" des Absenderkontos ablegen.</summary>
    public bool SaveSentCopy { get; set; } = true;
    public string? SentImapHost { get; set; } = "imap.ionos.de";
    public int SentImapPort { get; set; } = 993;
    /// <summary>Leer = automatisch erkennen (Gesendet/Sent).</summary>
    public string? SentFolder { get; set; }
    // Ãœberwachtes Konto (IMAP)
    public bool ImapEnabled { get; set; }
    public string? ImapHost { get; set; } = "imap.ionos.de";
    public int ImapPort { get; set; } = 993;
    public string? ImapUser { get; set; }
    public string? ImapPasswordEnc { get; set; }
    public string? ImapFolder { get; set; } = "INBOX";
    public int ImapPollMinutes { get; set; } = 2;
    public DateTime? ImapLastPoll { get; set; }
    /// <summary>Nur Mails ab diesem Zeitpunkt werden verarbeitet (leer = ab erstem Abruf).</summary>
    public DateTime? ImapSinceDate { get; set; }
    /// <summary>Höchste bereits verarbeitete IMAP-UID (statt Gelesen-Markierung).</summary>
    public long? ImapLastUid { get; set; }
    public long? ImapUidValidity { get; set; }
    public string? ImapLastError { get; set; }
    // KI
    public AiProvider AiProvider { get; set; } = AiProvider.Anthropic;
    public string? AnthropicApiKeyEnc { get; set; }
    public string? AnthropicModel { get; set; } = "claude-sonnet-5-5";
    public string? OpenAiApiKeyEnc { get; set; }
    public string? OpenAiModel { get; set; } = "gpt-4.1";
    public string? GeminiApiKeyEnc { get; set; }
    public string? GeminiModel { get; set; } = "gemini-2.5-flash";
    // NFON / Telefonie
    public string? TelephonyWebhookToken { get; set; } = Guid.NewGuid().ToString("N");
    public bool AutoCreateTicketFromCall { get; set; } = true;
    /// <summary>{number}/{extension} werden ersetzt. http(s)â€¦ = serverseitiger GET, sonst Link (z.B. tel:{number}).</summary>
    public string? ClickToCallTemplate { get; set; } = "tel:{number}";
    public string? DefaultTicketTitle { get; set; } = "Support-Ticket";
}

/// <summary>Benutzerabhängige Einstellungen eines Datengitters (Spaltenbreiten, Sortierung, Filter, Seitengröße) als JSON.</summary>
public class UserGridSetting
{
    public int Id { get; set; }
    [Required] public string UserId { get; set; } = "";
    [Required] public string GridKey { get; set; } = "";
    public string Json { get; set; } = "";
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

/// <summary>Gesperrter Absender: vollständige Adresse (max@firma.de) oder ganze Domäne (@firma.de).</summary>
public class SenderBlacklistEntry
{
    public int Id { get; set; }
    [Required] public string Pattern { get; set; } = "";
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public enum RuleMatchType
{
    /// <summary>Text enthält ein festes Schlagwort -> Zielfirma.</summary>
    Schlagwort,
    /// <summary>Text enthält den Inhalt eines Firmenfelds -> diese Firma.</summary>
    Firmenfeld,
    /// <summary>Text enthält den Inhalt eines Ansprechpartnerfelds -> dessen Firma/Ansprechpartner.</summary>
    Ansprechpartnerfeld
}

public enum RuleSearchIn { Betreff, BetreffUndText, Absender }

/// <summary>Zuordnungsregel für eingehende E-Mails (ähnlich Outlook-Regeln). Erste passende Regel (nach Reihenfolge) gewinnt.</summary>
public class SuggestionRule
{
    public int Id { get; set; }
    [Required] public string Name { get; set; } = "Neue Regel";
    public int SortOrder { get; set; }
    public bool Enabled { get; set; } = true;
    public RuleSearchIn SearchIn { get; set; } = RuleSearchIn.Betreff;
    public RuleMatchType MatchType { get; set; } = RuleMatchType.Schlagwort;
    /// <summary>Schlagwörter, durch ; getrennt (eines genügt).</summary>
    public string? Keyword { get; set; }
    /// <summary>Feldname bei Firmen-/Ansprechpartnerfeld-Regeln (z.B. "Name", "Notes", "LastName").</summary>
    public string? FieldName { get; set; }
    public int? TargetCompanyId { get; set; }
    public Company? TargetCompany { get; set; }
    /// <summary>Ticket direkt anlegen statt Vorschlag.</summary>
    public bool AutoCreateTicket { get; set; }
    /// <summary>Automatisch angelegtes Ticket direkt auf Erledigt setzen.</summary>
    public bool AutoClose { get; set; }
    /// <summary>Unbekannten Absender bei automatischer Übernahme als Ansprechpartner anlegen.</summary>
    public bool CreateContact { get; set; }
}
