using Chimpiler.Kb.Models;

namespace Chimpiler.Kb.Abstractions;

/// <summary>High level façade over the knowledge base; hides storage, embedding and graph details.</summary>
public interface IKnowledgeBase
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stages a document from disk: chunks and embeds it, invisible to retrieval,
    /// until extraction is asserted with <see cref="AssertDocumentAsync"/>. An
    /// unchanged asserted document is a no-op. Returns the chunk count; staging
    /// alone is not indexing success.
    /// </summary>
    Task<int> AddDocumentAsync(string path, ChunkingOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Stages a document like <see cref="AddDocumentAsync"/> and reports the stored document and outcome.</summary>
    Task<KbStageResult> StageDocumentAsync(string path, ChunkingOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes indexing for a staged or legacy document: validates the extraction
    /// manifest (evidence in that document, stated/inferred classification with the
    /// inferred-confidence cap, alias collisions, relationship endpoints, and the
    /// zero-assertion reason gate) and registers every assertion atomically. Any
    /// failure rolls back, leaves the document staged, and records the reason.
    /// <paramref name="documentReference"/> is a document id or source path.
    /// </summary>
    Task<KbAssertResult> AssertDocumentAsync(string documentReference, KbAssertionManifest manifest, CancellationToken cancellationToken = default);

    /// <summary>Lists staged documents awaiting assertion, oldest first, with their reasons.</summary>
    Task<IReadOnlyList<KbDocument>> ListStagedDocumentsAsync(CancellationToken cancellationToken = default);

    /// <summary>Counts documents by lifecycle state, for staged and legacy-backfill progress.</summary>
    Task<KbIndexingStatus> GetIndexingStatusAsync(CancellationToken cancellationToken = default);

    Task RemoveDocumentAsync(string path, CancellationToken cancellationToken = default);

    Task<int> UpdateDocumentAsync(string path, ChunkingOptions? options = null, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KbDocument>> ListDocumentsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KbEntity>> ListEntitiesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers an agent-verified entity mention tied to evidence in an asserted or
    /// legacy source. This is enrichment of an already-indexed document; intake of a
    /// staged document goes through <see cref="AssertDocumentAsync"/>, and registering
    /// against a staged source is rejected.
    /// </summary>
    Task RegisterEntityAsync(KbEntityMention entity, string evidence, string sourcePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Vector search over asserted and legacy documents; staged documents are excluded. Each hit carries its document's update time and, when its chunk is
    /// evidence for assertions, the oldest asserted and last-verified stamps among them.
    /// Hits whose chunk carries only superseded assertions are excluded unless
    /// <paramref name="includeSuperseded"/> is set, in which case they are flagged
    /// through <see cref="SearchResult.IsSuperseded"/>.
    /// </summary>
    Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int topK = 5, bool includeSuperseded = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Vector search followed by bounded expansion through agent-authored evidence edges.
    /// The superseded-assertion exclusion applies to the vector seeds and to the
    /// graph-expanded hits alike, unless <paramref name="includeSuperseded"/> is set.
    /// </summary>
    Task<IReadOnlyList<SearchResult>> GraphSearchAsync(string query, int topK = 5, int depth = 1, bool includeSuperseded = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds an agent-confirmed relationship between previously registered live entity
    /// keys, as enrichment of an asserted or legacy source. Staged sources are rejected;
    /// intake goes through <see cref="AssertDocumentAsync"/>.
    /// </summary>
    Task AddEntityRelationshipAsync(KbEntityRelationship relationship, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the live assertions due for review: those whose last verification time
    /// (falling back to their assertion time) is older than <paramref name="cutoff"/>,
    /// oldest first. Each result carries the evidence and provenance recorded for the
    /// assertion so a verifier can re-check it against its source. Superseded assertions
    /// are history, not live claims, so they are never due.
    /// </summary>
    Task<IReadOnlyList<KbAssertion>> GetDueForReviewAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-stamps an assertion's last-verified time to now, recording that it was checked
    /// against its evidence. Throws when the node is not an assertion.
    /// </summary>
    Task VerifyAssertionAsync(long assertionNodeId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that the already-registered assertion <paramref name="newAssertionNodeId"/>
    /// replaces the assertion <paramref name="oldAssertionNodeId"/>: a supersedes edge links
    /// the replacement to the replaced assertion, and the replaced assertion is marked with
    /// the replacement's node id. Both stay stored; the replaced assertion stops being due
    /// for review. Throws when either node is not an assertion, or when an assertion is
    /// asked to supersede itself.
    /// </summary>
    Task SupersedeAssertionAsync(long oldAssertionNodeId, long newAssertionNodeId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the change feed since <paramref name="watermark"/>: every document added
    /// or updated, and every assertion added, verified, or superseded, strictly after
    /// that moment, oldest first. A consumer keeps the newest <see cref="KbChange.ChangedUtc"/>
    /// it has processed as its next watermark and so syncs incrementally instead of
    /// re-scanning the whole knowledge base.
    /// </summary>
    Task<IReadOnlyList<KbChange>> ListChangesSinceAsync(DateTimeOffset watermark, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns every pair of live relationship assertions that conflict: same subject
    /// and predicate, different objects. Superseded assertions are history, not live
    /// claims, so they never take part. Both assertions in a pair stay stored; the
    /// conflict is data for a verifier to settle, not an error.
    /// </summary>
    Task<IReadOnlyList<KbConflict>> ListConflictsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-chunks and re-embeds every known document, preserving each document's
    /// lifecycle state and assertions when its content is unchanged. A document
    /// whose content changed stages again and withdraws its prior assertions.
    /// </summary>
    Task<int> RebuildAsync(ChunkingOptions? options = null, CancellationToken cancellationToken = default);

    Task OptimizeAsync(CancellationToken cancellationToken = default);
}
