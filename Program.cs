using System.Security.Claims;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Radzen;
using Vertragsverwaltung.Components;
using Vertragsverwaltung.Data;
using Vertragsverwaltung.Models;
using Vertragsverwaltung.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
      .AddInteractiveServerComponents().AddHubOptions(options => options.MaximumReceiveMessageSize = 30 * 1024 * 1024);

builder.Services.AddControllers();
builder.Services.AddRadzenComponents();
builder.Services.AddRadzenCookieThemeService(options =>
{
    options.Name = "VertragsverwaltungTheme";
    options.Duration = TimeSpan.FromDays(365);
});
builder.Services.AddHttpClient();

// Datenbank (SQLite)
var csb = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(builder.Configuration.GetConnectionString("Default") ?? "Data Source=vertragsverwaltung.db");
if (!Path.IsPathRooted(csb.DataSource)) csb.DataSource = Path.Combine(builder.Environment.ContentRootPath, csb.DataSource); // nicht vom Arbeitsverzeichnis abhängig
var cs = csb.ToString();
builder.Services.AddDbContextFactory<ApplicationDbContext>(o => o.UseSqlite(cs));
builder.Services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext());

// ASP.NET Core Identity (Cookie-Authentifizierung)
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(o =>
    {
        o.Password.RequiredLength = 8;
        o.Password.RequireNonAlphanumeric = false;
        o.User.RequireUniqueEmail = false;
    })
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddDefaultTokenProviders()
    .AddClaimsPrincipalFactory<AppClaimsFactory>();
builder.Services.ConfigureApplicationCookie(o =>
{
    o.Cookie.Name = ".Vertragsverwaltung.Auth";
    o.LoginPath = "/login";
    o.ExpireTimeSpan = TimeSpan.FromDays(14);
    o.SlidingExpiration = true;
});
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, "keys")));

// Fachliche Dienste
builder.Services.AddSingleton<AppEvents>();
builder.Services.AddSingleton<PresenceService>();
builder.Services.AddScoped<CircuitHandler, PresenceCircuitHandler>();
builder.Services.AddScoped<SettingsService>();
builder.Services.AddScoped<NotificationHub>();
builder.Services.AddScoped<MatchingService>();
builder.Services.AddScoped<MailService>();
builder.Services.AddScoped<AiService>();
builder.Services.AddScoped<TelephonyService>();
builder.Services.AddScoped<ImportService>();
builder.Services.AddScoped<GridSettingsService>();
builder.Services.AddScoped<TicketService>();
builder.Services.AddScoped<SuggestionRuleService>();
builder.Services.AddScoped<ContractService>();
builder.Services.AddHostedService<MailPollingService>();
builder.Services.AddHostedService<ContractReminderService>();

var app = builder.Build();

// DB anlegen + Admin/Rollen seeden
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    db.Database.EnsureCreated();
    SchemaUpgrade.Apply(db);
    ContractService.SeedDefaults(db);
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    foreach (var r in new[] { "Admin", "Support" })
        if (!await roles.RoleExistsAsync(r)) await roles.CreateAsync(new IdentityRole(r));
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var log = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");

    // Notfall-Zugang: Vertragsverwaltung.exe --reset-admin <benutzer> <passwort>
    // Legt den Benutzer an bzw. setzt Passwort zurück, entsperrt ihn, gibt Admin-Rechte und beendet die App.
    var ri = Array.IndexOf(args, "--reset-admin");
    if (ri >= 0)
    {
        if (args.Length < ri + 3) { Console.WriteLine("Aufruf: --reset-admin <benutzer> <passwort>"); return; }
        var (name, pw) = (args[ri + 1], args[ri + 2]);
        var u = await users.FindByNameAsync(name);
        IdentityResult r;
        if (u == null) { u = new ApplicationUser { UserName = name, DisplayName = name }; r = await users.CreateAsync(u, pw); }
        else
        {
            await users.SetLockoutEndDateAsync(u, null);
            await users.ResetAccessFailedCountAsync(u);
            r = await users.ResetPasswordAsync(u, await users.GeneratePasswordResetTokenAsync(u), pw);
        }
        if (r.Succeeded)
        {
            foreach (var role in new[] { "Admin", "Support" }) if (!await users.IsInRoleAsync(u, role)) await users.AddToRoleAsync(u, role);
            Console.WriteLine($"OK: Benutzer '{name}' kann sich jetzt anmelden.");
        }
        else Console.WriteLine("Fehler: " + string.Join(" ", r.Errors.Select(e => e.Description)));
        return;
    }

    if (!users.Users.Any())
    {
        var adminName = app.Configuration["Seed:AdminUser"] ?? "admin";
        var adminPw = app.Configuration["Seed:AdminPassword"];
        if (!string.IsNullOrEmpty(adminPw))
        {
            var admin = new ApplicationUser { UserName = adminName, DisplayName = "Administrator", Email = app.Configuration["Seed:AdminEmail"] };
            var res = await users.CreateAsync(admin, adminPw);
            if (res.Succeeded) await users.AddToRolesAsync(admin, new[] { "Admin", "Support" });
            else log.LogError("Seed-Admin konnte nicht angelegt werden: {Errors}", string.Join(" ", res.Errors.Select(e => e.Description)));
        }
        else log.LogWarning("Keine Benutzer vorhanden und kein Seed:AdminPassword konfiguriert – Anmeldung nicht möglich. Mit --reset-admin <benutzer> <passwort> einen Admin anlegen.");
    }
    log.LogInformation("Datenbank: {Db} · Benutzer: {Count} · Umgebung: {Env}",
        db.Database.GetDbConnection().DataSource, users.Users.Count(), app.Environment.EnvironmentName);
    if (!db.Settings.Any()) { db.Settings.Add(new AppSettings()); db.SaveChanges(); }
}

var forwardingOptions = new ForwardedHeadersOptions()
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
};
forwardingOptions.KnownIPNetworks.Clear();
forwardingOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardingOptions);

// Deutsche Darstellung (Datum 18.11.2026, Zahlen) unabhängig von Browser-/Serversprache
var de = new System.Globalization.CultureInfo("de-DE");
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = de;
System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = de;
app.UseRequestLocalization(new RequestLocalizationOptions
{
    DefaultRequestCulture = new Microsoft.AspNetCore.Localization.RequestCulture(de),
    SupportedCultures = new[] { de },
    SupportedUICultures = new[] { de },
    RequestCultureProviders = new List<Microsoft.AspNetCore.Localization.IRequestCultureProvider>()
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found");
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapStaticAssets();
app.UseAntiforgery();

app.MapRazorComponents<App>()
   .AddInteractiveServerRenderMode();

app.Run();

public class AppClaimsFactory(UserManager<ApplicationUser> um, RoleManager<IdentityRole> rm, IOptions<IdentityOptions> o)
    : UserClaimsPrincipalFactory<ApplicationUser, IdentityRole>(um, rm, o)
{
    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(ApplicationUser user)
    {
        var id = await base.GenerateClaimsAsync(user);
        id.AddClaim(new Claim("DisplayName", user.Name));
        return id;
    }
}
