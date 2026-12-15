namespace Chimpiler.Kb.Models;

/// <summary>
/// One assertion held by the knowledge base, in the form a verifier works with: the stored
/// graph node (an entity node for a registered mention, an event node for a registered
/// relationship) together with the evidence and provenance recorded for it, so the assertion
/// can be re-checked against its source without a separate lookup.
/// <para>
/// <see cref="SubjectKey"/>, <see cref="Predicate"/>, and <see cref="ObjectKey"/> are set for
/// relationship (event) assertions and null for entity (mention) assertions.
/// <see cref="Evidence"/> is the recorded evidence text for a relationship, and the text of
/// the source chunk that mentions the entity for a mention. <see cref="Provenance"/> is the
/// recorded provenance for a relationship; mentions carry no provenance and leave it null.
/// </para>
/// <para>
/// <see cref="SupersededByNodeId"/> is set when a newer assertion has replaced this one
/// through <see cref="Chimpiler.Kb.Abstractions.IKnowledgeBase.SupersedeAssertionAsync"/>:
/// the replacement stays the live assertion, and this one is kept as history.
/// </para>
/// </summary>
public sealed record KbAssertion(
    long NodeId,
    string Kind,
    string Key,
    string? SubjectKey,
    string? Predicate,
    string? ObjectKey,
    string? Evidence,
    string? SourcePath,
    string? Provenance,
    DateTimeOffset? AssertedUtc,
    DateTimeOffset? LastVerifiedUtc,
    bool AssertedUtcIsBackfilled = false,
    long? SupersededByNodeId = null)
{
    /// <summary>
    /// When the assertion was last known good: the last verification time, falling back to
    /// the assertion time for a row that has never been re-verified after registration.
    /// </summary>
    public DateTimeOffset? EffectiveVerifiedUtc => LastVerifiedUtc ?? AssertedUtc;
}
