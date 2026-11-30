using Microsoft.EntityFrameworkCore;

namespace Vertragsverwaltung.Data;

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
        ("AspNetUsers", "SmtpHost", "TEXT NULL"),
        ("AspNetUsers", "SmtpPort", "INTEGER NULL"),
        ("AspNetUsers", "SmtpUser", "TEXT NULL"),
        ("AspNetUsers", "SmtpPasswordEnc", "TEXT NULL"),
        ("AspNetUsers", "SenderAddress", "TEXT NULL"),
        ("AspNetUsers", "SenderName", "TEXT NULL"),
        ("AspNetUsers", "Signature", "TEXT NULL"),
        ("AspNetUsers", "SaveSentCopy", "INTEGER NULL"),
        ("AspNetUsers", "SentImapHost", "TEXT NULL"),
        ("AspNetUsers", "SentImapPort", "INTEGER NULL"),
        ("AspNetUsers", "SentFolder", "TEXT NULL"),
        ("AspNetUsers", "ClickToCallTemplate", "TEXT NULL"),
        ("AspNetUsers", "DashboardCalendarView", "INTEGER NULL"),
        ("AspNetUsers", "DashboardOnlyMine", "INTEGER NOT NULL DEFAULT 0"),
        ("AspNetUsers", "ImapEnabled", "INTEGER NOT NULL DEFAULT 0"),
        ("AspNetUsers", "ImapHost", "TEXT NULL"),
        ("AspNetUsers", "ImapPort", "INTEGER NULL"),
        ("AspNetUsers", "ImapUser", "TEXT NULL"),
        ("AspNetUsers", "ImapPasswordEnc", "TEXT NULL"),
        ("AspNetUsers", "ImapFolder", "TEXT NULL"),
        ("AspNetUsers", "ImapSinceDate", "TEXT NULL"),
        ("AspNetUsers", "ImapLastUid", "INTEGER NULL"),
        ("AspNetUsers", "ImapUidValidity", "INTEGER NULL"),
        ("AspNetUsers", "ImapLastPoll", "TEXT NULL"),
        ("AspNetUsers", "ImapLastError", "TEXT NULL"),
        ("KnowledgeArticles", "SubCategory", "TEXT NULL"),
        ("KnowledgeArticles", "Product", "TEXT NULL"),
        ("TicketSuggestions", "MergedIntoId", "INTEGER NULL"),
        ("TicketSuggestions", "CallLogId", "INTEGER NULL REFERENCES \"CallLogs\" (\"Id\") ON DELETE SET NULL"),
    };

    /// <summary>Spalten, die von NOT NULL auf NULL umgestellt werden (SQLite: Tabelle neu aufbauen).</summary>
    static readonly (string Table, string Column)[] MakeNullable =
    {
        ("TicketSuggestions", "EmailMessageId"),
    };

    static void ApplyNullable(System.Data.Common.DbConnection conn, string table, string column)
    {
        using (var check = conn.CreateCommand())
        {
            check.CommandText = $"SELECT \"notnull\" FROM pragma_table_info('{table}') WHERE name = '{column}'";
            if (Convert.ToInt32(check.ExecuteScalar() ?? 0) == 0) return;
        }
        string createSql;
        var indexSql = new List<string>();
        using (var q = conn.CreateCommand())
        {
            q.CommandText = $"SELECT type, sql FROM sqlite_master WHERE tbl_name = '{table}' AND sql IS NOT NULL";
            using var r = q.ExecuteReader();
            createSql = "";
            while (r.Read())
                if (r.GetString(0) == "table") createSql = r.GetString(1);
                else if (r.GetString(0) == "index") indexSql.Add(r.GetString(1));
        }
        var pattern = $"\"{column}\" INTEGER NOT NULL";
        if (!createSql.Contains(pattern)) throw new InvalidOperationException($"Schema-Umstellung {table}.{column}: unerwartete Definition");
        var tmp = table + "_new";
        var newSql = createSql.Replace(pattern, $"\"{column}\" INTEGER NULL")
                              .Replace($"CREATE TABLE \"{table}\"", $"CREATE TABLE \"{tmp}\"");

        using var off = conn.CreateCommand();
        off.CommandText = "PRAGMA foreign_keys = OFF";
        off.ExecuteNonQuery();
        using var tx = conn.BeginTransaction();
        void Exec(string sql) { using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = sql; c.ExecuteNonQuery(); }
        Exec($"DROP TABLE IF EXISTS \"{tmp}\"");
        Exec(newSql);
        Exec($"INSERT INTO \"{tmp}\" SELECT * FROM \"{table}\"");
        Exec($"DROP TABLE \"{table}\"");
        Exec($"ALTER TABLE \"{tmp}\" RENAME TO \"{table}\"");
        foreach (var ix in indexSql) Exec(ix);
        tx.Commit();
        using var on = conn.CreateCommand();
        on.CommandText = "PRAGMA foreign_keys = ON";
        on.ExecuteNonQuery();
    }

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
        """
        CREATE TABLE IF NOT EXISTS "TicketFiles" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_TicketFiles" PRIMARY KEY AUTOINCREMENT,
            "TicketId" INTEGER NOT NULL, "FileName" TEXT NOT NULL, "ContentType" TEXT NOT NULL, "Data" BLOB NOT NULL,
            "Size" INTEGER NOT NULL, "UserId" TEXT NULL, "CreatedAt" TEXT NOT NULL,
            CONSTRAINT "FK_TicketFiles_Tickets_TicketId" FOREIGN KEY ("TicketId") REFERENCES "Tickets" ("Id") ON DELETE CASCADE);
        CREATE INDEX IF NOT EXISTS "IX_TicketFiles_TicketId" ON "TicketFiles" ("TicketId");
        """,
        """
        CREATE TABLE IF NOT EXISTS "UserGridSettings" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_UserGridSettings" PRIMARY KEY AUTOINCREMENT,
            "UserId" TEXT NOT NULL, "GridKey" TEXT NOT NULL, "Json" TEXT NOT NULL, "UpdatedAt" TEXT NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_UserGridSettings_UserId_GridKey" ON "UserGridSettings" ("UserId", "GridKey");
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
            foreach (var (table, column) in MakeNullable) ApplyNullable(conn, table, column);
        }
        finally { conn.Close(); }
    }
}
