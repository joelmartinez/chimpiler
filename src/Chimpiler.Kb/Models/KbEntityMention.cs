namespace Chimpiler.Kb.Models;

/// <summary>
/// A locally extracted entity mention with its normalized graph key.
/// <para>
/// <see cref="AssertedUtc"/> and <see cref="LastVerifiedUtc"/> are freshness stamps owned by
/// the knowledge base: they are stamped automatically when the mention is registered, so any
/// value a caller supplies here is ignored on registration. They exist on this record so a
/// stamped assertion can be carried or inspected without a separate type.
/// <see cref="LastVerifiedUtc"/> starts equal to <see cref="AssertedUtc"/>: registration checks
/// the mention against its evidence, so the assertion is verified at the moment it is asserted.
/// </para>
/// </summary>
public sealed record KbEntityMention(
    string Kind,
    string Surface,
    string Key,
    DateTimeOffset? AssertedUtc = null,
    DateTimeOffset? LastVerifiedUtc = null);
