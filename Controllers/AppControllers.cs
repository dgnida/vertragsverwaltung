using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Vertragsverwaltung.Data;
using Vertragsverwaltung.Models;
using Vertragsverwaltung.Services;

namespace Vertragsverwaltung.Controllers;

[Route("account")]
public class AccountController(SignInManager<ApplicationUser> signIn, ILogger<AccountController> log) : Controller
{
    [HttpPost("login"), AllowAnonymous, IgnoreAntiforgeryToken]
    public async Task<IActionResult> Login([FromForm] string username, [FromForm] string password, [FromForm] string? redirectUrl)
    {
        username = username?.Trim() ?? "";
        var user = await signIn.UserManager.FindByNameAsync(username);
        var res = await signIn.PasswordSignInAsync(username, password ?? "", true, lockoutOnFailure: true);
        log.LogInformation("Login '{User}': {Result} (Benutzer gefunden: {Found}, Benutzer gesamt: {Count}, Scheme: {Scheme}, Host: {Host})",
            username, res.Succeeded ? "OK" : res.IsLockedOut ? "GESPERRT" : res.IsNotAllowed ? "NICHT ERLAUBT" : "FALSCHES PASSWORT/BENUTZER",
            user != null, signIn.UserManager.Users.Count(), Request.Scheme, Request.Host);
        if (res.Succeeded) return LocalRedirect(string.IsNullOrEmpty(redirectUrl) ? "~/" : "~/" + redirectUrl.TrimStart('/'));
        return Redirect("~/login?error=" + (res.IsLockedOut ? "locked" : "invalid"));
    }

    [HttpGet("logout"), HttpPost("logout")]
    public async Task<IActionResult> Logout()
    {
        await signIn.SignOutAsync();
        return Redirect("~/login");
    }
}

/// <summary>
/// Webhook für eingehende Anrufe (NFON/Cloudya, CTI-Tool o.ä.):
/// GET/POST /api/telephony/incoming?token=...&amp;caller=+49301234567&amp;called=...&amp;extension=123
/// </summary>
[Route("api/telephony")]
public class TelephonyController(TelephonyService phone, SettingsService settings, IDbContextFactory<ApplicationDbContext> dbf) : Controller
{
    [AcceptVerbs("GET", "POST"), Route("incoming"), AllowAnonymous, IgnoreAntiforgeryToken]
    public async Task<IActionResult> Incoming(string token, string caller, string? called, string? extension)
    {
        var s = await settings.GetAsync();
        if (string.IsNullOrEmpty(s.TelephonyWebhookToken) || token != s.TelephonyWebhookToken) return Unauthorized();
        if (string.IsNullOrWhiteSpace(caller)) return BadRequest("caller fehlt");
        var log = await phone.RegisterIncomingCallAsync(caller, called, extension);
        await using var db = await dbf.CreateDbContextAsync();
        var suggestionId = await db.TicketSuggestions.Where(s => s.CallLogId == log.Id).Select(s => (int?)s.Id).FirstOrDefaultAsync();
        return Ok(new { log.Id, log.CompanyId, log.ContactId, log.TicketId, SuggestionId = suggestionId });
    }

    /// <summary>Lässt ein bereits geöffnetes HelpDesk-Fenster (des Benutzers mit der Nebenstelle) zur Zielseite wechseln.
    /// opened=false: kein Fenster offen – der Aufrufer darf selbst einen Browser öffnen.</summary>
    [AcceptVerbs("GET", "POST"), Route("open"), AllowAnonymous, IgnoreAntiforgeryToken]
    public async Task<IActionResult> Open(string token, string target, string? extension, [FromServices] AppEvents events)
    {
        var s = await settings.GetAsync();
        if (string.IsNullOrEmpty(s.TelephonyWebhookToken) || token != s.TelephonyWebhookToken) return Unauthorized();
        if (string.IsNullOrWhiteSpace(target) || target.Contains("://") || target.StartsWith("/")) return BadRequest("target ungültig");
        await using var db = await dbf.CreateDbContextAsync();
        var uid = string.IsNullOrWhiteSpace(extension) ? null
            : await db.Users.Where(u => u.PhoneExtension == extension).Select(u => u.Id).FirstOrDefaultAsync();
        var opened = (uid != null && events.RequestNavigate(uid, target)) || (uid == null && events.RequestNavigate(null, target));
        return Ok(new { Opened = opened });
    }
}

[Route("api/attachments"), Authorize]
public class AttachmentController(IDbContextFactory<ApplicationDbContext> dbf) : Controller
{
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Get(int id, bool inline = false)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var a = await db.EmailAttachments.FindAsync(id);
        return a == null ? NotFound() : Deliver(this, a.Data, a.ContentType, a.FileName, inline);
    }

    /// <summary>inline=true: Anzeige im Browser (Vorschau), sonst Download.</summary>
    internal static IActionResult Deliver(Controller c, byte[] data, string contentType, string fileName, bool inline)
    {
        if (!inline) return c.File(data, contentType, fileName);
        c.Response.Headers.ContentDisposition = new System.Net.Mime.ContentDisposition { Inline = true, FileName = fileName }.ToString();
        c.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return c.File(data, contentType);
    }
}

[Route("api/ticketfiles"), Authorize]
public class TicketFileController(IDbContextFactory<ApplicationDbContext> dbf) : Controller
{
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Get(int id, bool inline = false)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var f = await db.TicketFiles.FindAsync(id);
        return f == null ? NotFound() : AttachmentController.Deliver(this, f.Data, f.ContentType, f.FileName, inline);
    }
}

[Route("api/contractdocs"), Authorize]
public class ContractDocumentController(IDbContextFactory<ApplicationDbContext> dbf) : Controller
{
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Get(int id, bool inline = false)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var f = await db.ContractDocuments.FindAsync(id);
        return f == null ? NotFound() : AttachmentController.Deliver(this, f.Data, f.ContentType, f.FileName, inline);
    }
}
