namespace Chimpiler.Kb;

/// <summary>
/// Per-instance salience under the <c>joel-durable-bar@1</c> profile, from
/// step (2) of the predicate-vocabulary / hub-handling / salience item and
/// the step (3) eval verdict that durable+contextual is the default
/// traversal threshold. Salience is a property of one relationship
/// instance, never of an entity, and it is a separate axis from
/// confidence: confidence says how sure the evidence makes us, salience
/// says how much the fact should count when a trail is ranked. The
/// profile itself is extractor-side content; the library only carries the
/// tier, weight, and profile id on the event record and validates that a
/// stated weight matches its tier under the named profile (unless the
/// manifest carries an explicit override note explaining the exception).
/// </summary>
public static class KbSalience
{
    /// <summary>The only salience profile this build validates weights against.</summary>
    public const string ProfileId = "joel-durable-bar@1";

    public const string DurableTier = "durable";
    public const string ContextualTier = "contextual";
    public const string ChoreTier = "chore";

    public const double DurableWeight = 1.0;
    public const double ContextualWeight = 0.5;
    public const double ChoreWeight = 0.2;

    /// <summary>
    /// Weight consumers apply to a relationship with no salience block:
    /// absent means unclassified, and unclassified counts as contextual.
    /// </summary>
    public const double UnclassifiedWeight = ContextualWeight;

    /// <summary>The profile weight for a tier, or null when the tier is not part of the profile.</summary>
    public static double? WeightForTier(string? tier) => tier?.Trim().ToLowerInvariant() switch
    {
        DurableTier => DurableWeight,
        ContextualTier => ContextualWeight,
        ChoreTier => ChoreWeight,
        _ => null,
    };

    /// <summary>
    /// The effective traversal weight for a stored salience weight: the
    /// stored weight when one was asserted, the unclassified (contextual)
    /// weight when none was. Chore-tier edges are deprioritized by this
    /// weight in trail scoring, never filtered out.
    /// </summary>
    public static double EffectiveWeight(double? storedWeight) => storedWeight ?? UnclassifiedWeight;

    /// <summary>
    /// Validates one manifest salience block and returns its normalized
    /// stored form. Throws <see cref="InvalidOperationException"/> with a
    /// fixable message on an unknown tier, an unknown profile, or a weight
    /// that does not match its tier under the named profile without an
    /// explicit override note.
    /// </summary>
    public static KbSalienceValue Validate(Models.KbManifestSalience salience, string label)
    {
        ArgumentNullException.ThrowIfNull(salience);

        var tier = salience.Tier?.Trim().ToLowerInvariant();
        var tierWeight = WeightForTier(tier);
        if (tierWeight is null)
        {
            throw new InvalidOperationException(
                $"The {label} salience tier must be 'durable', 'contextual', or 'chore' under profile {ProfileId} " +
                $"(got {(string.IsNullOrWhiteSpace(salience.Tier) ? "nothing" : $"'{salience.Tier}'")}). " +
                "Durable is standing rules, lasting decisions, architecture, compliance/security/money facts, and identity/relationships; " +
                "contextual is project or history state that orients; chore is a completed one-off logistic or transient status.");
        }

        var profile = string.IsNullOrWhiteSpace(salience.Profile) ? ProfileId : salience.Profile.Trim();
        if (!string.Equals(profile, ProfileId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The {label} salience profile must be '{ProfileId}' (got '{salience.Profile}'). " +
                "Weights are only defined under that profile version; a different profile needs its own validation table.");
        }

        var overrideNote = string.IsNullOrWhiteSpace(salience.OverrideNote) ? null : salience.OverrideNote.Trim();
        var weight = salience.Weight ?? tierWeight.Value;
        if (weight is < 0 or > 1)
        {
            throw new InvalidOperationException($"The {label} salience weight must be between 0 and 1.");
        }

        if (Math.Abs(weight - tierWeight.Value) > 1e-9 && overrideNote is null)
        {
            throw new InvalidOperationException(
                $"The {label} salience weight {weight} does not match tier '{tier}' under profile {ProfileId}, " +
                $"which assigns it weight {tierWeight.Value}. Use the tier weight, choose the tier the weight belongs to, " +
                "or carry an explicit salience overrideNote explaining why this instance is an exception.");
        }

        return new KbSalienceValue(tier!, weight, profile, overrideNote);
    }
}

/// <summary>The normalized, validated salience stored on a relationship event record.</summary>
public sealed record KbSalienceValue(
    string Tier,
    double Weight,
    string Profile,
    string? OverrideNote = null);
