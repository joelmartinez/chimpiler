using Chimpiler.Kb.Abstractions;
using Chimpiler.Kb.Models;
using Microsoft.Data.Sqlite;

namespace Chimpiler.Kb.Storage;

/// <summary>SQLite-backed vector store. Vectors are stored as float32 blobs and scored with cosine similarity.</summary>
public sealed class SqliteVectorStore : IVectorStore
{
    private readonly KbDatabase _database;

    public SqliteVectorStore(KbDatabase database) => _database = database;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _database.EnsureSchema();
        return Task.CompletedTask;
    }

    public Task ExecuteInTransactionAsync(Func<Task> work, CancellationToken cancellationToken = default) =>
        _database.ExecuteInTransactionAsync(work, cancellationToken);

    public async Task<long> UpsertDocumentAsync(string sourcePath, string title, string contentHash, string contentType, string state, string? stagedReason, CancellationToken cancellationToken = default)
    {
        using var command = _database.CreateCommand("""
            INSERT INTO Documents (SourcePath, Title, ContentHash, ContentType, UpdatedUtc, State, StagedReason)
            VALUES ($path, $title, $hash, $type, $utc, $state, $reason)
            ON CONFLICT(SourcePath) DO UPDATE SET
                Title = excluded.Title,
                ContentHash = excluded.ContentHash,
                ContentType = excluded.ContentType,
                UpdatedUtc = excluded.UpdatedUtc,
                State = excluded.State,
                StagedReason = excluded.StagedReason,
                AssertedUtc = CASE WHEN excluded.State = 'staged' THEN NULL ELSE Documents.AssertedUtc END,
                NoAssertionsReason = CASE WHEN excluded.State = 'staged' THEN NULL ELSE Documents.NoAssertionsReason END
            RETURNING Id;
            """);
        command.Parameters.AddWithValue("$path", sourcePath);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$hash", contentHash);
        command.Parameters.AddWithValue("$type", contentType);
        command.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$reason", (object?)stagedReason ?? DBNull.Value);

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(result);
    }

    private const string DocumentColumns =
        "Id, SourcePath, Title, ContentHash, ContentType, UpdatedUtc, State, StagedReason, AssertedUtc, NoAssertionsReason";

    public async Task<KbDocument?> GetDocumentAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        using var command = _database.CreateCommand(
            $"SELECT {DocumentColumns} FROM Documents WHERE SourcePath = $path;");
        command.Parameters.AddWithValue("$path", sourcePath);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadDocument(reader) : null;
    }

    public async Task<KbDocument?> GetDocumentByIdAsync(long documentId, CancellationToken cancellationToken = default)
    {
        using var command = _database.CreateCommand(
            $"SELECT {DocumentColumns} FROM Documents WHERE Id = $id;");
        command.Parameters.AddWithValue("$id", documentId);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadDocument(reader) : null;
    }

    public async Task<IReadOnlyList<KbDocument>> ListDocumentsAsync(CancellationToken cancellationToken = default)
    {
        using var command = _database.CreateCommand(
            $"SELECT {DocumentColumns} FROM Documents ORDER BY SourcePath;");

        var documents = new List<KbDocument>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            documents.Add(ReadDocument(reader));
        }

        return documents;
    }

    public async Task MarkDocumentAssertedAsync(long documentId, DateTimeOffset assertedUtc, string? noAssertionsReason, CancellationToken cancellationToken = default)
    {
        using var command = _database.CreateCommand("""
            UPDATE Documents
            SET State = 'asserted', StagedReason = NULL, AssertedUtc = $utc, NoAssertionsReason = $reason
            WHERE Id = $id;
            """);
        command.Parameters.AddWithValue("$id", documentId);
        command.Parameters.AddWithValue("$utc", assertedUtc.ToString("O"));
        command.Parameters.AddWithValue("$reason", (object?)noAssertionsReason ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetStagedReasonAsync(long documentId, string reason, CancellationToken cancellationToken = default)
    {
        using var command = _database.CreateCommand(
            "UPDATE Documents SET StagedReason = $reason WHERE Id = $id;");
        command.Parameters.AddWithValue("$id", documentId);
        command.Parameters.AddWithValue("$reason", reason);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveDocumentAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        using var command = _database.CreateCommand("DELETE FROM Documents WHERE SourcePath = $path;");
        command.Parameters.AddWithValue("$path", sourcePath);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearChunksAsync(long documentId, CancellationToken cancellationToken = default)
    {
        using var command = _database.CreateCommand("DELETE FROM Chunks WHERE DocumentId = $id;");
        command.Parameters.AddWithValue("$id", documentId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> AddChunkAsync(long documentId, int ordinal, string text, string? heading, int tokenCount, float[] embedding, string providerName, CancellationToken cancellationToken = default)
    {
        long chunkId;
        using (var command = _database.CreateCommand("""
            INSERT INTO Chunks (DocumentId, Ordinal, Text, Heading, TokenCount)
            VALUES ($doc, $ordinal, $text, $heading, $tokens)
            RETURNING Id;
            """))
        {
            command.Parameters.AddWithValue("$doc", documentId);
            command.Parameters.AddWithValue("$ordinal", ordinal);
            command.Parameters.AddWithValue("$text", text);
            command.Parameters.AddWithValue("$heading", (object?)heading ?? DBNull.Value);
            command.Parameters.AddWithValue("$tokens", tokenCount);
            chunkId = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        using (var command = _database.CreateCommand("""
            INSERT INTO Embeddings (ChunkId, Provider, Dimension, Vector, Norm)
            VALUES ($chunk, $provider, $dim, $vector, $norm);
            """))
        {
            command.Parameters.AddWithValue("$chunk", chunkId);
            command.Parameters.AddWithValue("$provider", providerName);
            command.Parameters.AddWithValue("$dim", embedding.Length);
            command.Parameters.AddWithValue("$vector", VectorCodec.Encode(embedding));
            command.Parameters.AddWithValue("$norm", VectorCodec.Norm(embedding));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return chunkId;
    }

    public async Task<IReadOnlyList<EmbeddedKbChunk>> GetChunksForDocumentAsync(long documentId, CancellationToken cancellationToken = default)
    {
        using var command = _database.CreateCommand("""
            SELECT c.Id, c.DocumentId, c.Text, e.Vector, e.Dimension
            FROM Chunks c
            JOIN Embeddings e ON e.ChunkId = c.Id
            WHERE c.DocumentId = $document;
            """);
        command.Parameters.AddWithValue("$document", documentId);

        var chunks = new List<EmbeddedKbChunk>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var dimension = reader.GetInt32(4);
            chunks.Add(new EmbeddedKbChunk(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                VectorCodec.Decode((byte[])reader["Vector"], dimension)));
        }

        return chunks;
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(float[] queryEmbedding, string providerName, int topK, CancellationToken cancellationToken = default)
    {
        if (topK <= 0)
        {
            return Array.Empty<SearchResult>();
        }

        var queryNorm = VectorCodec.Norm(queryEmbedding);
        var results = new List<SearchResult>();

        using var command = _database.CreateCommand("""
            SELECT c.Id, c.DocumentId, d.SourcePath, c.Text, c.Heading, d.UpdatedUtc, e.Vector, e.Norm, e.Dimension
            FROM Embeddings e
            JOIN Chunks c ON c.Id = e.ChunkId
            JOIN Documents d ON d.Id = c.DocumentId
            WHERE e.Dimension = $dim AND e.Provider = $provider AND d.State != 'staged';
            """);
        command.Parameters.AddWithValue("$dim", queryEmbedding.Length);
        command.Parameters.AddWithValue("$provider", providerName);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var dimension = reader.GetInt32(8);
            var vector = VectorCodec.Decode((byte[])reader["Vector"], dimension);
            var score = VectorCodec.CosineSimilarity(queryEmbedding, queryNorm, vector, reader.GetDouble(7));

            results.Add(new SearchResult
            {
                ChunkId = reader.GetInt64(0),
                DocumentId = reader.GetInt64(1),
                SourcePath = reader.GetString(2),
                Text = reader.GetString(3),
                Heading = reader.IsDBNull(4) ? null : reader.GetString(4),
                DocumentUpdatedUtc = DateTimeOffset.Parse(reader.GetString(5)),
                Score = score
            });
        }

        return results
            .OrderByDescending(r => r.Score)
            .Take(topK)
            .ToList();
    }

    public async Task<IReadOnlyList<SearchResult>> GetChunksAsync(IReadOnlyCollection<long> chunkIds, CancellationToken cancellationToken = default)
    {
        if (chunkIds.Count == 0)
        {
            return Array.Empty<SearchResult>();
        }

        var parameterNames = chunkIds.Select((_, index) => $"$id{index}").ToArray();
        using var command = _database.CreateCommand($"""
            SELECT c.Id, c.DocumentId, d.SourcePath, c.Text, c.Heading, d.UpdatedUtc
            FROM Chunks c
            JOIN Documents d ON d.Id = c.DocumentId
            WHERE c.Id IN ({string.Join(", ", parameterNames)}) AND d.State != 'staged';
            """);

        var i = 0;
        foreach (var id in chunkIds)
        {
            command.Parameters.AddWithValue(parameterNames[i++], id);
        }

        var results = new List<SearchResult>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new SearchResult
            {
                ChunkId = reader.GetInt64(0),
                DocumentId = reader.GetInt64(1),
                SourcePath = reader.GetString(2),
                Text = reader.GetString(3),
                Heading = reader.IsDBNull(4) ? null : reader.GetString(4),
                DocumentUpdatedUtc = DateTimeOffset.Parse(reader.GetString(5)),
                Score = 0,
                FromGraphExpansion = true
            });
        }

        return results;
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        using var command = _database.CreateCommand("SELECT Value FROM Settings WHERE Key = $key;");
        command.Parameters.AddWithValue("$key", key);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value as string;
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        using var command = _database.CreateCommand("""
            INSERT INTO Settings (Key, Value) VALUES ($key, $value)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """);
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task OptimizeAsync(CancellationToken cancellationToken = default)
    {
        using var analyze = _database.CreateCommand("ANALYZE;");
        await analyze.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        using var vacuum = _database.CreateCommand("VACUUM;");
        await vacuum.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static KbDocument ReadDocument(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        DateTimeOffset.Parse(reader.GetString(5)),
        reader.IsDBNull(6) ? KbDocumentStates.Legacy : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8)),
        reader.IsDBNull(9) ? null : reader.GetString(9));
}
