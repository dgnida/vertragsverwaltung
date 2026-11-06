using Microsoft.EntityFrameworkCore;

namespace QuickHelpDesk.Data;

/// <summary>
/// Ergänzt fehlende Spalten in einer bestehenden SQLite-Datenbank (EnsureCreated legt nur neue DBs an).
/// Neue Felder hier eintragen: (Tabelle, Spalte, SQL-Typ inkl. Default).
/// </summary>
public static class SchemaUpgrade
{
    static readonly (string Table, string Column, string Type)[] Columns =
    {
        ("Settings", "AiProvider", "INTEGER NOT NULL DEFAULT 0"),
        ("Settings", "OpenAiApiKeyEnc", "TEXT NULL"),
        ("Settings", "OpenAiModel", "TEXT NULL DEFAULT 'gpt-4.1'"),
        ("Settings", "GeminiApiKeyEnc", "TEXT NULL"),
        ("Settings", "GeminiModel", "TEXT NULL DEFAULT 'gemini-2.5-flash'"),
    };

    public static void Apply(ApplicationDbContext db)
    {
        var conn = db.Database.GetDbConnection();
        conn.Open();
        try
        {
            foreach (var (table, column, type) in Columns)
            {
                using var check = conn.CreateCommand();
                check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
                if (Convert.ToInt32(check.ExecuteScalar()) > 0) continue;
                using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {type}";
                alter.ExecuteNonQuery();
            }
        }
        finally { conn.Close(); }
    }
}
