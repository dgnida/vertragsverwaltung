using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Vertragsverwaltung.Data;
using Vertragsverwaltung.Models;

namespace Vertragsverwaltung.Services;

/// <summary>Lesen/Schreiben der Konfiguration inkl. Ver-/Entschlüsselung von Geheimnissen.</summary>
public class SettingsService(IDbContextFactory<ApplicationDbContext> dbf, IDataProtectionProvider dp)
{
    private readonly IDataProtector _p = dp.CreateProtector("Vertragsverwaltung.Settings");

    public async Task<AppSettings> GetAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        var s = await db.Settings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1);
        if (s == null) { s = new AppSettings(); db.Settings.Add(s); await db.SaveChangesAsync(); }
        return s;
    }

    /// <summary>Einstellungen aus Sicht eines Benutzers: das Versand-Konto (Absender, SMTP, Signatur) kommt
    /// ausschließlich aus den persönlichen Einstellungen; ebenso eine eigene Click-to-Call-Vorlage.</summary>
    public async Task<AppSettings> GetForUserAsync(string? userId)
    {
        var s = await GetAsync();
        s.SmtpHost = s.SmtpUser = s.SmtpPasswordEnc = s.SenderAddress = s.SenderName = s.Signature = s.SentImapHost = s.SentFolder = null;
        if (string.IsNullOrEmpty(userId)) return s;
        await using var db = await dbf.CreateDbContextAsync();
        var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == userId);
        if (u == null) return s;
        s.SmtpHost = u.SmtpHost; s.SmtpPort = u.SmtpPort ?? 587; s.SmtpUser = u.SmtpUser; s.SmtpPasswordEnc = u.SmtpPasswordEnc;
        s.SenderAddress = u.SenderAddress; s.SenderName = string.IsNullOrWhiteSpace(u.SenderName) ? u.Name : u.SenderName;
        s.Signature = u.Signature; s.SaveSentCopy = u.SaveSentCopy ?? true;
        s.SentImapHost = u.SentImapHost; s.SentImapPort = u.SentImapPort ?? 993; s.SentFolder = u.SentFolder;
        if (!string.IsNullOrWhiteSpace(u.ClickToCallTemplate)) s.ClickToCallTemplate = u.ClickToCallTemplate;
        return s;
    }

    public async Task SaveAsync(AppSettings s)
    {
        await using var db = await dbf.CreateDbContextAsync();
        // Abrufstatus gehört dem Hintergrunddienst – aktuellen Stand aus der DB übernehmen
        var cur = await db.Settings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1);
        if (cur != null)
        {
            s.ImapLastUid = cur.ImapLastUid; s.ImapUidValidity = cur.ImapUidValidity;
            s.ImapLastPoll = cur.ImapLastPoll; s.ImapLastError = cur.ImapLastError;
        }
        db.Settings.Update(s);
        await db.SaveChangesAsync();
    }

    /// <summary>Speichert nur den Abrufstatus, damit parallel geänderte Einstellungen nicht überschrieben werden.</summary>
    public async Task SavePollStateAsync(AppSettings s)
    {
        await using var db = await dbf.CreateDbContextAsync();
        await db.Settings.Where(x => x.Id == 1).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.ImapLastPoll, s.ImapLastPoll)
            .SetProperty(x => x.ImapLastError, s.ImapLastError)
            .SetProperty(x => x.ImapLastUid, s.ImapLastUid)
            .SetProperty(x => x.ImapUidValidity, s.ImapUidValidity)
            .SetProperty(x => x.ImapSinceDate, s.ImapSinceDate));
    }

    public string? Protect(string? plain) => string.IsNullOrEmpty(plain) ? null : _p.Protect(plain);
    public string? Unprotect(string? enc)
    {
        if (string.IsNullOrEmpty(enc)) return null;
        try { return _p.Unprotect(enc); } catch { return null; }
    }
}

/// <summary>Prozessweiter Ereignis-Bus für Echtzeit-Updates (Blazor Server, ein Prozess).</summary>
public class AppEvents
{
    public event Action<AppNotification>? NotificationCreated;
    public event Action<ChatMessage>? ChatReceived;
    public event Action? PresenceChanged;
    public event Action? DataChanged;

    public void RaiseNotification(AppNotification n) => NotificationCreated?.Invoke(n);
    public void RaiseChat(ChatMessage m) => ChatReceived?.Invoke(m);
    public void RaisePresence() => PresenceChanged?.Invoke();
    public void RaiseData() => DataChanged?.Invoke();

    /// <summary>Navigationswunsch an offene Browser-Fenster (userId null = alle). Liefert true, wenn mindestens ein Fenster ihn übernommen hat.</summary>
    public event Func<string?, string, bool>? NavigateRequested;
    public bool RequestNavigate(string? userId, string target)
    {
        var handled = false;
        foreach (var h in NavigateRequested?.GetInvocationList().Cast<Func<string?, string, bool>>() ?? [])
            try { handled |= h(userId, target); } catch { }
        return handled;
    }
}

public class PresenceService(AppEvents events)
{
    private readonly ConcurrentDictionary<string, (string Name, int Count, DateTime Since)> _online = new();

    public void Connect(string userId, string name)
    {
        _online.AddOrUpdate(userId, (name, 1, DateTime.Now), (_, v) => (name, v.Count + 1, v.Since));
        events.RaisePresence();
    }

    public void Disconnect(string userId)
    {
        if (_online.TryGetValue(userId, out var v))
        {
            if (v.Count <= 1) _online.TryRemove(userId, out _);
            else _online[userId] = (v.Name, v.Count - 1, v.Since);
        }
        events.RaisePresence();
    }

    public IReadOnlyList<(string UserId, string Name, DateTime Since)> Online =>
        _online.Select(x => (x.Key, x.Value.Name, x.Value.Since)).OrderBy(x => x.Name).ToList();

    public bool IsOnline(string userId) => _online.ContainsKey(userId);
}

public class PresenceCircuitHandler(AuthenticationStateProvider auth, PresenceService presence) : CircuitHandler
{
    private string? _userId;

    public override async Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken ct)
    {
        var state = await auth.GetAuthenticationStateAsync();
        _userId = state.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (_userId != null) presence.Connect(_userId, state.User.FindFirstValue("DisplayName") ?? state.User.Identity?.Name ?? "?");
    }

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken ct)
    {
        if (_userId != null) presence.Disconnect(_userId);
        return Task.CompletedTask;
    }
}

public class NotificationHub(IDbContextFactory<ApplicationDbContext> dbf, AppEvents events)
{
    public async Task NotifyAsync(string? userId, string title, string? message, string? link)
    {
        if (string.IsNullOrEmpty(userId)) return;
        await using var db = await dbf.CreateDbContextAsync();
        var n = new AppNotification { UserId = userId, Title = title, Message = message, Link = link };
        db.Notifications.Add(n);
        await db.SaveChangesAsync();
        events.RaiseNotification(n);
    }

    /// <summary>Benachrichtigt den vorrangigen Mitarbeiter, sonst alle Benutzer.</summary>
    public async Task NotifyPrimaryOrAllAsync(string? userId, string title, string? message, string? link)
    {
        if (!string.IsNullOrEmpty(userId)) { await NotifyAsync(userId, title, message, link); return; }
        await using var db = await dbf.CreateDbContextAsync();
        foreach (var id in await db.Users.Select(u => u.Id).ToListAsync())
            await NotifyAsync(id, title, message, link);
    }
}

public static class ClaimsExtensions
{
    public static string? UserId(this ClaimsPrincipal p) => p.FindFirstValue(ClaimTypes.NameIdentifier);
}
