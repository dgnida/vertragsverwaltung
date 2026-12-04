using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Vertragsverwaltung.Models;

namespace Vertragsverwaltung.Data;

public class ApplicationDbContext : IdentityDbContext<ApplicationUser>
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : base(options) { }

    public DbSet<Company> Companies => Set<Company>();
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<TicketNote> TicketNotes => Set<TicketNote>();
    public DbSet<TicketFile> TicketFiles => Set<TicketFile>();
    public DbSet<EmailMessage> Emails => Set<EmailMessage>();
    public DbSet<EmailAttachment> EmailAttachments => Set<EmailAttachment>();
    public DbSet<TicketSuggestion> TicketSuggestions => Set<TicketSuggestion>();
    public DbSet<KnowledgeArticle> KnowledgeArticles => Set<KnowledgeArticle>();
    public DbSet<AppNotification> Notifications => Set<AppNotification>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<CallLog> CallLogs => Set<CallLog>();
    public DbSet<AppSettings> Settings => Set<AppSettings>();
    public DbSet<SenderBlacklistEntry> SenderBlacklist => Set<SenderBlacklistEntry>();
    public DbSet<SuggestionRule> SuggestionRules => Set<SuggestionRule>();
    public DbSet<UserGridSetting> UserGridSettings => Set<UserGridSetting>();
    public DbSet<ContractGroup> ContractGroups => Set<ContractGroup>();
    public DbSet<ContractSubGroup> ContractSubGroups => Set<ContractSubGroup>();
    public DbSet<Contract> Contracts => Set<Contract>();
    public DbSet<ContractObject> ContractObjects => Set<ContractObject>();
    public DbSet<ContractObjectLink> ContractObjectLinks => Set<ContractObjectLink>();
    public DbSet<ContractDocument> ContractDocuments => Set<ContractDocument>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);
        b.Entity<Company>().HasMany(c => c.Contacts).WithOne(c => c.Company!).HasForeignKey(c => c.CompanyId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Company>().HasMany(c => c.Tickets).WithOne(t => t.Company!).HasForeignKey(t => t.CompanyId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Ticket>().HasMany(t => t.Emails).WithOne(e => e.Ticket!).HasForeignKey(e => e.TicketId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Ticket>().HasMany(t => t.Notes).WithOne().HasForeignKey(n => n.TicketId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Ticket>().HasMany(t => t.Files).WithOne().HasForeignKey(f => f.TicketId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Ticket>().HasOne(t => t.Contact).WithMany().HasForeignKey(t => t.ContactId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<EmailMessage>().HasMany(e => e.Attachments).WithOne().HasForeignKey(a => a.EmailMessageId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<EmailMessage>().HasOne(e => e.Company).WithMany().HasForeignKey(e => e.CompanyId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<EmailMessage>().HasIndex(e => e.MessageId);
        b.Entity<Contact>().HasIndex(c => c.Email);
        b.Entity<TicketSuggestion>().HasOne(s => s.Contact).WithMany().HasForeignKey(s => s.ContactId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<TicketSuggestion>().HasOne(s => s.Company).WithMany().HasForeignKey(s => s.CompanyId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<TicketSuggestion>().HasOne(s => s.EmailMessage).WithMany().HasForeignKey(s => s.EmailMessageId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<TicketSuggestion>().HasOne(s => s.CallLog).WithMany().HasForeignKey(s => s.CallLogId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<CallLog>().HasOne(s => s.Contact).WithMany().HasForeignKey(s => s.ContactId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<CallLog>().HasOne(s => s.Company).WithMany().HasForeignKey(s => s.CompanyId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<AppSettings>().Property(s => s.Id).ValueGeneratedNever();
        b.Entity<SuggestionRule>().HasOne(r => r.TargetCompany).WithMany().HasForeignKey(r => r.TargetCompanyId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<SenderBlacklistEntry>().HasIndex(x => x.Pattern);
        b.Entity<UserGridSetting>().HasIndex(x => new { x.UserId, x.GridKey }).IsUnique();

        // Vertragsverwaltung
        b.Entity<ContractGroup>().HasMany(g => g.SubGroups).WithOne(x => x.Group!).HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<Contract>().HasOne(c => c.Group).WithMany().HasForeignKey(c => c.GroupId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Contract>().HasOne(c => c.SubGroup).WithMany().HasForeignKey(c => c.SubGroupId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Contract>().HasOne(c => c.Company).WithMany().HasForeignKey(c => c.CompanyId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Contract>().HasOne(c => c.Contact).WithMany().HasForeignKey(c => c.ContactId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Contract>().HasOne(c => c.ResponsibleUser).WithMany().HasForeignKey(c => c.ResponsibleUserId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Contract>().HasMany(c => c.Documents).WithOne().HasForeignKey(d => d.ContractId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<ContractObjectLink>().HasKey(l => new { l.ContractId, l.ObjectId });
        b.Entity<ContractObjectLink>().HasOne(l => l.Contract).WithMany(c => c.ObjectLinks).HasForeignKey(l => l.ContractId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<ContractObjectLink>().HasOne(l => l.Object).WithMany(o => o.ContractLinks).HasForeignKey(l => l.ObjectId).OnDelete(DeleteBehavior.Cascade);
    }
}
