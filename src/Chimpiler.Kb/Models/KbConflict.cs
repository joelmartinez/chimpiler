namespace Chimpiler.Kb.Models;

/// <summary>
/// A pair of live relationship assertions that disagree: they share the same subject and
/// the same single-valued canonical predicate (see <see cref="CanonicalPredicates"/>)
/// but name different objects. Multi-valued predicates and unmapped spellings never
/// produce a conflict — one subject can direct, use, or approve many things without
/// contradiction. Both assertions stay stored and live — a
/// conflict is data for a verifier to settle (by checking the evidence, and superseding
/// the loser if one is wrong), never an error and never a reason to drop either claim.
/// <para>
/// <see cref="First"/> and <see cref="Second"/> are the two assertions in node-id order,
/// each in its verifier-facing form (evidence and provenance attached), so the pair can
/// be re-checked against its sources without a separate lookup.
/// </para>
/// </summary>
public sealed record KbConflict(
    KbAssertion First,
    KbAssertion Second)
{
    /// <summary>The subject both assertions make their claim about.</summary>
    public string? SubjectKey => First.SubjectKey;

    /// <summary>The predicate both assertions claim, with different objects.</summary>
    public string? Predicate => First.Predicate;
}
