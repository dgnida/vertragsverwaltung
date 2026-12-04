using System.ComponentModel.DataAnnotations;

namespace Vertragsverwaltung.Models;

public enum ContractStatus { Entwurf, Aktiv, Gekündigt, Beendet }
public enum PeriodUnit { Tage, Wochen, Monate, Jahre }
public enum PaymentInterval { Einmalig, Monatlich, Vierteljährlich, Halbjährlich, Jährlich }
public enum ContractKind
{
    /// <summary>Klassischer Vertrag mit Laufzeit und Kündigungsfrist.</summary>
    Vertrag,
    /// <summary>Dokument mit Ablaufdatum (Reisepass, Personalausweis, Aufenthaltstitel …) – Erinnerung vor Ablauf statt Kündigung.</summary>
    Dokument
}

/// <summary>Vertragsgruppe, z.B. Telefonvertrag, Versicherungsvertrag, Ausweisdokument.</summary>
public class ContractGroup
{
    public int Id { get; set; }
    [Required] public string Name { get; set; } = "";
    public string? Description { get; set; }
    public ContractKind Kind { get; set; } = ContractKind.Vertrag;
    /// <summary>Material-Icon für die Anzeige.</summary>
    public string? Icon { get; set; }
    public int SortOrder { get; set; }
    // Vorgaben für neue Verträge dieser Gruppe
    public int? DefaultNoticeValue { get; set; }
    public PeriodUnit DefaultNoticeUnit { get; set; } = PeriodUnit.Monate;
    public int? DefaultReminderDays { get; set; } = 30;
    public bool Active { get; set; } = true;
    public List<ContractSubGroup> SubGroups { get; set; } = new();
}

/// <summary>Untergruppe, z.B. Mobilfunk/Glasfaser (Telefon) oder KFZ/Privat-Haftpflicht (Versicherung).</summary>
public class ContractSubGroup
{
    public int Id { get; set; }
    public int GroupId { get; set; }
    public ContractGroup? Group { get; set; }
    [Required] public string Name { get; set; } = "";
    public string? Description { get; set; }
    public int SortOrder { get; set; }
    // Vorgaben (überschreiben die der Gruppe)
    public int? DefaultTermMonths { get; set; }
    public int? DefaultRenewalMonths { get; set; }
    public int? DefaultNoticeValue { get; set; }
    public PeriodUnit? DefaultNoticeUnit { get; set; }
    /// <summary>Welche Objektart typischerweise zugeordnet wird (z.B. Fahrzeug bei KFZ-Versicherung).</summary>
    public string? TypicalObjectType { get; set; }
    public bool Active { get; set; } = true;
}

public class Contract
{
    public int Id { get; set; }
    public string Number => $"V-{Id:00000}";
    [Required] public string Title { get; set; } = "";
    public int? GroupId { get; set; }
    public ContractGroup? Group { get; set; }
    public int? SubGroupId { get; set; }
    public ContractSubGroup? SubGroup { get; set; }
    public ContractStatus Status { get; set; } = ContractStatus.Aktiv;

    // Vertragspartner
    public int? CompanyId { get; set; }
    public Company? Company { get; set; }
    public int? ContactId { get; set; }
    public Contact? Contact { get; set; }
    /// <summary>Vertrags-/Policen-/Dokumentnummer beim Vertragspartner.</summary>
    public string? ContractNumber { get; set; }
    /// <summary>Unsere Kunden-/Mitgliedsnummer beim Vertragspartner.</summary>
    public string? CustomerNumber { get; set; }
    /// <summary>Inhaber bzw. Versicherungsnehmer / Vertragsinhaber (Person oder Firma auf unserer Seite).</summary>
    public string? Holder { get; set; }

    // Laufzeit
    public DateTime? SignedDate { get; set; }
    public DateTime? StartDate { get; set; }
    /// <summary>Ende der (ersten) Laufzeit bzw. Ablaufdatum des Dokuments.</summary>
    public DateTime? EndDate { get; set; }
    public int? MinTermMonths { get; set; }
    /// <summary>Verlängert sich automatisch, wenn nicht gekündigt wird.</summary>
    public bool AutoRenewal { get; set; }
    public int? RenewalMonths { get; set; } = 12;
    public int? NoticeValue { get; set; }
    public PeriodUnit NoticeUnit { get; set; } = PeriodUnit.Monate;

    // Kosten
    public decimal? Amount { get; set; }
    public PaymentInterval PaymentInterval { get; set; } = PaymentInterval.Monatlich;
    public string? PaymentMethod { get; set; }

    // Kündigung
    public string? CancellationEmail { get; set; }
    public string? CancellationAddress { get; set; }
    public DateTime? CancelledAt { get; set; }
    public DateTime? CancellationEffectiveDate { get; set; }
    public bool CancellationConfirmed { get; set; }

    // Erinnerung vor Ablauf der Kündigungsfrist / des Dokuments
    public string? ResponsibleUserId { get; set; }
    public ApplicationUser? ResponsibleUser { get; set; }
    public bool ReminderEnabled { get; set; } = true;
    public int ReminderDaysBefore { get; set; } = 30;
    /// <summary>Empfänger der Erinnerungs-E-Mail (; getrennt). Leer = E-Mail des Verantwortlichen.</summary>
    public string? ReminderRecipients { get; set; }
    /// <summary>Bei der Erinnerung automatisch ein Ticket „Vertragsverlängerung“ anlegen.</summary>
    public bool ReminderCreatesTicket { get; set; } = true;
    public DateTime? ReminderSentAt { get; set; }
    /// <summary>Frist, für die zuletzt erinnert wurde (verhindert doppelte Erinnerungen).</summary>
    public DateTime? ReminderSentForDeadline { get; set; }
    public string? ReminderLastError { get; set; }

    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;

    public List<ContractObjectLink> ObjectLinks { get; set; } = new();
    public List<ContractDocument> Documents { get; set; } = new();

    public bool IsDocumentKind => Group?.Kind == ContractKind.Dokument;

    static DateTime Add(DateTime d, int v, PeriodUnit u) => u switch
    {
        PeriodUnit.Tage => d.AddDays(v),
        PeriodUnit.Wochen => d.AddDays(7 * v),
        PeriodUnit.Jahre => d.AddYears(v),
        _ => d.AddMonths(v)
    };

    /// <summary>Ende der aktuell laufenden Periode (berücksichtigt automatische Verlängerung).</summary>
    public DateTime? CurrentTermEnd(DateTime? today = null)
    {
        var now = (today ?? DateTime.Today).Date;
        var end = EndDate ?? (StartDate.HasValue && MinTermMonths > 0 ? StartDate.Value.AddMonths(MinTermMonths.Value).AddDays(-1) : null);
        if (end == null) return null;
        if (!AutoRenewal || !(RenewalMonths > 0) || Status is ContractStatus.Gekündigt or ContractStatus.Beendet) return end.Value.Date;
        var e = end.Value.Date;
        var deadline = NoticeDeadlineFor(e);
        for (var guard = 0; deadline < now && guard < 500; guard++) // Frist verpasst -> Vertrag hat sich verlängert
        {
            e = e.AddMonths(RenewalMonths.Value);
            deadline = NoticeDeadlineFor(e);
        }
        return e;
    }

    DateTime NoticeDeadlineFor(DateTime termEnd) => NoticeValue > 0 ? Add(termEnd, -NoticeValue.Value, NoticeUnit) : termEnd;

    /// <summary>Letzter Tag, an dem noch gekündigt werden kann (bei Dokumenten: Ablaufdatum).</summary>
    public DateTime? NoticeDeadline(DateTime? today = null)
    {
        var end = CurrentTermEnd(today);
        if (end == null) return null;
        return IsDocumentKind ? end : NoticeDeadlineFor(end.Value);
    }

    /// <summary>Tag, an dem erinnert wird.</summary>
    public DateTime? ReminderDate(DateTime? today = null) => NoticeDeadline(today)?.AddDays(-ReminderDaysBefore);

    public string NoticeText => NoticeValue > 0 ? $"{NoticeValue} {NoticeUnit}" : "–";

    public decimal? YearlyCost => Amount == null ? null : PaymentInterval switch
    {
        PaymentInterval.Monatlich => Amount * 12,
        PaymentInterval.Vierteljährlich => Amount * 4,
        PaymentInterval.Halbjährlich => Amount * 2,
        PaymentInterval.Jährlich => Amount,
        _ => null
    };
}

/// <summary>Objekt, auf das sich Verträge beziehen (Gebäude, Fahrzeug, Hardware, Person …).</summary>
public class ContractObject
{
    public int Id { get; set; }
    [Required] public string Name { get; set; } = "";
    /// <summary>Objektart, z.B. Gebäude, Wohnung, Fahrzeug, Hardware, Software, Person, Grundstück.</summary>
    public string? ObjectType { get; set; }
    /// <summary>Kennung: Seriennummer, Kennzeichen, Inventarnummer, Flurstück …</summary>
    public string? Identifier { get; set; }
    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    /// <summary>Fahrgestellnummer, IMEI, MAC o.ä. zweite Kennung.</summary>
    public string? SecondaryIdentifier { get; set; }
    public string? Street { get; set; }
    public string? Zip { get; set; }
    public string? City { get; set; }
    public string? Location { get; set; }
    public DateTime? AcquiredDate { get; set; }
    public decimal? PurchasePrice { get; set; }
    public decimal? CurrentValue { get; set; }
    public int? YearBuilt { get; set; }
    public double? AreaSqm { get; set; }
    public string? Owner { get; set; }
    public DateTime? WarrantyUntil { get; set; }
    public string? Notes { get; set; }
    public bool Active { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public List<ContractObjectLink> ContractLinks { get; set; } = new();

    public static readonly string[] Types = { "Gebäude", "Wohnung", "Grundstück", "Fahrzeug", "Hardware", "Software", "Mobilgerät", "Anschluss", "Person", "Tier", "Sonstiges" };
}

public class ContractObjectLink
{
    public int ContractId { get; set; }
    public Contract? Contract { get; set; }
    public int ObjectId { get; set; }
    public ContractObject? Object { get; set; }
}

/// <summary>Dokument eines Vertrags (Vertragsurkunde, Police, Nachtrag, Kündigungsbestätigung …).</summary>
public class ContractDocument
{
    public int Id { get; set; }
    public int ContractId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public byte[] Data { get; set; } = Array.Empty<byte>();
    public long Size { get; set; }
    public string? Description { get; set; }
    /// <summary>Dokument, aus dem der Vertrag per KI erstellt wurde.</summary>
    public bool IsSource { get; set; }
    public string? UserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}
