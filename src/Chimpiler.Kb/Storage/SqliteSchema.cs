using Microsoft.Data.Sqlite;

namespace Chimpiler.Kb.Storage;

/// <summary>Versioned SQLite schema, applied incrementally and recorded in MigrationHistory.</summary>
public static class SqliteSchema
{
    /// <summary>Ordered list of migrations; append new entries, never edit existing ones.</summary>
    public static readonly IReadOnlyList<(string Id, string Sql)> Migrations = new List<(string, string)>
    {
        ("0001_initial", """
            CREATE TABLE IF NOT EXISTS Documents (
                Id           INTEGER PRIMARY KEY AUTOINCREMENT,
                SourcePath   TEXT NOT NULL UNIQUE,
                Title        TEXT NOT NULL,
                ContentHash  TEXT NOT NULL,
                ContentType  TEXT NOT NULL,
                UpdatedUtc   TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Chunks (
                Id         INTEGER PRIMARY KEY AUTOINCREMENT,
                DocumentId INTEGER NOT NULL REFERENCES Documents(Id) ON DELETE CASCADE,
                Ordinal    INTEGER NOT NULL,
                Text       TEXT NOT NULL,
                Heading    TEXT NULL,
                TokenCount INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_Chunks_DocumentId ON Chunks(DocumentId);

            CREATE TABLE IF NOT EXISTS Embeddings (
                ChunkId   INTEGER PRIMARY KEY REFERENCES Chunks(Id) ON DELETE CASCADE,
                Provider  TEXT NOT NULL,
                Dimension INTEGER NOT NULL,
                Vector    BLOB NOT NULL,
                Norm      REAL NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Nodes (
                Id         INTEGER PRIMARY KEY AUTOINCREMENT,
                Kind       TEXT NOT NULL,
                Key        TEXT NOT NULL,
                ChunkId    INTEGER NULL REFERENCES Chunks(Id) ON DELETE CASCADE,
                DocumentId INTEGER NULL REFERENCES Documents(Id) ON DELETE CASCADE,
                UNIQUE(Kind, Key)
            );

            CREATE TABLE IF NOT EXISTS Edges (
                Id           INTEGER PRIMARY KEY AUTOINCREMENT,
                SourceNodeId INTEGER NOT NULL REFERENCES Nodes(Id) ON DELETE CASCADE,
                TargetNodeId INTEGER NOT NULL REFERENCES Nodes(Id) ON DELETE CASCADE,
                Kind         TEXT NOT NULL,
                Weight       REAL NOT NULL DEFAULT 1.0,
                UNIQUE(SourceNodeId, TargetNodeId, Kind)
            );
            CREATE INDEX IF NOT EXISTS IX_Edges_Source ON Edges(SourceNodeId);
            CREATE INDEX IF NOT EXISTS IX_Edges_Target ON Edges(TargetNodeId);

            CREATE TABLE IF NOT EXISTS NodeMetadata (
                NodeId INTEGER NOT NULL REFERENCES Nodes(Id) ON DELETE CASCADE,
                Key    TEXT NOT NULL,
                Value  TEXT NOT NULL,
                PRIMARY KEY (NodeId, Key)
            );

            CREATE TABLE IF NOT EXISTS Settings (
                Key   TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );
            """),
        // Assertion freshness: entity and event nodes gain AssertedUtc / LastVerifiedUtc.
        // Rows that already exist have no true assertion time, so the backfill below estimates
        // AssertedUtc from the owning document's UpdatedUtc where one can be reached through
        // the node's mentions/evidence edge to a chunk node, and otherwise uses the time this
        // migration runs. Every backfilled row is marked AssertedUtcIsBackfilled = 1 so an
        // estimate is never mistaken for a true assertion time; the marker clears when the
        // assertion is genuinely registered again. LastVerifiedUtc starts equal to AssertedUtc.
        ("0002_assertion_timestamps", """
            ALTER TABLE Nodes ADD COLUMN AssertedUtc TEXT NULL;
            ALTER TABLE Nodes ADD COLUMN LastVerifiedUtc TEXT NULL;
            ALTER TABLE Nodes ADD COLUMN AssertedUtcIsBackfilled INTEGER NOT NULL DEFAULT 0;

            UPDATE Nodes
            SET AssertedUtc = COALESCE(
                    (SELECT doc.UpdatedUtc
                     FROM Edges edge
                     JOIN Nodes source ON source.Id = edge.SourceNodeId
                     JOIN Documents doc ON doc.Id = source.DocumentId
                     WHERE edge.TargetNodeId = Nodes.Id
                       AND edge.Kind IN ('mentions', 'evidence')
                     LIMIT 1),
                    strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                LastVerifiedUtc = COALESCE(
                    (SELECT doc.UpdatedUtc
                     FROM Edges edge
                     JOIN Nodes source ON source.Id = edge.SourceNodeId
                     JOIN Documents doc ON doc.Id = source.DocumentId
                     WHERE edge.TargetNodeId = Nodes.Id
                       AND edge.Kind IN ('mentions', 'evidence')
                     LIMIT 1),
                    strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                AssertedUtcIsBackfilled = 1
            WHERE Kind IN ('entity', 'event');
            """),
        // Staged indexing: indexing is only complete once extraction has been
        // asserted for a document. Existing documents become 'legacy' (visible,
        // backfillable through the assert step); newly added or changed
        // documents stage as 'staged' (invisible) until asserted.
        // AssertionSources records which document version asserted each entity
        // or relationship event, so a changed document can withdraw its prior
        // assertions after their evidence chunks have been deleted. Existing
        // assertions are backfilled from their mentions/evidence edges.
        ("0003_staged_indexing", """
            ALTER TABLE Documents ADD COLUMN State TEXT NOT NULL DEFAULT 'legacy';
            ALTER TABLE Documents ADD COLUMN StagedReason TEXT NULL;
            ALTER TABLE Documents ADD COLUMN AssertedUtc TEXT NULL;
            ALTER TABLE Documents ADD COLUMN NoAssertionsReason TEXT NULL;

            CREATE TABLE IF NOT EXISTS AssertionSources (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                NodeId        INTEGER NOT NULL REFERENCES Nodes(Id) ON DELETE CASCADE,
                DocumentId    INTEGER NULL REFERENCES Documents(Id) ON DELETE SET NULL,
                SourcePath    TEXT NOT NULL,
                ContentHash   TEXT NOT NULL,
                State         TEXT NOT NULL DEFAULT 'live',
                CreatedUtc    TEXT NOT NULL,
                SupersededUtc TEXT NULL,
                UNIQUE(NodeId, DocumentId, ContentHash)
            );
            CREATE INDEX IF NOT EXISTS IX_AssertionSources_NodeId ON AssertionSources(NodeId);
            CREATE INDEX IF NOT EXISTS IX_AssertionSources_DocumentId ON AssertionSources(DocumentId);

            INSERT OR IGNORE INTO AssertionSources
                (NodeId, DocumentId, SourcePath, ContentHash, State, CreatedUtc)
            SELECT DISTINCT
                edge.TargetNodeId,
                doc.Id,
                doc.SourcePath,
                doc.ContentHash,
                'live',
                COALESCE(target.AssertedUtc, doc.UpdatedUtc)
            FROM Edges edge
            JOIN Nodes source ON source.Id = edge.SourceNodeId
            JOIN Documents doc ON doc.Id = source.DocumentId
            JOIN Nodes target ON target.Id = edge.TargetNodeId
            WHERE edge.Kind IN ('mentions', 'evidence')
              AND target.Kind IN ('entity', 'event')
              AND source.DocumentId IS NOT NULL;
            """)
    };

    /// <summary>
    /// Reads the applied migration ids, or null when the database has not
    /// been initialized yet. Pure read: never takes a write lock.
    /// </summary>
    public static HashSet<string>? ReadApplied(SqliteConnection connection)
    {
        using (var exists = connection.CreateCommand())
        {
            exists.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'MigrationHistory';";
            if (Convert.ToInt64(exists.ExecuteScalar()) == 0)
            {
                return null;
            }
        }

        var applied = new HashSet<string>(StringComparer.Ordinal);
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT Id FROM MigrationHistory;";
        using var reader = read.ExecuteReader();
        while (reader.Read())
        {
            applied.Add(reader.GetString(0));
        }

        return applied;
    }

    /// <summary>Verifies a read-only connection sees a current schema; throws with guidance otherwise.</summary>
    public static void VerifyCurrent(SqliteConnection connection, string databasePath)
    {
        var applied = ReadApplied(connection);
        if (applied is null || Migrations.Any(m => !applied.Contains(m.Id)))
        {
            throw new InvalidOperationException(
                $"Knowledge base at {databasePath} is not initialized or needs migration. " +
                "Run a write command first, for example: chimpiler kb init");
        }
    }

    /// <summary>
    /// Applies any migrations that have not yet been recorded in the database.
    /// When the schema is already current this performs reads only, so merely
    /// opening the database never contends for the write lock.
    /// </summary>
    public static void Apply(SqliteConnection connection)
    {
        var applied = ReadApplied(connection);
        if (applied is not null && Migrations.All(m => applied.Contains(m.Id)))
        {
            return;
        }

        using (var create = connection.CreateCommand())
        {
            create.CommandText = """
                CREATE TABLE IF NOT EXISTS MigrationHistory (
                    Id        TEXT PRIMARY KEY,
                    AppliedUtc TEXT NOT NULL
                );
                """;
            create.ExecuteNonQuery();
        }

        applied ??= new HashSet<string>(StringComparer.Ordinal);

        foreach (var (id, sql) in Migrations)
        {
            if (applied.Contains(id))
            {
                continue;
            }

            using var transaction = connection.BeginTransaction();
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }

            using (var record = connection.CreateCommand())
            {
                record.Transaction = transaction;
                record.CommandText = "INSERT INTO MigrationHistory (Id, AppliedUtc) VALUES ($id, $utc);";
                record.Parameters.AddWithValue("$id", id);
                record.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
                record.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }
}
