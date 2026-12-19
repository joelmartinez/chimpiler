using Chimpiler.Kb.Models;

namespace Chimpiler.Kb;

/// <summary>
/// The assert step of staged indexing, plus assertion-visibility helpers.
/// Staging (<c>kb add</c>) stores chunks invisibly; asserting registers the
/// extractor's entities and relationships atomically and only then is the
/// document indexed. The extractor is the agent: the library validates
/// evidence, classification, confidence, alias collisions, and endpoints, but
/// never infers assertions from prose itself.
/// </summary>
public sealed partial class KnowledgeBase
{
    public async Task<KbAssertResult> AssertDocumentAsync(
        string documentReference,
        KbAssertionManifest manifest,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentReference);
        ArgumentNullException.ThrowIfNull(manifest);

        var document = await ResolveDocumentAsync(documentReference, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                $"Document '{documentReference}' is not in the knowledge base. " +
                "Run 'chimpiler kb staged' or 'chimpiler kb list' to see document ids and source paths.");

        try
        {
            var validated = await ValidateManifestAsync(document, manifest, cancellationToken).ConfigureAwait(false);

            KbAssertResult? result = null;
            await _vectorStore.ExecuteInTransactionAsync(async () =>
            {
                // Re-check inside the write transaction: if the document changed
                // since validation, the evidence was checked against stale content.
                var current = await _vectorStore.GetDocumentByIdAsync(document.Id, cancellationToken).ConfigureAwait(false);
                if (current is null ||
                    !string.Equals(current.ContentHash, document.ContentHash, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Document {document.Id} ({document.SourcePath}) changed while its assertions were being validated. " +
                        "Re-stage it and assert against the current content.");
                }

                var entityNodeIds = new Dictionary<string, long>(StringComparer.Ordinal);
                foreach (var entity in validated.Entities)
                {
                    var nodeId = await RegisterEntityNodeAsync(
                        entity.Manifest.Key.Trim(),
                        entity.Manifest.Kind.Trim(),
                        entity.Manifest.Surface.Trim(),
                        entity.Match,
                        entity.AssertionType,
                        entity.Confidence,
                        origin: "document-assert",
                        cancellationToken).ConfigureAwait(false);
                    entityNodeIds[entity.Manifest.Key.Trim()] = nodeId;
                }

                foreach (var relationship in validated.Relationships)
                {
                    var subjectId = entityNodeIds.TryGetValue(relationship.Manifest.Subject.Trim(), out var manifestSubject)
                        ? manifestSubject
                        : relationship.SubjectNodeId!.Value;
                    var objectId = entityNodeIds.TryGetValue(relationship.Manifest.Object.Trim(), out var manifestObject)
                        ? manifestObject
                        : relationship.ObjectNodeId!.Value;
                    var eventNodeId = await AddRelationshipEventAsync(
                        subjectId,
                        objectId,
                        new KbEntityRelationship(
                            relationship.Manifest.Subject.Trim(),
                            relationship.Manifest.Predicate.Trim(),
                            relationship.Manifest.Object.Trim(),
                            relationship.Match.CanonicalEvidence,
                            document.SourcePath,
                            relationship.Confidence,
                            "agent-asserted"),
                        relationship.Match.Node.Id,
                        relationship.AssertionType,
                        cancellationToken,
                        relationship.Salience).ConfigureAwait(false);
                    await _graphStore.RecordAssertionSourceAsync(
                        eventNodeId, document.Id, document.SourcePath, document.ContentHash, cancellationToken).ConfigureAwait(false);
                }

                var noAssertionsReason = validated.Entities.Count + validated.Relationships.Count == 0
                    ? manifest.NoAssertionsReason!.Trim()
                    : null;
                await _vectorStore.MarkDocumentAssertedAsync(
                    document.Id, DateTimeOffset.UtcNow, noAssertionsReason, cancellationToken).ConfigureAwait(false);
                var asserted = await _vectorStore.GetDocumentByIdAsync(document.Id, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"Document {document.Id} vanished while asserting.");
                result = new KbAssertResult(asserted, validated.Entities.Count, validated.Relationships.Count, noAssertionsReason);
            }, cancellationToken).ConfigureAwait(false);
            return result!;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // The assert rolled back (or never started writing); the document stays
            // in its prior state with the failure recorded for staged recovery.
            try
            {
                await _vectorStore.SetStagedReasonAsync(document.Id, ex.Message, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Recording the reason must never mask the validation failure itself.
            }

            throw;
        }
    }

    private async Task<KbDocument?> ResolveDocumentAsync(string documentReference, CancellationToken cancellationToken)
    {
        if (long.TryParse(documentReference.Trim(), out var documentId))
        {
            var byId = await _vectorStore.GetDocumentByIdAsync(documentId, cancellationToken).ConfigureAwait(false);
            if (byId is not null)
            {
                return byId;
            }
        }

        return await _vectorStore.GetDocumentAsync(Path.GetFullPath(documentReference), cancellationToken).ConfigureAwait(false)
            ?? await _vectorStore.GetDocumentAsync(documentReference, cancellationToken).ConfigureAwait(false);
    }

    private sealed record ValidatedEntity(
        KbManifestEntity Manifest,
        EvidenceMatch Match,
        string AssertionType,
        double Confidence);

    private sealed record ValidatedRelationship(
        KbManifestRelationship Manifest,
        EvidenceMatch Match,
        string AssertionType,
        double Confidence,
        long? SubjectNodeId,
        long? ObjectNodeId,
        KbSalienceValue? Salience = null);

    private sealed record ValidatedManifest(
        IReadOnlyList<ValidatedEntity> Entities,
        IReadOnlyList<ValidatedRelationship> Relationships);

    private async Task<ValidatedManifest> ValidateManifestAsync(
        KbDocument document,
        KbAssertionManifest manifest,
        CancellationToken cancellationToken)
    {
        var entities = manifest.Entities ?? Array.Empty<KbManifestEntity>();
        var relationships = manifest.Relationships ?? Array.Empty<KbManifestRelationship>();

        if (entities.Count + relationships.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(manifest.NoAssertionsReason))
            {
                throw new InvalidOperationException(
                    $"Asserting document {document.Id} ({document.SourcePath}) with zero assertions requires an explicit " +
                    "noAssertionsReason explaining why it genuinely contains no extractable entity or relationship. " +
                    "Uncertainty is not a reason; extract the assertions or leave the document staged.");
            }

            var assertionNodeIds = new List<long>();
            foreach (var kind in new[] { NodeKinds.Entity, NodeKinds.Event })
            {
                assertionNodeIds.AddRange(
                    (await _graphStore.GetNodesByKindAsync(kind, cancellationToken).ConfigureAwait(false))
                    .Select(node => node.Id));
            }

            var liveSources = await _graphStore.GetAssertionSourcesAsync(assertionNodeIds, cancellationToken).ConfigureAwait(false);
            if (liveSources.Any(source =>
                    source.State == KbAssertionSourceStates.Live && source.DocumentId == document.Id))
            {
                throw new InvalidOperationException(
                    $"Document {document.Id} ({document.SourcePath}) already has live assertions, so a zero-assertion " +
                    "manifest contradicts its extraction. Include its entities and relationships in the manifest.");
            }

            return new ValidatedManifest(Array.Empty<ValidatedEntity>(), Array.Empty<ValidatedRelationship>());
        }

        if (!string.IsNullOrWhiteSpace(manifest.NoAssertionsReason))
        {
            throw new InvalidOperationException(
                "The manifest carries assertions and a noAssertionsReason; remove the reason, " +
                "which is only for zero-assertion documents.");
        }

        // Existing entities, for alias/key collision checks and endpoint resolution.
        var existingNodes = await _graphStore.GetNodesByKindAsync(NodeKinds.Entity, cancellationToken).ConfigureAwait(false);
        var existing = new List<(KbNode Node, string Kind, string Surface)>();
        foreach (var node in existingNodes)
        {
            var metadata = await _graphStore.GetNodeMetadataAsync(node.Id, cancellationToken).ConfigureAwait(false);
            existing.Add((
                node,
                metadata.GetValueOrDefault("entity.kind", "unknown"),
                metadata.GetValueOrDefault("entity.surface", KeyNamePart(node.Key))));
        }

        var validatedEntities = new List<ValidatedEntity>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entity in entities)
        {
            var label = string.IsNullOrWhiteSpace(entity.Key) ? "(missing key)" : $"'{entity.Key.Trim()}'";
            RequireManifestText(entity.Key, $"entity {label} key");
            RequireManifestText(entity.Kind, $"entity {label} kind");
            RequireManifestText(entity.Surface, $"entity {label} surface");
            RequireManifestText(entity.Evidence, $"entity {label} evidence");
            var key = entity.Key.Trim();
            if (!seenKeys.Add(key))
            {
                throw new InvalidOperationException(
                    $"The manifest lists entity '{key}' more than once. List each entity once; " +
                    "combine its evidence into a single entry.");
            }

            var (assertionType, confidence) = ValidateAssertionClassification(
                entity.AssertionType, entity.Confidence, $"entity '{key}'");

            // Alias/key normalization collisions are rejected with a suggestion,
            // never silently stored as a duplicate entity.
            foreach (var other in validatedEntities)
            {
                var otherKey = other.Manifest.Key.Trim();
                if (NormalizeKey(otherKey) == NormalizeKey(key) ||
                    (NormalizeSurface(other.Manifest.Surface) == NormalizeSurface(entity.Surface) &&
                     string.Equals(other.Manifest.Kind.Trim(), entity.Kind.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException(
                        $"Entity '{key}' collides with manifest entity '{otherKey}' after alias/key normalization. " +
                        $"If they are the same entity, keep only '{otherKey}'; if they are distinct, " +
                        "give them clearly different keys and surfaces.");
                }
            }

            foreach (var (node, kind, surface) in existing)
            {
                if (string.Equals(node.Key, key, StringComparison.Ordinal))
                {
                    if (!string.Equals(kind, entity.Kind.Trim(), StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(kind, "unknown", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Entity '{key}' is already registered with kind '{kind}', not '{entity.Kind.Trim()}'. " +
                            $"Use kind '{kind}' if it is the same entity, or choose a different key for a different entity.");
                    }

                    continue;
                }

                if (NormalizeKey(node.Key) == NormalizeKey(key))
                {
                    throw new InvalidOperationException(
                        $"Entity key '{key}' collides with existing entity '{node.Key}' after alias/key normalization. " +
                        $"Use the existing key '{node.Key}' if it is the same entity; never register a silent duplicate.");
                }

                if (NormalizeSurface(surface) == NormalizeSurface(entity.Surface) &&
                    string.Equals(kind, entity.Kind.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Entity '{key}' has surface '{entity.Surface.Trim()}', which already belongs to existing entity '{node.Key}'. " +
                        $"Use '{node.Key}' if it is the same entity (an alias resolves to the existing key), " +
                        "or qualify the key and surface if it is genuinely a different entity.");
                }
            }

            var match = await FindEvidenceChunkNodeAsync(document, entity.Evidence, cancellationToken).ConfigureAwait(false);
            validatedEntities.Add(new ValidatedEntity(entity, match, assertionType, confidence));
        }

        var manifestKeys = validatedEntities.Select(entity => entity.Manifest.Key.Trim()).ToHashSet(StringComparer.Ordinal);
        var validatedRelationships = new List<ValidatedRelationship>();
        var seenRelationships = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relationship in relationships)
        {
            RequireManifestText(relationship.Subject, "relationship subject");
            RequireManifestText(relationship.Predicate, "relationship predicate");
            RequireManifestText(relationship.Object, "relationship object");
            RequireManifestText(relationship.Evidence, "relationship evidence");
            var label = $"relationship '{relationship.Subject.Trim()}' {relationship.Predicate.Trim()} '{relationship.Object.Trim()}'";
            var (assertionType, confidence) = ValidateAssertionClassification(
                relationship.AssertionType, relationship.Confidence, label);
            // Salience is optional (absent = unclassified, treated as
            // contextual by consumers) and a separate axis from confidence:
            // it is validated on its own rules, never derived from the
            // confidence above.
            var salience = relationship.Salience is null
                ? null
                : KbSalience.Validate(relationship.Salience, label);
            var subjectNodeId = await ResolveEndpointAsync(
                relationship.Subject.Trim(), manifestKeys, existing, label, cancellationToken).ConfigureAwait(false);
            var objectNodeId = await ResolveEndpointAsync(
                relationship.Object.Trim(), manifestKeys, existing, label, cancellationToken).ConfigureAwait(false);
            var match = await FindEvidenceChunkNodeAsync(document, relationship.Evidence, cancellationToken).ConfigureAwait(false);

            var identity = string.Join("\n",
                relationship.Subject.Trim(), relationship.Predicate.Trim(), relationship.Object.Trim(), match.CanonicalEvidence);
            if (!seenRelationships.Add(identity))
            {
                continue;
            }

            validatedRelationships.Add(new ValidatedRelationship(
                relationship, match, assertionType, confidence, subjectNodeId, objectNodeId, salience));
        }

        return new ValidatedManifest(validatedEntities, validatedRelationships);
    }

    private async Task<long?> ResolveEndpointAsync(
        string key,
        HashSet<string> manifestKeys,
        List<(KbNode Node, string Kind, string Surface)> existing,
        string label,
        CancellationToken cancellationToken)
    {
        if (manifestKeys.Contains(key))
        {
            return null;
        }

        var exact = existing.FirstOrDefault(candidate => string.Equals(candidate.Node.Key, key, StringComparison.Ordinal));
        if (exact.Node is not null)
        {
            var invisible = await GetInvisibleAssertionIdsAsync(new[] { exact.Node.Id }, cancellationToken).ConfigureAwait(false);
            if (invisible.Contains(exact.Node.Id))
            {
                throw new InvalidOperationException(
                    $"The {label} references entity '{key}', which is not a live assertion (its source is staged or superseded). " +
                    "Include the entity in this manifest with evidence from this document, or assert its source document first.");
            }

            return exact.Node.Id;
        }

        var normalized = existing.FirstOrDefault(candidate => NormalizeKey(candidate.Node.Key) == NormalizeKey(key));
        if (normalized.Node is not null)
        {
            throw new InvalidOperationException(
                $"The {label} references '{key}', which collides with existing entity '{normalized.Node.Key}' after alias/key normalization. " +
                $"Use the exact existing key '{normalized.Node.Key}'.");
        }

        var manifestNormalized = manifestKeys.FirstOrDefault(candidate => NormalizeKey(candidate) == NormalizeKey(key));
        if (manifestNormalized is not null)
        {
            throw new InvalidOperationException(
                $"The {label} references '{key}', which collides with manifest entity '{manifestNormalized}' after alias/key normalization. " +
                $"Use the exact manifest key '{manifestNormalized}'.");
        }

        throw new InvalidOperationException(
            $"The {label} references entity '{key}', which is neither in the manifest nor a registered live entity. " +
            "Add the entity to the manifest with evidence from this document, or register it from an asserted source first.");
    }

    private static void RequireManifestText(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"The manifest is missing the {label}. Every assertion needs it.");
        }
    }

    private static (string AssertionType, double Confidence) ValidateAssertionClassification(
        string? assertionType,
        double? confidence,
        string label)
    {
        var normalized = assertionType?.Trim().ToLowerInvariant();
        if (normalized is not (KbAssertionTypes.Stated or KbAssertionTypes.Inferred))
        {
            throw new InvalidOperationException(
                $"The {label} must declare assertionType 'stated' or 'inferred' " +
                $"(got {(string.IsNullOrWhiteSpace(assertionType) ? "nothing" : $"'{assertionType}'")}). " +
                "Stated means the source says it; inferred means the source supports a conclusion it does not state.");
        }

        if (confidence is < 0 or > 1)
        {
            throw new InvalidOperationException($"The {label} confidence must be between 0 and 1.");
        }

        if (normalized == KbAssertionTypes.Inferred)
        {
            if (confidence is null)
            {
                throw new InvalidOperationException(
                    $"The {label} is inferred, so it must carry an explicit confidence of at most {KbAssertionTypes.MaxInferredConfidence}.");
            }

            if (confidence.Value > KbAssertionTypes.MaxInferredConfidence)
            {
                throw new InvalidOperationException(
                    $"The {label} is inferred with confidence {confidence.Value}, above the inferred cap of " +
                    $"{KbAssertionTypes.MaxInferredConfidence}. Lower the confidence, or classify it stated only if the source actually says it.");
            }
        }

        return (normalized, confidence ?? 1.0);
    }

    /// <summary>Key normalization for collision detection: case, separators, and punctuation do not make a new entity.</summary>
    private static string NormalizeKey(string key) => NormalizeSurface(key.Replace(':', ' '));

    private static string NormalizeSurface(string surface)
    {
        var lowered = surface.Trim().ToLowerInvariant()
            .Replace('-', ' ')
            .Replace('_', ' ');
        var kept = lowered.Where(character => char.IsLetterOrDigit(character) || char.IsWhiteSpace(character));
        return string.Join(' ', new string(kept.ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string KeyNamePart(string key)
    {
        var colon = key.IndexOf(':');
        return colon >= 0 && colon + 1 < key.Length ? key[(colon + 1)..] : key;
    }

    /// <summary>
    /// Assertion nodes that must not surface: withdrawn after their source changed
    /// or was removed, or left with provenance rows but no live source in a visible
    /// (legacy or asserted) document. Assertions with no provenance rows at all are
    /// legacy orphans and stay visible.
    /// </summary>
    private async Task<HashSet<long>> GetInvisibleAssertionIdsAsync(
        IReadOnlyCollection<long> nodeIds,
        CancellationToken cancellationToken)
    {
        var invisible = new HashSet<long>();
        if (nodeIds.Count == 0)
        {
            return invisible;
        }

        var sources = await _graphStore.GetAssertionSourcesAsync(nodeIds, cancellationToken).ConfigureAwait(false);
        var sourcesByNode = sources.GroupBy(source => source.NodeId)
            .ToDictionary(group => group.Key, group => group.ToList());
        Dictionary<long, string>? documentStates = null;
        if (sources.Any(source => source.State == KbAssertionSourceStates.Live && source.DocumentId is not null))
        {
            documentStates = (await _vectorStore.ListDocumentsAsync(cancellationToken).ConfigureAwait(false))
                .ToDictionary(document => document.Id, document => document.State);
        }

        foreach (var nodeId in nodeIds.Distinct())
        {
            var metadata = await _graphStore.GetNodeMetadataAsync(nodeId, cancellationToken).ConfigureAwait(false);
            if (metadata.ContainsKey("withdrawn-utc"))
            {
                invisible.Add(nodeId);
                continue;
            }

            if (!sourcesByNode.TryGetValue(nodeId, out var nodeSources) || nodeSources.Count == 0)
            {
                continue;
            }

            var hasLiveVisibleSource = nodeSources.Any(source =>
                source.State == KbAssertionSourceStates.Live &&
                source.DocumentId is { } documentId &&
                documentStates is not null &&
                documentStates.TryGetValue(documentId, out var state) &&
                state != KbDocumentStates.Staged);
            if (!hasLiveVisibleSource)
            {
                invisible.Add(nodeId);
            }
        }

        return invisible;
    }

    /// <summary>Withdraws assertions left with no live source; shared assertions stay live through their other sources.</summary>
    private async Task WithdrawNodesWithNoLiveSourcesAsync(
        IReadOnlyList<long> nodeIds,
        string reason,
        CancellationToken cancellationToken)
    {
        if (nodeIds.Count == 0)
        {
            return;
        }

        var sources = await _graphStore.GetAssertionSourcesAsync(nodeIds, cancellationToken).ConfigureAwait(false);
        var liveNodeIds = sources
            .Where(source => source.State == KbAssertionSourceStates.Live)
            .Select(source => source.NodeId)
            .ToHashSet();
        foreach (var nodeId in nodeIds.Distinct())
        {
            if (liveNodeIds.Contains(nodeId))
            {
                continue;
            }

            await _graphStore.SetNodeMetadataAsync(
                nodeId, "withdrawn-utc", DateTimeOffset.UtcNow.ToString("O"), cancellationToken).ConfigureAwait(false);
            await _graphStore.SetNodeMetadataAsync(nodeId, "withdrawn-reason", reason, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Re-asserting an assertion revives it: withdrawn and superseded markers clear.</summary>
    private async Task ClearWithdrawnMarkersAsync(long nodeId, CancellationToken cancellationToken)
    {
        foreach (var key in new[] { "withdrawn-utc", "withdrawn-reason", "superseded-by-node-id", "superseded-utc" })
        {
            await _graphStore.DeleteNodeMetadataAsync(nodeId, key, cancellationToken).ConfigureAwait(false);
        }
    }
}
