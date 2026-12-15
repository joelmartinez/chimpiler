using Chimpiler.Kb.Models;

namespace Chimpiler.Kb.Abstractions;

/// <summary>Stores the lightweight knowledge graph and supports in-memory traversal.</summary>
public interface IGraphStore
{
    Task<long> UpsertNodeAsync(string kind, string key, long? chunkId, long? documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stamps an assertion node (entity or event) at registration time. The first stamp sets
    /// AssertedUtc and LastVerifiedUtc to <paramref name="assertedUtc"/>; re-registering an
    /// already asserted node keeps its original AssertedUtc and advances LastVerifiedUtc.
    /// A node whose AssertedUtc was backfilled by a schema migration is treated as not yet
    /// truly asserted: stamping replaces the estimate and clears the backfill marker.
    /// </summary>
    Task StampNodeAssertionAsync(long nodeId, DateTimeOffset assertedUtc, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-stamps only LastVerifiedUtc on an assertion node, leaving AssertedUtc untouched.
    /// Returns false when the node carries no assertion stamp (it is not an assertion).
    /// </summary>
    Task<bool> VerifyNodeAssertionAsync(long nodeId, DateTimeOffset verifiedUtc, CancellationToken cancellationToken = default);

    Task AddEdgeAsync(long sourceNodeId, long targetNodeId, string kind, double weight = 1.0, CancellationToken cancellationToken = default);

    Task SetNodeMetadataAsync(long nodeId, string key, string value, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, string>> GetNodeMetadataAsync(long nodeId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KbNode>> GetNodesForChunksAsync(IReadOnlyCollection<long> chunkIds, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KbNode>> GetNodesAsync(IReadOnlyCollection<long> nodeIds, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<KbEdge>> GetEdgesForNodesAsync(IReadOnlyCollection<long> nodeIds, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<KbNode>> GetNodesByKindAsync(string kind, CancellationToken cancellationToken = default);

    Task<KbNode?> GetNodeAsync(string kind, string key, CancellationToken cancellationToken = default);

    /// <summary>Expands outward through allowed edges, retaining a path for every reached chunk.</summary>
    Task<IReadOnlyList<GraphTraversal>> TraverseAsync(IReadOnlyCollection<long> nodeIds, int depth, IReadOnlyCollection<string> edgeKinds, CancellationToken cancellationToken = default);

    Task ClearAsync(CancellationToken cancellationToken = default);
}
