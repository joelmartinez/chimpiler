using Chimpiler.Kb.Models;

namespace Chimpiler.Kb.Abstractions;

/// <summary>Persists documents, chunks and their embeddings, and performs nearest-neighbour search.</summary>
public interface IVectorStore
{
    /// <summary>Creates or upgrades the underlying schema.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs database writes as one transaction, waiting out lock contention
    /// from other processes instead of failing. Work must be safe to re-run
    /// after a rollback.
    /// </summary>
    Task ExecuteInTransactionAsync(Func<Task> work, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or replaces a document row in the given lifecycle state. Staging a
    /// document clears its asserted stamp and zero-assertion reason; writing it
    /// back in a non-staged state (a rebuild that preserves state) keeps them.
    /// </summary>
    Task<long> UpsertDocumentAsync(string sourcePath, string title, string contentHash, string contentType, string state, string? stagedReason, CancellationToken cancellationToken = default);

    Task<KbDocument?> GetDocumentAsync(string sourcePath, CancellationToken cancellationToken = default);

    Task<KbDocument?> GetDocumentByIdAsync(long documentId, CancellationToken cancellationToken = default);

    /// <summary>Marks a document asserted: visible, with the assert completion time and any zero-assertion reason.</summary>
    Task MarkDocumentAssertedAsync(long documentId, DateTimeOffset assertedUtc, string? noAssertionsReason, CancellationToken cancellationToken = default);

    /// <summary>Records why a document is waiting or why its last assert attempt failed, without changing its state.</summary>
    Task SetStagedReasonAsync(long documentId, string reason, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KbDocument>> ListDocumentsAsync(CancellationToken cancellationToken = default);

    Task RemoveDocumentAsync(string sourcePath, CancellationToken cancellationToken = default);

    /// <summary>Removes all chunks, embeddings and graph nodes belonging to a document.</summary>
    Task ClearChunksAsync(long documentId, CancellationToken cancellationToken = default);

    Task<long> AddChunkAsync(long documentId, int ordinal, string text, string? heading, int tokenCount, float[] embedding, string providerName, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<EmbeddedKbChunk>> GetChunksForDocumentAsync(long documentId, CancellationToken cancellationToken = default);

    /// <summary>Returns the <paramref name="topK"/> chunks most similar to <paramref name="queryEmbedding"/>. Staged documents are never returned.</summary>
    Task<IReadOnlyList<SearchResult>> SearchAsync(float[] queryEmbedding, string providerName, int topK, CancellationToken cancellationToken = default);

    /// <summary>Fetches chunks by id for graph expansion. Chunks of staged documents are never returned.</summary>
    Task<IReadOnlyList<SearchResult>> GetChunksAsync(IReadOnlyCollection<long> chunkIds, CancellationToken cancellationToken = default);

    Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default);

    Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default);

    /// <summary>Reclaims space and refreshes statistics.</summary>
    Task OptimizeAsync(CancellationToken cancellationToken = default);
}
