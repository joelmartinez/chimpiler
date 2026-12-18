namespace Chimpiler.Kb.Models;

/// <summary>
/// Document lifecycle states for staged indexing. A document is only
/// successfully indexed once extraction has been asserted for it:
/// <see cref="Staged"/> documents are chunked and embedded but invisible to
/// retrieval, <see cref="Asserted"/> documents completed the assert step, and
/// <see cref="Legacy"/> documents predate staged indexing and stay visible
/// until they change (then they stage like any other document) or are
/// backfilled through the assert step.
/// </summary>
public static class KbDocumentStates
{
    public const string Legacy = "legacy";
    public const string Staged = "staged";
    public const string Asserted = "asserted";
}

/// <summary>How an assertion relates to its evidence: the source says it, or supports a conclusion it does not state.</summary>
public static class KbAssertionTypes
{
    public const string Stated = "stated";
    public const string Inferred = "inferred";

    /// <summary>Highest confidence an inferred assertion may carry; inference is never near-certain.</summary>
    public const double MaxInferredConfidence = 0.7;
}

/// <summary>
/// One entity extracted from a document, as supplied to the assert step.
/// <see cref="Evidence"/> must appear in the document being asserted (verbatim
/// or as a normalized Markdown equivalent). <see cref="AssertionType"/> is
/// required and must be <c>stated</c> or <c>inferred</c>; inferred assertions
/// must carry a <see cref="Confidence"/> of at most
/// <see cref="KbAssertionTypes.MaxInferredConfidence"/>.
/// </summary>
public sealed record KbManifestEntity(
    string Key,
    string Kind,
    string Surface,
    string Evidence,
    string? AssertionType,
    double? Confidence = null);

/// <summary>
/// The optional per-relationship salience block of a manifest: how much
/// this one relationship instance should count when graph trails are
/// ranked, under a named salience profile. <see cref="Weight"/> must match
/// <see cref="Tier"/> under the named profile (see
/// <see cref="KbSalience"/>), unless <see cref="OverrideNote"/> carries an
/// explicit reason for the exception. Salience and confidence are separate
/// axes; neither is derived from the other. Entities never carry salience.
/// </summary>
public sealed record KbManifestSalience(
    string? Tier,
    double? Weight = null,
    string? Profile = null,
    string? OverrideNote = null);

/// <summary>
/// One relationship extracted from a document, as supplied to the assert step.
/// Both endpoints must be entities in the same manifest or already-registered
/// live entities. Evidence and assertion-type rules match
/// <see cref="KbManifestEntity"/>. <see cref="Salience"/> is optional:
/// absent means unclassified, which consumers treat as contextual
/// (weight <see cref="KbSalience.UnclassifiedWeight"/>).
/// </summary>
public sealed record KbManifestRelationship(
    string Subject,
    string Predicate,
    string Object,
    string Evidence,
    string? AssertionType,
    double? Confidence = null,
    KbManifestSalience? Salience = null);

/// <summary>
/// The extraction result for one document: every entity and relationship the
/// extractor found, each with exact evidence. A manifest with zero assertions
/// is only accepted with an explicit <see cref="NoAssertionsReason"/> stating
/// why the document genuinely contains nothing extractable.
/// </summary>
public sealed record KbAssertionManifest(
    IReadOnlyList<KbManifestEntity> Entities,
    IReadOnlyList<KbManifestRelationship> Relationships,
    string? NoAssertionsReason = null)
{
    public static KbAssertionManifest Empty(string noAssertionsReason) =>
        new(Array.Empty<KbManifestEntity>(), Array.Empty<KbManifestRelationship>(), noAssertionsReason);
}

/// <summary>
/// Provenance linking an assertion node (entity or relationship event) to a
/// document version that asserted it. Rows survive chunk deletion, so when a
/// document changes its prior assertions can be withdrawn even though their
/// evidence chunks are gone. A source is <c>live</c> while its document
/// version stands and <c>superseded</c> once that version is replaced or
/// removed.
/// </summary>
public sealed record KbAssertionSource(
    long NodeId,
    long? DocumentId,
    string SourcePath,
    string ContentHash,
    string State,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? SupersededUtc = null);

/// <summary>States of an <see cref="KbAssertionSource"/>.</summary>
public static class KbAssertionSourceStates
{
    public const string Live = "live";
    public const string Superseded = "superseded";
}

/// <summary>
/// Outcome of staging a document: the stored document, its chunk count, and
/// what happened (<c>staged</c>, <c>unchanged-asserted</c>,
/// <c>unchanged-staged</c>, or <c>unchanged-legacy</c>). Staging is not
/// indexing success; only the assert step completes indexing.
/// </summary>
public sealed record KbStageResult(KbDocument Document, int ChunkCount, string Outcome)
{
    public bool IsStaged => Document.State == KbDocumentStates.Staged;
}

/// <summary>Outcome of a successful assert: the document is now asserted and visible.</summary>
public sealed record KbAssertResult(
    KbDocument Document,
    int EntityCount,
    int RelationshipCount,
    string? NoAssertionsReason = null);

/// <summary>Document counts by lifecycle state, for staged/backfill progress reporting.</summary>
public sealed record KbIndexingStatus(int LegacyCount, int StagedCount, int AssertedCount)
{
    public int TotalCount => LegacyCount + StagedCount + AssertedCount;
}
