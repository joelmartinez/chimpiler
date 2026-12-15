namespace Chimpiler.Kb.Models;

/// <summary>
/// A typed relationship supported by source text or supplied by an agent harness.
/// <para>
/// <see cref="AssertedUtc"/> and <see cref="LastVerifiedUtc"/> are freshness stamps owned by
/// the knowledge base: they are stamped automatically when the relationship is registered
/// (on the event node the relationship produces), so any value a caller supplies here is
/// ignored on registration. <see cref="LastVerifiedUtc"/> starts equal to
/// <see cref="AssertedUtc"/>: registration checks the relationship against its evidence, so
/// the assertion is verified at the moment it is asserted.
/// </para>
/// </summary>
public sealed record KbEntityRelationship(
    string SubjectKey,
    string Predicate,
    string ObjectKey,
    string Evidence,
    string SourcePath,
    double Confidence = 1.0,
    string Provenance = "agent-asserted",
    DateTimeOffset? AssertedUtc = null,
    DateTimeOffset? LastVerifiedUtc = null);
