using System.Text.Json;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using Vertragsverwaltung.Data;
using Vertragsverwaltung.Models;
using Radzen;

namespace Vertragsverwaltung.Services;

/// <summary>
/// Zustand eines RadzenDataGrid für <c>@bind-Settings="state.Value"</c>.
/// Änderungen (Spaltenbreite, Sortierung, Filter, Seitengröße …) werden nach dem Laden automatisch je Benutzer gespeichert.
/// </summary>
public class GridState
{
    internal GridSettingsService? Service;
    internal string Key = "";
    internal bool Loaded;
    DataGridSettings? value;

    public DataGridSettings? Value
    {
        get => value;
        set
        {
            this.value = value;
            if (Loaded && Service != null && value != null) _ = Service.SaveAsync(Key, value);
        }
    }
}

/// <summary>Lädt/speichert Datengitter-Einstellungen benutzerabhängig in der Datenbank (Tabelle UserGridSettings).</summary>
public class GridSettingsService(IDbContextFactory<ApplicationDbContext> dbf, AuthenticationStateProvider auth, ILogger<GridSettingsService> log)
{
    readonly SemaphoreSlim gate = new(1, 1);
    string? userId;

    async Task<string?> UserAsync() => userId ??= (await auth.GetAuthenticationStateAsync()).User.UserId();

    /// <summary>Lädt die gespeicherten Einstellungen in <paramref name="state"/>; danach werden Änderungen gespeichert.</summary>
    public async Task LoadAsync(GridState state, string key)
    {
        state.Service = this; state.Key = key;
        try
        {
            var uid = await UserAsync();
            if (uid != null)
            {
                await using var db = await dbf.CreateDbContextAsync();
                var json = await db.UserGridSettings.AsNoTracking().Where(x => x.UserId == uid && x.GridKey == key).Select(x => x.Json).FirstOrDefaultAsync();
                if (!string.IsNullOrEmpty(json)) state.Value = JsonSerializer.Deserialize<DataGridSettings>(json);
            }
        }
        catch (Exception ex) { log.LogWarning(ex, "Grid-Einstellungen {Key} konnten nicht geladen werden", key); }
        state.Loaded = true;
    }

    public async Task SaveAsync(string key, DataGridSettings settings)
    {
        await gate.WaitAsync();
        try
        {
            var uid = await UserAsync();
            if (uid == null) return;
            var json = JsonSerializer.Serialize(settings);
            await using var db = await dbf.CreateDbContextAsync();
            var row = await db.UserGridSettings.FirstOrDefaultAsync(x => x.UserId == uid && x.GridKey == key);
            if (row == null) db.UserGridSettings.Add(row = new UserGridSetting { UserId = uid, GridKey = key });
            else if (row.Json == json) return;
            row.Json = json; row.UpdatedAt = DateTime.Now;
            await db.SaveChangesAsync();
        }
        catch (Exception ex) { log.LogWarning(ex, "Grid-Einstellungen {Key} konnten nicht gespeichert werden", key); }
        finally { gate.Release(); }
    }

    /// <summary>Gespeicherte Einstellungen eines Gitters verwerfen (Standard wiederherstellen).</summary>
    public async Task ResetAsync(GridState state)
    {
        var uid = await UserAsync();
        if (uid == null) return;
        await using var db = await dbf.CreateDbContextAsync();
        await db.UserGridSettings.Where(x => x.UserId == uid && x.GridKey == state.Key).ExecuteDeleteAsync();
        state.Loaded = false; state.Value = null; state.Loaded = true;
    }
}
