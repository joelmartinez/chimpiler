using System.Security.Cryptography;
using System.Text;
using Chimpiler.Kb.Abstractions;
using Chimpiler.Kb.Chunking;
using Chimpiler.Kb.Models;

namespace Chimpiler.Kb;

/// <summary>
/// Default <see cref="IKnowledgeBase"/>: chunk → embed → store → graph, and
/// query → embed → vector search → graph expansion → rank.
/// </summary>
public sealed partial class KnowledgeBase : IKnowledgeBase
{
    private static readonly string[] AgentTraversalEdgeKinds =
    [
        EdgeKinds.Mentions,
        EdgeKinds.Evidence,
        EdgeKinds.Subject,
        EdgeKinds.Object,
        EdgeKinds.AgentAsserted
    ];

    private readonly IVectorStore _vectorStore;
    private readonly IGraphStore _graphStore;
    private readonly IEmbeddingProvider _embeddingProvider;
    private readonly ChunkerRegistry _chunkers;
    private readonly bool _allowEmbeddingMismatch;

    public KnowledgeBase(
        IVectorStore vectorStore,
        IGraphStore graphStore,
        IEmbeddingProvider embeddingProvider,
        ChunkerRegistry chunkers,
        bool allowEmbeddingMismatch = false)
    {
        _vectorStore = vectorStore;
        _graphStore = graphStore;
        _embeddingProvider = embeddingProvider;
        _chunkers = chunkers;
        _allowEmbeddingMismatch = allowEmbeddingMismatch;
    }

    /// <summary>Weight applied to graph-expanded neighbours so they rank below direct vector hits.</summary>
    public double GraphExpansionWeight { get; init; } = 0.5;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _vectorStore.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var storedProvider = await _vectorStore.GetSettingAsync("embedding.provider", cancellationToken).ConfigureAwait(false);
        var storedDimension = await _vectorStore.GetSettingAsync("embedding.dimension", cancellationToken).ConfigureAwait(false);
        var embeddingsMismatch =
            (storedProvider is not null && !string.Equals(storedProvider, _embeddingProvider.Name, StringComparison.Ordinal)) ||
            (storedDimension is not null && !string.Equals(storedDimension, _embeddingProvider.Dimension.ToString(), StringComparison.Ordinal));
        if (embeddingsMismatch && !_allowEmbeddingMismatch)
        {
            throw new InvalidOperationException(
                $"Knowledge base embeddings use '{storedProvider}' ({storedDimension} dimensions), but the active provider is '{_embeddingProvider.Name}' ({_embeddingProvider.Dimension} dimensions). Run 'chimpiler kb rebuild --model <model>' to switch models.");
        }

        if (embeddingsMismatch)
        {
            // Keep the old settings until the replacement embeddings have all been written.
            return;
        }

        if (!string.Equals(storedProvider, _embeddingProvider.Name, StringComparison.Ordinal))
        {
            await _vectorStore.SetSettingAsync("embedding.provider", _embeddingProvider.Name, cancellationToken).ConfigureAwait(false);
        }

        if (!string.Equals(storedDimension, _embeddingProvider.Dimension.ToString(), StringComparison.Ordinal))
        {
            await _vectorStore.SetSettingAsync("embedding.dimension", _embeddingProvider.Dimension.ToString(), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<int> AddDocumentAsync(string path, ChunkingOptions? options = null, CancellationToken cancellationToken = default) =>
        (await StageDocumentAsync(path, options, cancellationToken).ConfigureAwait(false)).ChunkCount;

    public async Task<KbStageResult> StageDocumentAsync(string path, ChunkingOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Document not found: {path}", path);
        }

        var fullPath = Path.GetFullPath(path);
        var text = await File.ReadAllTextAsync(fullPath, cancellationToken).ConfigureAwait(false);
        return await IndexAsync(fullPath, text, options ?? ChunkingOptions.Default, cancellationToken, IndexMode.Stage).ConfigureAwait(false);
    }

    public async Task RemoveDocumentAsync(string path, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        await _vectorStore.ExecuteInTransactionAsync(async () =>
        {
            var document = await _vectorStore.GetDocumentAsync(fullPath, cancellationToken).ConfigureAwait(false)
                ?? await _vectorStore.GetDocumentAsync(path, cancellationToken).ConfigureAwait(false);
            if (document is not null)
            {
                // Withdraw the document's assertions before its chunks cascade away;
                // the provenance rows themselves survive with the source path and hash.
                var affected = await _graphStore
                    .SupersedeAssertionSourcesForDocumentAsync(document.Id, DateTimeOffset.UtcNow, cancellationToken)
                    .ConfigureAwait(false);
                await WithdrawNodesWithNoLiveSourcesAsync(affected, "source document removed", cancellationToken).ConfigureAwait(false);
            }

            await _vectorStore.RemoveDocumentAsync(document?.SourcePath ?? fullPath, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<int> UpdateDocumentAsync(string path, ChunkingOptions? options = null, CancellationToken cancellationToken = default) =>
        AddDocumentAsync(path, options, cancellationToken);

    public Task<IReadOnlyList<KbDocument>> ListDocumentsAsync(CancellationToken cancellationToken = default) =>
        _vectorStore.ListDocumentsAsync(cancellationToken);

    public async Task<IReadOnlyList<KbDocument>> ListStagedDocumentsAsync(CancellationToken cancellationToken = default) =>
        (await _vectorStore.ListDocumentsAsync(cancellationToken).ConfigureAwait(false))
            .Where(document => document.State == KbDocumentStates.Staged)
            .OrderBy(document => document.UpdatedUtc)
            .ThenBy(document => document.Id)
            .ToList();

    public async Task<KbIndexingStatus> GetIndexingStatusAsync(CancellationToken cancellationToken = default)
    {
        var documents = await _vectorStore.ListDocumentsAsync(cancellationToken).ConfigureAwait(false);
        return new KbIndexingStatus(
            documents.Count(document => document.State == KbDocumentStates.Legacy),
            documents.Count(document => document.State == KbDocumentStates.Staged),
            documents.Count(document => document.State == KbDocumentStates.Asserted));
    }

    public async Task<IReadOnlyList<KbEntity>> ListEntitiesAsync(CancellationToken cancellationToken = default)
    {
        var nodes = await _graphStore.GetNodesByKindAsync(NodeKinds.Entity, cancellationToken).ConfigureAwait(false);
        var invisible = await GetInvisibleAssertionIdsAsync(nodes.Select(node => node.Id).ToList(), cancellationToken).ConfigureAwait(false);
        var entities = new List<KbEntity>(nodes.Count);
        foreach (var node in nodes)
        {
            if (invisible.Contains(node.Id))
            {
                continue;
            }

            var metadata = await _graphStore.GetNodeMetadataAsync(node.Id, cancellationToken).ConfigureAwait(false);
            if (metadata.ContainsKey("superseded-by-node-id"))
            {
                continue;
            }

            entities.Add(new KbEntity(
                node.Key,
                metadata.GetValueOrDefault("entity.kind", "unknown"),
                metadata.GetValueOrDefault("entity.surface", node.Key),
                node.AssertedUtc,
                node.LastVerifiedUtc,
                node.AssertedUtcIsBackfilled));
        }

        return entities.OrderBy(entity => entity.Key, StringComparer.Ordinal).ToList();
    }

    public async Task RegisterEntityAsync(KbEntityMention entity, string evidence, string sourcePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entity.Key);
        ArgumentException.ThrowIfNullOrWhiteSpace(entity.Kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(entity.Surface);

        await _vectorStore.ExecuteInTransactionAsync(async () =>
        {
            var match = await FindEvidenceChunkNodeAsync(sourcePath, evidence, cancellationToken).ConfigureAwait(false);
            RequireAssertedOrLegacy(match.Document, "register an entity");
            await RegisterEntityNodeAsync(
                entity.Key, entity.Kind, entity.Surface, match, assertionType: null, confidence: null,
                origin: "standalone-enrichment", cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<long> RegisterEntityNodeAsync(
        string key,
        string kind,
        string surface,
        EvidenceMatch match,
        string? assertionType,
        double? confidence,
        string origin,
        CancellationToken cancellationToken)
    {
        var entityNodeId = await _graphStore
            .UpsertNodeAsync(NodeKinds.Entity, key, chunkId: null, documentId: null, cancellationToken)
            .ConfigureAwait(false);
        // The knowledge base stamps assertions itself; caller-supplied stamps are ignored.
        // LastVerifiedUtc starts equal to AssertedUtc (see SqliteGraphStore.StampNodeAssertionAsync).
        await _graphStore.StampNodeAssertionAsync(entityNodeId, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
        await _graphStore.SetNodeMetadataAsync(entityNodeId, "entity.kind", kind, cancellationToken).ConfigureAwait(false);
        await _graphStore.SetNodeMetadataAsync(entityNodeId, "entity.surface", surface, cancellationToken).ConfigureAwait(false);
        await _graphStore.SetNodeMetadataAsync(entityNodeId, "assertion.origin", origin, cancellationToken).ConfigureAwait(false);
        if (assertionType is not null)
        {
            await _graphStore.SetNodeMetadataAsync(entityNodeId, "assertion.type", assertionType, cancellationToken).ConfigureAwait(false);
        }

        if (confidence is not null)
        {
            await _graphStore.SetNodeMetadataAsync(entityNodeId, "assertion.confidence",
                confidence.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        }

        await ClearWithdrawnMarkersAsync(entityNodeId, cancellationToken).ConfigureAwait(false);
        await _graphStore.AddEdgeAsync(match.Node.Id, entityNodeId, EdgeKinds.Mentions, 1.0, cancellationToken).ConfigureAwait(false);
        await _graphStore.RecordAssertionSourceAsync(
            entityNodeId, match.Document.Id, match.Document.SourcePath, match.Document.ContentHash, cancellationToken).ConfigureAwait(false);
        return entityNodeId;
    }

    private static void RequireAssertedOrLegacy(KbDocument document, string action)
    {
        if (document.State == KbDocumentStates.Staged)
        {
            throw new InvalidOperationException(
                $"Document {document.Id} ({document.SourcePath}) is staged, so it is not indexed yet and cannot be used to {action}. " +
                $"Complete intake with 'chimpiler kb assert --doc {document.Id} --assertions <manifest.json>' first; " +
                "standalone entity/relate commands are enrichment for asserted or legacy documents.");
        }
    }

    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string query, int topK = 5, bool includeSuperseded = false, CancellationToken cancellationToken = default)
    {
        var embeddings = await _embeddingProvider.EmbedQueriesAsync(new[] { query }, cancellationToken).ConfigureAwait(false);
        // Filtering happens after ranking, so an excluding search over-fetches and then
        // trims back to topK; an including search needs no headroom.
        var fetchK = includeSuperseded ? topK : Math.Max(topK * 4, topK + 10);
        var ranked = await _vectorStore.SearchAsync(embeddings[0], _embeddingProvider.Name, fetchK, cancellationToken).ConfigureAwait(false);
        var annotated = await AnnotateResultsAsync(ranked, cancellationToken).ConfigureAwait(false);
        return annotated
            .Where(result => includeSuperseded || !result.IsSuperseded)
            .Take(topK)
            .ToList();
    }

    public async Task<IReadOnlyList<SearchResult>> GraphSearchAsync(string query, int topK = 5, int depth = 2, bool includeSuperseded = false, CancellationToken cancellationToken = default)
    {
        var seeds = await SearchAsync(query, topK, includeSuperseded, cancellationToken).ConfigureAwait(false);
        var seedChunkIds = seeds.Select(s => s.ChunkId).ToList();
        var seedNodes = await _graphStore.GetNodesForChunksAsync(seedChunkIds, cancellationToken).ConfigureAwait(false);
        var traversalSeedNodeIds = seedNodes.Select(node => node.Id).Distinct().ToList();
        if (traversalSeedNodeIds.Count == 0)
        {
            return seeds;
        }

        if (depth <= 0)
        {
            return seeds;
        }

        // Each relationship consumes entity → event → entity edges; account for the seed mention
        // and the evidence mention that returns from the final entity to a source chunk.
        var nodeDepth = (depth * 3) + 1;
        var traversals = (await _graphStore
                .TraverseAsync(traversalSeedNodeIds, nodeDepth, AgentTraversalEdgeKinds, cancellationToken)
                .ConfigureAwait(false))
            .Where(traversal => !seedChunkIds.Contains(traversal.ChunkId))
            .ToList();

        // A trail may not pass through an assertion whose source is staged or
        // superseded: that claim is withdrawn, so it cannot bridge retrieval.
        var pathNodeIds = traversals.SelectMany(traversal => traversal.NodeIds).Distinct().ToList();
        var pathNodes = await _graphStore.GetNodesAsync(pathNodeIds, cancellationToken).ConfigureAwait(false);
        var assertionPathIds = pathNodes
            .Where(node => node.Kind is NodeKinds.Entity or NodeKinds.Event)
            .Select(node => node.Id)
            .ToList();
        var invisiblePathIds = await GetInvisibleAssertionIdsAsync(assertionPathIds, cancellationToken).ConfigureAwait(false);
        if (invisiblePathIds.Count > 0)
        {
            traversals = traversals
                .Where(traversal => !traversal.NodeIds.Any(invisiblePathIds.Contains))
                .ToList();
        }

        // Trail scoring (2026-12-18 eval family): neighbours rank by the best
        // trail that reaches them, with degree downweighting per entity on the
        // trail and a heavy penalty for trails through a hub the query does
        // not name, and a per-edge predicate factor (canonical edges boost,
        // provisional edges weigh less, neither is filtered out). Before
        // this, every neighbour carried one flat score and
        // ordering fell to chunk id, so hub-flooded trails crowded out the
        // trails a question actually asked for.
        var trailScores = await ScoreTrailsAsync(traversals, pathNodes, query, cancellationToken).ConfigureAwait(false);

        var trails = await DescribeTrailsAsync(traversals, cancellationToken).ConfigureAwait(false);
        var neighbourChunks = await _vectorStore.GetChunksAsync(traversals.Select(traversal => traversal.ChunkId).ToList(), cancellationToken).ConfigureAwait(false);
        var neighboursByDocument = (await AnnotateResultsAsync(neighbourChunks, cancellationToken).ConfigureAwait(false))
            .Where(result => includeSuperseded || !result.IsSuperseded)
            .Select(result => result with { GraphTrail = trails.GetValueOrDefault(result.ChunkId) })
            .GroupBy(result => result.DocumentId)
            .Select(group => group
                .OrderByDescending(result => trailScores.GetValueOrDefault(result.ChunkId))
                .ThenBy(result => result.ChunkId)
                .First())
            .OrderByDescending(result => trailScores.GetValueOrDefault(result.ChunkId))
            .ThenBy(result => result.ChunkId)
            .ToList();
        var neighbours = neighboursByDocument.Take(topK).ToList();

        // Safety net (2026-12-20 eval): merge the plain search's top
        // documents into the graph results so a document that ranks well
        // on text relevance cannot vanish purely because graph routing
        // steered around it — the weekly eval's Q6/Q7 regression, where
        // the sole-source hub document (corpus/xaius-trialpilot.md) was
        // neither a seed nor a trail-ranked neighbour, although it sat
        // in the plain search's top twenty chunks for both questions.
        // The net reads an expanded plain search (topK*8 chunks, the
        // first topK*4 distinct documents — the Q7 hub document sits at
        // distinct rank 12 for its question), rescues only documents
        // the graph side dropped, and caps the rescue at topK*2
        // documents (for the Q7 question five other plain-ranked
        // documents the graph side dropped sit ahead of the hub
        // document, so a topK cap would cut exactly the document the
        // net exists to save); rescued chunks are scored below the
        // direct seeds in the combination below, so the existing
        // ordering is untouched.
        var plainRanked = await SearchAsync(query, Math.Max(topK * 8, topK + 10), includeSuperseded, cancellationToken).ConfigureAwait(false);
        var seedDocumentIds = seeds.Select(result => result.DocumentId).ToHashSet();
        var neighbourDocumentIds = neighbours.Select(result => result.DocumentId).ToHashSet();
        var rescued = plainRanked
            .Where(result => !seedDocumentIds.Contains(result.DocumentId) && !neighbourDocumentIds.Contains(result.DocumentId))
            .GroupBy(result => result.DocumentId)
            .Select(group => group.First())
            .Take(topK * 4)
            .Take(topK * 2)
            .ToList();
        var lowestSeedScore = seeds.Count == 0 ? 1.0 : seeds.Min(s => s.Score);

        var combined = seeds
            .Concat(neighbours.Select(n => n with
            {
                Score = lowestSeedScore * GraphExpansionWeight * trailScores.GetValueOrDefault(n.ChunkId, 1.0),
            }))
            .Concat(rescued.Select(n => n with
            {
                Score = n.Score * GraphExpansionWeight,
            }))
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.ChunkId)
            .ToList();

        return combined;
    }

    public async Task AddEntityRelationshipAsync(KbEntityRelationship relationship, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relationship.SubjectKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(relationship.Predicate);
        ArgumentException.ThrowIfNullOrWhiteSpace(relationship.ObjectKey);
        if (relationship.Confidence is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(relationship), "Relationship confidence must be between 0 and 1.");
        }

        await _vectorStore.ExecuteInTransactionAsync(async () =>
        {
            var subject = await RequireEntityAsync(relationship.SubjectKey, cancellationToken).ConfigureAwait(false);
            var target = await RequireEntityAsync(relationship.ObjectKey, cancellationToken).ConfigureAwait(false);
            var invisible = await GetInvisibleAssertionIdsAsync(new[] { subject.Id, target.Id }, cancellationToken).ConfigureAwait(false);
            if (invisible.Count > 0)
            {
                var withdrawnKey = invisible.Contains(subject.Id) ? relationship.SubjectKey : relationship.ObjectKey;
                throw new InvalidOperationException(
                    $"Entity '{withdrawnKey}' is not a live assertion (its source is staged or superseded). " +
                    "Assert its source document first, or include the entity in that document's assert manifest.");
            }

            var evidence = await FindEvidenceChunkNodeAsync(relationship.SourcePath, relationship.Evidence, cancellationToken).ConfigureAwait(false);
            RequireAssertedOrLegacy(evidence.Document, "add a relationship");
            var eventNodeId = await AddRelationshipEventAsync(
                subject.Id, target.Id, relationship with { Evidence = evidence.CanonicalEvidence },
                evidence.Node.Id, assertionType: null, cancellationToken).ConfigureAwait(false);
            await _graphStore.RecordAssertionSourceAsync(
                eventNodeId, evidence.Document.Id, evidence.Document.SourcePath, evidence.Document.ContentHash, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<KbAssertion>> GetDueForReviewAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        var assertions = new List<KbAssertion>();
        foreach (var kind in new[] { NodeKinds.Entity, NodeKinds.Event })
        {
            var nodes = await _graphStore.GetNodesByKindAsync(kind, cancellationToken).ConfigureAwait(false);
            var invisible = await GetInvisibleAssertionIdsAsync(nodes.Select(node => node.Id).ToList(), cancellationToken).ConfigureAwait(false);
            foreach (var node in nodes)
            {
                if (node.AssertedUtc is null || invisible.Contains(node.Id))
                {
                    continue;
                }

                var assertion = await BuildAssertionAsync(node, cancellationToken).ConfigureAwait(false);
                if (assertion.SupersededByNodeId is not null)
                {
                    continue;
                }

                if (assertion.EffectiveVerifiedUtc is { } effective && effective < cutoff)
                {
                    assertions.Add(assertion);
                }
            }
        }

        return assertions
            .OrderBy(assertion => assertion.EffectiveVerifiedUtc)
            .ThenBy(assertion => assertion.NodeId)
            .ToList();
    }

    public async Task VerifyAssertionAsync(long assertionNodeId, CancellationToken cancellationToken = default)
    {
        var verified = await _graphStore
            .VerifyNodeAssertionAsync(assertionNodeId, DateTimeOffset.UtcNow, cancellationToken)
            .ConfigureAwait(false);
        if (!verified)
        {
            throw new InvalidOperationException($"Node {assertionNodeId} is not an assertion, so it cannot be verified.");
        }
    }

    public async Task SupersedeAssertionAsync(long oldAssertionNodeId, long newAssertionNodeId, CancellationToken cancellationToken = default)
    {
        if (oldAssertionNodeId == newAssertionNodeId)
        {
            throw new ArgumentException("An assertion cannot supersede itself.", nameof(newAssertionNodeId));
        }

        var nodes = await _graphStore.GetNodesAsync(new[] { oldAssertionNodeId, newAssertionNodeId }, cancellationToken).ConfigureAwait(false);
        foreach (var (nodeId, role) in new[] { (oldAssertionNodeId, "replaced"), (newAssertionNodeId, "replacement") })
        {
            var node = nodes.FirstOrDefault(candidate => candidate.Id == nodeId);
            if (node is null || node.AssertedUtc is null)
            {
                throw new InvalidOperationException($"Node {nodeId} is not an assertion, so it cannot take part in a supersede as the {role} assertion.");
            }
        }

        // The edge reads in the direction of the claim it makes: the replacement supersedes the replaced.
        await _graphStore.AddEdgeAsync(newAssertionNodeId, oldAssertionNodeId, EdgeKinds.Supersedes, 1.0, cancellationToken).ConfigureAwait(false);
        await _graphStore.SetNodeMetadataAsync(oldAssertionNodeId, "superseded-by-node-id", newAssertionNodeId.ToString(), cancellationToken).ConfigureAwait(false);
        // The change feed needs the moment of the supersede itself; neither assertion's
        // own stamps carry it, so it is recorded here alongside the replacement link.
        await _graphStore.SetNodeMetadataAsync(oldAssertionNodeId, "superseded-utc", DateTimeOffset.UtcNow.ToString("O"), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<KbChange>> ListChangesSinceAsync(DateTimeOffset watermark, CancellationToken cancellationToken = default)
    {
        var changes = new List<KbChange>();

        foreach (var document in await _vectorStore.ListDocumentsAsync(cancellationToken).ConfigureAwait(false))
        {
            // A staged document is not indexed yet, so it does not enter the feed;
            // it appears when asserted, at the assert moment.
            if (document.State == KbDocumentStates.Staged)
            {
                continue;
            }

            var changedUtc = document.AssertedUtc is { } assertedUtc && assertedUtc > document.UpdatedUtc
                ? assertedUtc
                : document.UpdatedUtc;
            if (changedUtc > watermark)
            {
                changes.Add(new KbChange(KbChangeKinds.DocumentChanged, changedUtc, Document: document));
            }
        }

        // Replacement nodes are looked up once, up front: a superseded assertion whose
        // supersede moment was never stamped (it predates the stamp) falls back to its
        // replacement's assertion time, the closest recorded moment to the supersede.
        var nodesByKind = new List<KbNode>();
        foreach (var kind in new[] { NodeKinds.Entity, NodeKinds.Event })
        {
            nodesByKind.AddRange(await _graphStore.GetNodesByKindAsync(kind, cancellationToken).ConfigureAwait(false));
        }

        var nodesById = nodesByKind.ToDictionary(node => node.Id);
        var invisibleAssertions = await GetInvisibleAssertionIdsAsync(
            nodesByKind.Select(node => node.Id).ToList(), cancellationToken).ConfigureAwait(false);
        foreach (var node in nodesByKind)
        {
            if (node.AssertedUtc is not { } assertedUtc || invisibleAssertions.Contains(node.Id))
            {
                continue;
            }

            var assertion = await BuildAssertionAsync(node, cancellationToken).ConfigureAwait(false);
            if (assertedUtc > watermark)
            {
                changes.Add(new KbChange(KbChangeKinds.AssertionAdded, assertedUtc, Assertion: assertion));
            }

            // At registration the last-verified stamp equals the asserted stamp, so a
            // strictly later last-verified stamp is a verification that happened after
            // the assertion was added, and it is reported at its own moment.
            if (node.LastVerifiedUtc is { } verifiedUtc && verifiedUtc > assertedUtc && verifiedUtc > watermark)
            {
                changes.Add(new KbChange(KbChangeKinds.AssertionVerified, verifiedUtc, Assertion: assertion));
            }

            if (assertion.SupersededByNodeId is { } replacementId)
            {
                var metadata = await _graphStore.GetNodeMetadataAsync(node.Id, cancellationToken).ConfigureAwait(false);
                DateTimeOffset? supersededUtc = null;
                if (metadata.TryGetValue("superseded-utc", out var stamped) &&
                    DateTimeOffset.TryParse(stamped, out var parsed))
                {
                    supersededUtc = parsed;
                }
                else if (nodesById.TryGetValue(replacementId, out var replacement))
                {
                    supersededUtc = replacement.AssertedUtc;
                }

                if (supersededUtc is { } superseded && superseded > watermark)
                {
                    changes.Add(new KbChange(KbChangeKinds.AssertionSuperseded, superseded, Assertion: assertion));
                }
            }
        }

        return changes
            .OrderBy(change => change.ChangedUtc)
            .ThenBy(change => change.Kind, StringComparer.Ordinal)
            .ThenBy(change => change.Document?.Id ?? change.Assertion?.NodeId ?? 0)
            .ToList();
    }

    public async Task<IReadOnlyList<KbConflict>> ListConflictsAsync(CancellationToken cancellationToken = default)
    {
        var live = new List<KbAssertion>();
        var eventNodes = await _graphStore.GetNodesByKindAsync(NodeKinds.Event, cancellationToken).ConfigureAwait(false);
        var invisibleEvents = await GetInvisibleAssertionIdsAsync(
            eventNodes.Select(node => node.Id).ToList(), cancellationToken).ConfigureAwait(false);
        foreach (var node in eventNodes)
        {
            if (node.AssertedUtc is null || invisibleEvents.Contains(node.Id))
            {
                continue;
            }

            var assertion = await BuildAssertionAsync(node, cancellationToken).ConfigureAwait(false);
            if (assertion.SupersededByNodeId is not null ||
                assertion.SubjectKey is null || assertion.Predicate is null || assertion.ObjectKey is null)
            {
                continue;
            }

            live.Add(assertion);
        }

        // Conflicts gating (2026-12-18 build sub-chunk 2): only single-valued
        // canonical predicates can contradict — a subject has exactly one true
        // object for located_in / is_a / spouse_of / held_at, so two different
        // live objects are a real candidate. Multi-valued predicates (directed,
        // uses, approved, …) and unmapped provisional spellings produce only
        // false positives: the step (3) eval cut 680 baseline pairs to 2
        // candidates this way, and moved_to is demoted out of the single-valued
        // set (its only candidate was a temporal migration). Grouping keys on
        // the canonical form, so different spellings of one canonical claim
        // ("lives in" vs "is located in") still meet.
        var conflicts = new List<KbConflict>();
        foreach (var group in live
            .Select(assertion => (Assertion: assertion, Canonical: CanonicalPredicates.Resolve(assertion.Predicate)))
            .Where(pair => pair.Canonical is not null && CanonicalPredicates.IsSingleValued(pair.Canonical))
            .GroupBy(pair => (pair.Assertion.SubjectKey, pair.Canonical)))
        {
            var ordered = group.Select(pair => pair.Assertion).OrderBy(assertion => assertion.NodeId).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                for (var j = i + 1; j < ordered.Count; j++)
                {
                    if (!string.Equals(ordered[i].ObjectKey, ordered[j].ObjectKey, StringComparison.Ordinal))
                    {
                        conflicts.Add(new KbConflict(ordered[i], ordered[j]));
                    }
                }
            }
        }

        return conflicts
            .OrderBy(conflict => conflict.First.NodeId)
            .ThenBy(conflict => conflict.Second.NodeId)
            .ToList();
    }

    /// <summary>
    /// Attaches freshness data to search hits. A hit's chunk carries the assertions it is
    /// evidence for: entity nodes reached through the chunk node's mentions edges and
    /// event nodes reached through its evidence edges. The hit reports the oldest asserted
    /// and last-verified stamps among those assertions, and is superseded when it carries
    /// at least one assertion and every one of them has been superseded. Hits whose chunk
    /// carries no assertion keep null stamps and are never superseded.
    /// </summary>
    private async Task<IReadOnlyList<SearchResult>> AnnotateResultsAsync(IReadOnlyList<SearchResult> results, CancellationToken cancellationToken)
    {
        if (results.Count == 0)
        {
            return results;
        }

        var chunkNodes = (await _graphStore
                .GetNodesForChunksAsync(results.Select(result => result.ChunkId).Distinct().ToList(), cancellationToken)
                .ConfigureAwait(false))
            .Where(node => node.Kind == NodeKinds.Chunk && node.ChunkId is not null)
            .ToList();
        if (chunkNodes.Count == 0)
        {
            return results;
        }

        var chunkNodeIds = chunkNodes.Select(node => node.Id).ToList();
        var edges = await _graphStore.GetEdgesForNodesAsync(chunkNodeIds, cancellationToken).ConfigureAwait(false);
        var assertionIdsByChunkNode = chunkNodes.ToDictionary(node => node.Id, _ => new List<long>());
        foreach (var edge in edges)
        {
            if ((edge.Kind == EdgeKinds.Mentions || edge.Kind == EdgeKinds.Evidence) &&
                assertionIdsByChunkNode.TryGetValue(edge.SourceNodeId, out var assertionIds) &&
                !assertionIds.Contains(edge.TargetNodeId))
            {
                assertionIds.Add(edge.TargetNodeId);
            }
        }

        var assertionNodeIds = assertionIdsByChunkNode.Values.SelectMany(ids => ids).Distinct().ToList();
        if (assertionNodeIds.Count == 0)
        {
            return results;
        }

        var assertionNodes = (await _graphStore.GetNodesAsync(assertionNodeIds, cancellationToken).ConfigureAwait(false))
            .Where(node => node.AssertedUtc is not null)
            .ToDictionary(node => node.Id);
        if (assertionNodes.Count == 0)
        {
            return results;
        }

        var supersededById = new Dictionary<long, bool>();
        foreach (var assertionId in assertionNodes.Keys)
        {
            var metadata = await _graphStore.GetNodeMetadataAsync(assertionId, cancellationToken).ConfigureAwait(false);
            supersededById[assertionId] = metadata.ContainsKey("superseded-by-node-id") || metadata.ContainsKey("withdrawn-utc");
        }

        var chunkNodeByChunkId = chunkNodes.ToDictionary(node => node.ChunkId!.Value, node => node.Id);
        var annotated = new List<SearchResult>(results.Count);
        foreach (var result in results)
        {
            if (!chunkNodeByChunkId.TryGetValue(result.ChunkId, out var chunkNodeId) ||
                !assertionIdsByChunkNode.TryGetValue(chunkNodeId, out var assertionIds))
            {
                annotated.Add(result);
                continue;
            }

            var carried = assertionIds
                .Select(id => assertionNodes.GetValueOrDefault(id))
                .Where(node => node is not null)
                .Select(node => node!)
                .ToList();
            if (carried.Count == 0)
            {
                annotated.Add(result);
                continue;
            }

            var oldestAsserted = carried.OrderBy(node => node.AssertedUtc).First();
            annotated.Add(result with
            {
                AssertedUtc = oldestAsserted.AssertedUtc,
                LastVerifiedUtc = carried.Min(node => node.LastVerifiedUtc ?? node.AssertedUtc),
                AssertedUtcIsBackfilled = oldestAsserted.AssertedUtcIsBackfilled,
                IsSuperseded = carried.All(node => supersededById.GetValueOrDefault(node.Id))
            });
        }

        return annotated;
    }

    /// <summary>
    /// Assembles the verifier-facing form of one assertion node: for an event node, the
    /// subject, predicate, object, evidence, and provenance from its metadata, with the
    /// source path resolved through its evidence chunk; for an entity node, the evidence
    /// chunk that mentions it and that chunk's source path.
    /// </summary>
    private async Task<KbAssertion> BuildAssertionAsync(KbNode node, CancellationToken cancellationToken)
    {
        var metadata = await _graphStore.GetNodeMetadataAsync(node.Id, cancellationToken).ConfigureAwait(false);
        var edges = await _graphStore.GetEdgesForNodesAsync(new[] { node.Id }, cancellationToken).ConfigureAwait(false);

        string? evidence = null;
        string? sourcePath = null;
        var evidenceEdgeKind = node.Kind == NodeKinds.Event ? EdgeKinds.Evidence : EdgeKinds.Mentions;
        if (node.Kind == NodeKinds.Event)
        {
            evidence = metadata.GetValueOrDefault("event.evidence");
        }

        // GetChunksAsync never returns staged chunks, so trying each evidence edge
        // resolves provenance through a visible source when one exists.
        foreach (var evidenceEdge in edges.Where(edge => edge.Kind == evidenceEdgeKind && edge.TargetNodeId == node.Id))
        {
            var chunkNode = (await _graphStore.GetNodesAsync(new[] { evidenceEdge.SourceNodeId }, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
            if (chunkNode?.ChunkId is not { } chunkId)
            {
                continue;
            }

            var chunk = (await _vectorStore.GetChunksAsync(new[] { chunkId }, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
            if (chunk is not null)
            {
                sourcePath = chunk.SourcePath;
                evidence ??= chunk.Text;
                break;
            }
        }

        long? supersededByNodeId = null;
        if (metadata.TryGetValue("superseded-by-node-id", out var supersededBy) &&
            long.TryParse(supersededBy, out var parsedSupersededBy))
        {
            supersededByNodeId = parsedSupersededBy;
        }

        return new KbAssertion(
            node.Id,
            node.Kind,
            node.Key,
            node.Kind == NodeKinds.Event ? metadata.GetValueOrDefault("event.subject") : null,
            node.Kind == NodeKinds.Event ? metadata.GetValueOrDefault("event.predicate") : null,
            node.Kind == NodeKinds.Event ? metadata.GetValueOrDefault("event.object") : null,
            evidence,
            sourcePath,
            node.Kind == NodeKinds.Event ? metadata.GetValueOrDefault("event.provenance") : null,
            node.AssertedUtc,
            node.LastVerifiedUtc,
            node.AssertedUtcIsBackfilled,
            supersededByNodeId,
            node.Kind == NodeKinds.Event ? metadata.GetValueOrDefault("salience.tier") : null,
            node.Kind == NodeKinds.Event &&
            metadata.TryGetValue("salience.weight", out var salienceWeightText) &&
            double.TryParse(salienceWeightText, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var salienceWeight)
                ? salienceWeight
                : null,
            node.Kind == NodeKinds.Event ? metadata.GetValueOrDefault("salience.profile") : null);
    }

    public async Task<int> RebuildAsync(ChunkingOptions? options = null, CancellationToken cancellationToken = default)
    {
        var documents = await _vectorStore.ListDocumentsAsync(cancellationToken).ConfigureAwait(false);
        var total = 0;

        foreach (var document in documents)
        {
            if (!File.Exists(document.SourcePath))
            {
                await RemoveDocumentAsync(document.SourcePath, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var text = await File.ReadAllTextAsync(document.SourcePath, cancellationToken).ConfigureAwait(false);
            var result = await IndexAsync(document.SourcePath, text, options ?? ChunkingOptions.Default, cancellationToken, IndexMode.Rebuild).ConfigureAwait(false);
            total += result.ChunkCount;
        }

        await _vectorStore.SetSettingAsync("embedding.provider", _embeddingProvider.Name, cancellationToken).ConfigureAwait(false);
        await _vectorStore.SetSettingAsync("embedding.dimension", _embeddingProvider.Dimension.ToString(), cancellationToken).ConfigureAwait(false);
        return total;
    }

    public Task OptimizeAsync(CancellationToken cancellationToken = default) =>
        _vectorStore.OptimizeAsync(cancellationToken);

    private enum IndexMode
    {
        Stage,
        Rebuild
    }

    private async Task<KbStageResult> IndexAsync(
        string fullPath,
        string text,
        ChunkingOptions options,
        CancellationToken cancellationToken,
        IndexMode mode)
    {
        var contentType = ContentTypes.FromPath(fullPath);
        var contentHash = ComputeHash(text);
        var existing = await _vectorStore.GetDocumentAsync(fullPath, cancellationToken).ConfigureAwait(false);
        var unchanged = existing is not null &&
            string.Equals(existing.ContentHash, contentHash, StringComparison.Ordinal);

        // Unchanged documents are skipped entirely on add. Corpus-wide adds run on
        // a schedule against a shared database; re-embedding and rewriting
        // every document each run is what held the write lock long enough
        // for concurrent commands to collide. The document keeps its state:
        // asserted stays indexed, staged stays awaiting assertion, legacy stays
        // visible and backfillable.
        if (mode == IndexMode.Stage && unchanged)
        {
            var existingChunks = await _vectorStore
                .GetChunksForDocumentAsync(existing!.Id, cancellationToken)
                .ConfigureAwait(false);
            return new KbStageResult(existing, existingChunks.Count, $"unchanged-{existing.State}");
        }

        // A rebuild re-embeds unchanged content in place, preserving state and
        // assertions. Changed content is new content however it arrives, so it
        // stages and withdraws the prior version's assertions.
        var preserve = mode == IndexMode.Rebuild && unchanged;
        var state = preserve ? existing!.State : KbDocumentStates.Staged;
        var stagedReason = preserve
            ? existing!.StagedReason
            : existing is null
                ? "new document awaiting extraction"
                : "document changed; awaiting re-extraction";

        // Chunk and embed before touching the database, so the write
        // transaction below is short and never spans model inference.
        var chunks = _chunkers.Chunk(contentType, text, options);
        var embeddings = chunks.Count == 0
            ? Array.Empty<float[]>()
            : await _embeddingProvider
                .EmbedDocumentsAsync(chunks.Select(c => c.Text).ToList(), cancellationToken)
                .ConfigureAwait(false);

        KbStageResult? result = null;
        await _vectorStore.ExecuteInTransactionAsync(async () =>
        {
            result = await WriteIndexedDocumentAsync(
                fullPath, contentHash, contentType, chunks, embeddings,
                existing, state, stagedReason, preserve, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return result!;
    }

    private async Task<KbStageResult> WriteIndexedDocumentAsync(
        string fullPath,
        string contentHash,
        string contentType,
        IReadOnlyList<TextChunk> chunks,
        IReadOnlyList<float[]> embeddings,
        KbDocument? existing,
        string state,
        string? stagedReason,
        bool preserveAssertions,
        CancellationToken cancellationToken)
    {
        // Capture evidence edges before clearing chunks deletes their chunk nodes,
        // so a preserving rebuild can reattach assertions to the rewritten chunks.
        var preservedEdges = new List<(int Ordinal, long TargetNodeId, string Kind)>();
        if (existing is not null && preserveAssertions)
        {
            var oldChunks = await _vectorStore.GetChunksForDocumentAsync(existing.Id, cancellationToken).ConfigureAwait(false);
            // EmbeddedKbChunk carries no ordinal; chunk nodes are keyed by ordinal.
            var oldChunkNodes = (await _graphStore
                    .GetNodesForChunksAsync(oldChunks.Select(chunk => chunk.Id).ToList(), cancellationToken)
                    .ConfigureAwait(false))
                .Where(node => node.Kind == NodeKinds.Chunk)
                .ToList();
            var ordinalByNodeId = new Dictionary<long, int>();
            foreach (var node in oldChunkNodes)
            {
                var hashIndex = node.Key.LastIndexOf('#');
                if (hashIndex >= 0 && int.TryParse(node.Key[(hashIndex + 1)..], out var ordinal))
                {
                    ordinalByNodeId[node.Id] = ordinal;
                }
            }

            var edges = await _graphStore
                .GetEdgesForNodesAsync(oldChunkNodes.Select(node => node.Id).ToList(), cancellationToken)
                .ConfigureAwait(false);
            foreach (var edge in edges)
            {
                if ((edge.Kind == EdgeKinds.Mentions || edge.Kind == EdgeKinds.Evidence) &&
                    ordinalByNodeId.TryGetValue(edge.SourceNodeId, out var ordinal))
                {
                    preservedEdges.Add((ordinal, edge.TargetNodeId, edge.Kind));
                }
            }
        }

        if (existing is not null && !preserveAssertions)
        {
            // The prior version's assertions are withdrawn in the same transaction
            // that stages the new version: an assertion node is only withdrawn when
            // no other document still asserts it.
            var affected = await _graphStore
                .SupersedeAssertionSourcesForDocumentAsync(existing.Id, DateTimeOffset.UtcNow, cancellationToken)
                .ConfigureAwait(false);
            await WithdrawNodesWithNoLiveSourcesAsync(affected, "source document changed", cancellationToken).ConfigureAwait(false);
        }

        var documentId = await _vectorStore.UpsertDocumentAsync(
            fullPath,
            Path.GetFileName(fullPath),
            contentHash,
            contentType,
            state,
            stagedReason,
            cancellationToken).ConfigureAwait(false);

        await _vectorStore.ClearChunksAsync(documentId, cancellationToken).ConfigureAwait(false);

        var documentNodeId = await _graphStore
            .UpsertNodeAsync(NodeKinds.Document, fullPath, chunkId: null, documentId, cancellationToken)
            .ConfigureAwait(false);

        long? previousNodeId = null;
        var headingNodes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var chunkNodeIdByOrdinal = new Dictionary<int, long>();

        for (var i = 0; i < chunks.Count; i++)
        {
            var chunk = chunks[i];
            var chunkId = await _vectorStore.AddChunkAsync(
                documentId,
                chunk.Ordinal,
                chunk.Text,
                chunk.Heading,
                chunk.TokenCount,
                embeddings[i],
                _embeddingProvider.Name,
                cancellationToken).ConfigureAwait(false);

            var chunkNodeId = await _graphStore
                .UpsertNodeAsync(NodeKinds.Chunk, $"{fullPath}#{chunk.Ordinal}", chunkId, documentId, cancellationToken)
                .ConfigureAwait(false);
            chunkNodeIdByOrdinal[chunk.Ordinal] = chunkNodeId;

            await _graphStore.AddEdgeAsync(documentNodeId, chunkNodeId, EdgeKinds.Contains, 1.0, cancellationToken).ConfigureAwait(false);
            if (previousNodeId is { } previous)
            {
                await _graphStore.AddEdgeAsync(previous, chunkNodeId, EdgeKinds.Child, 1.0, cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(chunk.Heading))
            {
                if (!headingNodes.TryGetValue(chunk.Heading, out var sectionNodeId))
                {
                    sectionNodeId = await _graphStore
                        .UpsertNodeAsync(NodeKinds.Section, $"{fullPath}::{chunk.Heading}", chunkId: null, documentId, cancellationToken)
                        .ConfigureAwait(false);
                    headingNodes[chunk.Heading] = sectionNodeId;
                }

                await _graphStore.AddEdgeAsync(sectionNodeId, chunkNodeId, EdgeKinds.Section, 1.0, cancellationToken).ConfigureAwait(false);
            }

            previousNodeId = chunkNodeId;
        }

        foreach (var (ordinal, targetNodeId, kind) in preservedEdges)
        {
            // Chunking may produce fewer chunks than before; clamp to the last one.
            var targetOrdinal = chunkNodeIdByOrdinal.Count == 0
                ? (int?)null
                : Math.Min(ordinal, chunkNodeIdByOrdinal.Keys.Max());
            if (targetOrdinal is { } clamped &&
                chunkNodeIdByOrdinal.TryGetValue(clamped, out var chunkNodeId))
            {
                await _graphStore.AddEdgeAsync(chunkNodeId, targetNodeId, kind, 1.0, cancellationToken).ConfigureAwait(false);
            }
        }

        var document = await _vectorStore.GetDocumentByIdAsync(documentId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Document {documentId} vanished while staging.");
        return new KbStageResult(document, chunks.Count, preserveAssertions ? $"unchanged-{document.State}" : "staged");
    }

    private async Task<long> AddRelationshipEventAsync(
        long subjectNodeId,
        long objectNodeId,
        KbEntityRelationship relationship,
        long? chunkNodeId,
        string? assertionType,
        CancellationToken cancellationToken,
        KbSalienceValue? salience = null)
    {
        var eventKey = $"event:{subjectNodeId}:{relationship.Predicate}:{objectNodeId}:{ComputeHash(relationship.Evidence)[..16]}";
        var eventNodeId = await _graphStore
            .UpsertNodeAsync(NodeKinds.Event, eventKey, chunkId: null, documentId: null, cancellationToken)
            .ConfigureAwait(false);
        // The event node is the stored form of the relationship assertion, so it carries the stamp.
        await _graphStore.StampNodeAssertionAsync(eventNodeId, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
        await _graphStore.SetNodeMetadataAsync(eventNodeId, "event.predicate", relationship.Predicate, cancellationToken).ConfigureAwait(false);
        await _graphStore.SetNodeMetadataAsync(eventNodeId, "event.evidence", relationship.Evidence, cancellationToken).ConfigureAwait(false);
        await _graphStore.SetNodeMetadataAsync(eventNodeId, "event.provenance", relationship.Provenance, cancellationToken).ConfigureAwait(false);
        await _graphStore.SetNodeMetadataAsync(eventNodeId, "event.subject", relationship.SubjectKey, cancellationToken).ConfigureAwait(false);
        await _graphStore.SetNodeMetadataAsync(eventNodeId, "event.object", relationship.ObjectKey, cancellationToken).ConfigureAwait(false);
        await _graphStore.SetNodeMetadataAsync(eventNodeId, "assertion.confidence",
            relationship.Confidence.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        if (salience is not null)
        {
            // Salience lives on the event record beside predicate and
            // confidence, following the same metadata pattern. No salience
            // block in the manifest means no salience metadata here:
            // consumers read the absence as unclassified (contextual).
            await _graphStore.SetNodeMetadataAsync(eventNodeId, "salience.tier", salience.Tier, cancellationToken).ConfigureAwait(false);
            await _graphStore.SetNodeMetadataAsync(eventNodeId, "salience.weight",
                salience.Weight.ToString(System.Globalization.CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
            await _graphStore.SetNodeMetadataAsync(eventNodeId, "salience.profile", salience.Profile, cancellationToken).ConfigureAwait(false);
            if (salience.OverrideNote is not null)
            {
                await _graphStore.SetNodeMetadataAsync(eventNodeId, "salience.override-note", salience.OverrideNote, cancellationToken).ConfigureAwait(false);
            }
        }

        if (assertionType is not null)
        {
            await _graphStore.SetNodeMetadataAsync(eventNodeId, "assertion.type", assertionType, cancellationToken).ConfigureAwait(false);
            await _graphStore.SetNodeMetadataAsync(eventNodeId, "assertion.origin", "document-assert", cancellationToken).ConfigureAwait(false);
        }

        await ClearWithdrawnMarkersAsync(eventNodeId, cancellationToken).ConfigureAwait(false);
        await _graphStore.AddEdgeAsync(subjectNodeId, eventNodeId, EdgeKinds.Subject, relationship.Confidence, cancellationToken).ConfigureAwait(false);
        await _graphStore.AddEdgeAsync(eventNodeId, objectNodeId, EdgeKinds.Object, relationship.Confidence, cancellationToken).ConfigureAwait(false);
        if (chunkNodeId is { } sourceChunkNodeId)
        {
            await _graphStore.AddEdgeAsync(sourceChunkNodeId, eventNodeId, EdgeKinds.Evidence, 1.0, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _graphStore.AddEdgeAsync(subjectNodeId, objectNodeId, EdgeKinds.AgentAsserted, relationship.Confidence, cancellationToken).ConfigureAwait(false);
        }

        return eventNodeId;
    }

    private async Task<KbNode> RequireEntityAsync(string key, CancellationToken cancellationToken) =>
        await _graphStore.GetNodeAsync(NodeKinds.Entity, key, cancellationToken).ConfigureAwait(false)
        ?? throw new InvalidOperationException($"Entity '{key}' is not a live assertion. Run 'chimpiler kb entities' to list available entity keys.");

    /// <summary>
    /// Best trail score per reached chunk. An entity's degree is its count of
    /// distinct relationship events (subject/object edges), matching how the
    /// eval family measured hub degree on the live graph.
    /// </summary>
    private async Task<IReadOnlyDictionary<long, double>> ScoreTrailsAsync(
        IReadOnlyList<GraphTraversal> traversals,
        IReadOnlyList<KbNode> pathNodes,
        string query,
        CancellationToken cancellationToken)
    {
        var entityNodes = pathNodes
            .Where(node => node.Kind == NodeKinds.Entity)
            .ToDictionary(node => node.Id);
        if (entityNodes.Count == 0)
        {
            return new Dictionary<long, double>();
        }

        // Per-edge predicate factors (build sub-chunk 3): each event node on
        // a trail contributes its stored predicate spelling; canonical
        // spellings boost the trail and provisional spellings weigh it
        // down, per the step (3) eval's surviving shape — a boost, never
        // a filter, so provisional trails still reach their chunks.
        var predicatesByEvent = new Dictionary<long, string?>();
        var salienceWeightsByEvent = new Dictionary<long, double?>();
        foreach (var eventNode in pathNodes.Where(node => node.Kind == NodeKinds.Event))
        {
            var metadata = await _graphStore.GetNodeMetadataAsync(eventNode.Id, cancellationToken).ConfigureAwait(false);
            predicatesByEvent[eventNode.Id] = metadata.GetValueOrDefault("event.predicate");
            // Per-edge salience (build sub-chunk 4): the stored weight when
            // the assert carried a salience block, null (unclassified,
            // scored as contextual) when it did not.
            salienceWeightsByEvent[eventNode.Id] =
                metadata.TryGetValue("salience.weight", out var storedWeight) &&
                double.TryParse(storedWeight, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsedWeight)
                    ? parsedWeight
                    : null;
        }

        var edges = await _graphStore
            .GetEdgesForNodesAsync(entityNodes.Keys.ToList(), cancellationToken)
            .ConfigureAwait(false);
        var eventsByEntity = entityNodes.Keys.ToDictionary(id => id, _ => new HashSet<long>());
        foreach (var edge in edges)
        {
            if (edge.Kind is not (EdgeKinds.Subject or EdgeKinds.Object))
            {
                continue;
            }

            if (eventsByEntity.TryGetValue(edge.SourceNodeId, out var sourceEvents))
            {
                sourceEvents.Add(edge.TargetNodeId);
            }

            if (eventsByEntity.TryGetValue(edge.TargetNodeId, out var targetEvents))
            {
                targetEvents.Add(edge.SourceNodeId);
            }
        }

        var scores = new Dictionary<long, double>();
        foreach (var traversal in traversals)
        {
            var degrees = new List<int>();
            var entityKeys = new List<string>();
            var predicates = new List<string?>();
            var salienceWeights = new List<double?>();
            foreach (var nodeId in traversal.NodeIds)
            {
                if (predicatesByEvent.TryGetValue(nodeId, out var predicate))
                {
                    predicates.Add(predicate);
                }

                if (salienceWeightsByEvent.TryGetValue(nodeId, out var salienceWeight))
                {
                    salienceWeights.Add(salienceWeight);
                }

                if (!entityNodes.TryGetValue(nodeId, out var entity))
                {
                    continue;
                }

                degrees.Add(eventsByEntity[nodeId].Count);
                entityKeys.Add(entity.Key);
            }

            // Two-sided hub handling (2026-12-20 eval): the pass-through
            // penalty applies only when an unnamed hub sits mid-trail. A
            // trail that terminates at a hub entity reaches a destination
            // document — possibly the sole source of the fact — and keeps
            // only its degree downweight, so hub-carried answers are not
            // suppressed below the cutoff by the penalty meant for
            // hub flooding.
            var throughUnnamedHub = GraphTrailScoring.PassesThroughUnnamedHub(degrees, entityKeys, query);

            var score = GraphTrailScoring.ScoreTrail(degrees, throughUnnamedHub, predicates, salienceWeights);
            if (!scores.TryGetValue(traversal.ChunkId, out var best) || score > best)
            {
                scores[traversal.ChunkId] = score;
            }
        }

        return scores;
    }

    private async Task<IReadOnlyDictionary<long, string>> DescribeTrailsAsync(
        IReadOnlyList<GraphTraversal> traversals,
        CancellationToken cancellationToken)
    {
        var nodeIds = traversals.SelectMany(traversal => traversal.NodeIds).Distinct().ToList();
        var nodes = (await _graphStore.GetNodesAsync(nodeIds, cancellationToken).ConfigureAwait(false))
            .ToDictionary(node => node.Id);
        var eventIds = nodes.Values.Where(node => node.Kind == NodeKinds.Event).Select(node => node.Id).ToList();
        var eventEdges = await _graphStore.GetEdgesForNodesAsync(eventIds, cancellationToken).ConfigureAwait(false);
        var edgeNodeIds = eventEdges.SelectMany(edge => new[] { edge.SourceNodeId, edge.TargetNodeId }).Distinct().Except(nodes.Keys).ToList();
        foreach (var node in await _graphStore.GetNodesAsync(edgeNodeIds, cancellationToken).ConfigureAwait(false))
        {
            nodes[node.Id] = node;
        }
        var eventDetails = new Dictionary<long, (string Subject, string Predicate, string Object)>();
        foreach (var eventId in eventIds)
        {
            var metadata = await _graphStore.GetNodeMetadataAsync(eventId, cancellationToken).ConfigureAwait(false);
            var subject = metadata.GetValueOrDefault("event.subject");
            var target = metadata.GetValueOrDefault("event.object");
            if (subject is null || target is null)
            {
                subject = eventEdges
                    .Where(edge => edge.TargetNodeId == eventId && edge.Kind == EdgeKinds.Subject)
                    .Select(edge => nodes.GetValueOrDefault(edge.SourceNodeId)?.Key)
                    .FirstOrDefault(key => key is not null) ?? "unknown";
                target = eventEdges
                    .Where(edge => edge.SourceNodeId == eventId && edge.Kind == EdgeKinds.Object)
                    .Select(edge => nodes.GetValueOrDefault(edge.TargetNodeId)?.Key)
                    .FirstOrDefault(key => key is not null) ?? "unknown";
            }
            eventDetails[eventId] = (
                subject,
                metadata.GetValueOrDefault("event.predicate", "related-to"),
                target);
        }

        return traversals
            .GroupBy(traversal => traversal.ChunkId)
            .ToDictionary(
                group => group.Key,
                group => DescribeTrail(group.OrderBy(traversal => traversal.NodeIds.Count).First().NodeIds, nodes, eventDetails));
    }

    private static string DescribeTrail(
        IReadOnlyList<long> nodeIds,
        IReadOnlyDictionary<long, KbNode> nodes,
        IReadOnlyDictionary<long, (string Subject, string Predicate, string Object)> eventDetails)
    {
        var trail = new System.Text.StringBuilder();
        var lastEntity = (string?)null;
        var nextConnector = " \u2192 ";
        foreach (var nodeId in nodeIds)
        {
            if (!nodes.TryGetValue(nodeId, out var node))
            {
                continue;
            }

            if (node.Kind == NodeKinds.Entity)
            {
                if (!string.Equals(lastEntity, node.Key, StringComparison.Ordinal))
                {
                    if (trail.Length > 0)
                    {
                        trail.Append(nextConnector);
                    }

                    trail.Append(node.Key);
                    lastEntity = node.Key;
                }

                nextConnector = " \u2192 ";
            }
            else if (node.Kind == NodeKinds.Event && eventDetails.TryGetValue(node.Id, out var relationship))
            {
                if (trail.Length == 0 || string.Equals(lastEntity, relationship.Subject, StringComparison.Ordinal))
                {
                    if (trail.Length == 0)
                    {
                        trail.Append(relationship.Subject);
                    }

                    trail.Append(" \u2192 ").Append(relationship.Predicate);
                    trail.Append(" \u2192 ").Append(relationship.Object);
                    lastEntity = relationship.Object;
                }
                else if (string.Equals(lastEntity, relationship.Object, StringComparison.Ordinal))
                {
                    trail.Append(" \u2190 ").Append(relationship.Predicate);
                    trail.Append(" \u2190 ").Append(relationship.Subject);
                    lastEntity = relationship.Subject;
                }
                else
                {
                    trail.Append(" \u2192 ").Append(relationship.Subject);
                    trail.Append(" \u2192 ").Append(relationship.Predicate);
                    trail.Append(" \u2192 ").Append(relationship.Object);
                    lastEntity = relationship.Object;
                }

                nextConnector = " \u2192 ";
            }
        }

        return trail.Length == 0 ? "agent-authored evidence path" : trail.ToString();
    }

    private async Task<EvidenceMatch> FindEvidenceChunkNodeAsync(string sourcePath, string evidence, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var fullPath = Path.GetFullPath(sourcePath);
        var document = await _vectorStore.GetDocumentAsync(fullPath, cancellationToken).ConfigureAwait(false)
            ?? await _vectorStore.GetDocumentAsync(sourcePath, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Source '{fullPath}' is not in the knowledge base. Stage it with 'chimpiler kb add' and complete indexing with 'chimpiler kb assert' before adding graph evidence.");
        return await FindEvidenceChunkNodeAsync(document, evidence, cancellationToken).ConfigureAwait(false);
    }

    private async Task<EvidenceMatch> FindEvidenceChunkNodeAsync(KbDocument document, string evidence, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(evidence);

        var chunks = await _vectorStore.GetChunksForDocumentAsync(document.Id, cancellationToken).ConfigureAwait(false);
        var evidenceChunk = chunks
            .Select(chunk => new { Chunk = chunk, Match = FindEvidenceMatch(chunk.Text, evidence) })
            .FirstOrDefault(candidate => candidate.Match is not null);
        if (evidenceChunk is null)
        {
            var excerpts = string.Join(Environment.NewLine, chunks.Take(3).Select(chunk => $"- {Excerpt(chunk.Text)}"));
            throw new InvalidOperationException(
                $"The supplied evidence was not found in document {document.Id} ('{document.SourcePath}'). " +
                $"Evidence must be quoted from that document; try an exact source span or normalized Markdown text. Candidate excerpts:{Environment.NewLine}{excerpts}");
        }

        var node = (await _graphStore
                .GetNodesForChunksAsync(new[] { evidenceChunk.Chunk.Id }, cancellationToken)
                .ConfigureAwait(false))
            .SingleOrDefault(candidate => candidate.Kind == NodeKinds.Chunk);
        return new EvidenceMatch(
            node ?? throw new InvalidOperationException($"No graph node exists for evidence chunk {evidenceChunk.Chunk.Id}."),
            evidenceChunk.Match!,
            document);
    }

    private static string? FindEvidenceMatch(string source, string evidence)
    {
        var exactIndex = source.IndexOf(evidence, StringComparison.OrdinalIgnoreCase);
        if (exactIndex >= 0)
        {
            return source.Substring(exactIndex, evidence.Length);
        }

        var normalizedEvidence = NormalizeMarkdown(evidence);
        foreach (var paragraph in source.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (NormalizeMarkdown(paragraph).Contains(normalizedEvidence, StringComparison.OrdinalIgnoreCase))
            {
                return paragraph.Trim();
            }
        }

        return null;
    }

    private static string NormalizeMarkdown(string text) =>
        System.Text.RegularExpressions.Regex.Replace(
                System.Text.RegularExpressions.Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1"),
                @"[`*_#]",
                string.Empty)
            .ReplaceLineEndings(" ")
            .Trim();

    private static string Excerpt(string text)
    {
        var singleLine = text.ReplaceLineEndings(" ").Trim();
        return singleLine.Length <= 180 ? singleLine : singleLine[..180] + "\u2026";
    }

    private sealed record EvidenceMatch(KbNode Node, string CanonicalEvidence, KbDocument Document);

    private static string ComputeHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
