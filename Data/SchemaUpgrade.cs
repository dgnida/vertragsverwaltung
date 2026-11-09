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
        ("Settings", "ImapSinceDate", "TEXT NULL"),
        ("Settings", "ImapLastUid", "INTEGER NULL"),
        ("Settings", "ImapUidValidity", "INTEGER NULL"),
        ("Contacts", "Username", "TEXT NULL"),
        ("Settings", "SaveSentCopy", "INTEGER NOT NULL DEFAULT 1"),
        ("Settings", "SentImapHost", "TEXT NULL DEFAULT 'imap.ionos.de'"),
        ("Settings", "SentImapPort", "INTEGER NOT NULL DEFAULT 993"),
        ("Settings", "SentFolder", "TEXT NULL"),
        ("TicketSuggestions", "MergedIntoId", "INTEGER NULL"),
    };

    /// <summary>Neue Tabellen (für bestehende Datenbanken).</summary>
    static readonly string[] Tables =
    {
        """
        CREATE TABLE IF NOT EXISTS "SenderBlacklist" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_SenderBlacklist" PRIMARY KEY AUTOINCREMENT,
            "Pattern" TEXT NOT NULL, "Note" TEXT NULL, "CreatedAt" TEXT NOT NULL);
        CREATE INDEX IF NOT EXISTS "IX_SenderBlacklist_Pattern" ON "SenderBlacklist" ("Pattern");
        """,
        """
        CREATE TABLE IF NOT EXISTS "SuggestionRules" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_SuggestionRules" PRIMARY KEY AUTOINCREMENT,
            "Name" TEXT NOT NULL, "SortOrder" INTEGER NOT NULL, "Enabled" INTEGER NOT NULL,
            "SearchIn" INTEGER NOT NULL, "MatchType" INTEGER NOT NULL, "Keyword" TEXT NULL, "FieldName" TEXT NULL,
            "TargetCompanyId" INTEGER NULL, "AutoCreateTicket" INTEGER NOT NULL, "AutoClose" INTEGER NOT NULL, "CreateContact" INTEGER NOT NULL,
            CONSTRAINT "FK_SuggestionRules_Companies_TargetCompanyId" FOREIGN KEY ("TargetCompanyId") REFERENCES "Companies" ("Id") ON DELETE SET NULL);
        CREATE INDEX IF NOT EXISTS "IX_SuggestionRules_TargetCompanyId" ON "SuggestionRules" ("TargetCompanyId");
        """,
    };

    public static void Apply(ApplicationDbContext db)
    {
        var conn = db.Database.GetDbConnection();
        conn.Open();
        try
        {
            foreach (var sql in Tables)
            {
                using var create = conn.CreateCommand();
                create.CommandText = sql;
                create.ExecuteNonQuery();
            }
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
