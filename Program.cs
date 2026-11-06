using System.Security.Claims;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Radzen;
using QuickHelpDesk.Components;
using QuickHelpDesk.Data;
using QuickHelpDesk.Models;
using QuickHelpDesk.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
      .AddInteractiveServerComponents().AddHubOptions(options => options.MaximumReceiveMessageSize = 30 * 1024 * 1024);

builder.Services.AddControllers();
builder.Services.AddRadzenComponents();
builder.Services.AddRadzenCookieThemeService(options =>
{
    options.Name = "QuickHelpDeskTheme";
    options.Duration = TimeSpan.FromDays(365);
});
builder.Services.AddHttpClient();

// Datenbank (SQLite)
var cs = builder.Configuration.GetConnectionString("Default") ?? "Data Source=quickhelpdesk.db";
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
builder.Services.AddScoped<TicketService>();
builder.Services.AddHostedService<MailPollingService>();

var app = builder.Build();

// DB anlegen + Admin/Rollen seeden
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    db.Database.EnsureCreated();
    SchemaUpgrade.Apply(db);
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    foreach (var r in new[] { "Admin", "Support" })
        if (!await roles.RoleExistsAsync(r)) await roles.CreateAsync(new IdentityRole(r));
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    if (!users.Users.Any())
    {
        var adminName = app.Configuration["Seed:AdminUser"] ?? "admin";
        var adminPw = app.Configuration["Seed:AdminPassword"];
        if (!string.IsNullOrEmpty(adminPw))
        {
            var admin = new ApplicationUser { UserName = adminName, DisplayName = "Administrator", Email = app.Configuration["Seed:AdminEmail"] };
            var res = await users.CreateAsync(admin, adminPw);
            if (res.Succeeded) await users.AddToRolesAsync(admin, new[] { "Admin", "Support" });
        }
    }
    if (!db.Settings.Any()) { db.Settings.Add(new AppSettings()); db.SaveChanges(); }
}

var forwardingOptions = new ForwardedHeadersOptions()
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
};
forwardingOptions.KnownIPNetworks.Clear();
forwardingOptions.KnownProxies.Clear();
app.UseForwardedHeaders(forwardingOptions);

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
