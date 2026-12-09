namespace Chimpiler.Kb.Models;

/// <summary>Kinds of change reported by the change feed.</summary>
public static class KbChangeKinds
{
    /// <summary>A document was added or updated (its stored update time moved).</summary>
    public const string DocumentChanged = "document-changed";

    /// <summary>An assertion was registered.</summary>
    public const string AssertionAdded = "assertion-added";

    /// <summary>An assertion was re-checked against its evidence after registration.</summary>
    public const string AssertionVerified = "assertion-verified";

    /// <summary>An assertion was replaced by a newer assertion and kept as history.</summary>
    public const string AssertionSuperseded = "assertion-superseded";
}

/// <summary>
/// One entry in the change feed returned by
/// <see cref="Chimpiler.Kb.Abstractions.IKnowledgeBase.ListChangesSinceAsync"/>: what
/// changed, when, and the changed thing itself, so a consumer can sync incrementally
/// from a watermark instead of re-scanning the whole knowledge base.
/// <para>
/// Exactly one of <see cref="Document"/> and <see cref="Assertion"/> is set, matching
/// <see cref="Kind"/>: document kinds carry the document, assertion kinds carry the
/// assertion in its verifier-facing form (evidence and provenance attached). A single
/// assertion can appear more than once in one feed — for example added and later
/// superseded after the watermark — because the feed reports changes, not current state.
/// </para>
/// </summary>
public sealed record KbChange(
    string Kind,
    DateTimeOffset ChangedUtc,
    KbDocument? Document = null,
    KbAssertion? Assertion = null);
