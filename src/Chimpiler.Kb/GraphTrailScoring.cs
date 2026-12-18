namespace Chimpiler.Kb;

/// <summary>
/// Scoring for graph-search trails, from the 2026-12-18 eval family
/// (step (3) of the predicate-vocabulary / hub-handling / salience item).
/// The eval found that flat neighbour scoring lets a high-degree hub flood
/// every result: degree downweighting improved every gold trail's rank, and
/// hub marking with a mandatory explicit-query override gave the best ranks
/// on hub-flooded queries. Canonical-predicate boosting, conflicts gating,
/// and salience storage ship as separate sub-chunks; this type carries only
/// the downweighting and hub mechanisms the eval earned.
/// </summary>
public static class GraphTrailScoring
{
    /// <summary>Relationship degree at or above which an entity counts as a hub.</summary>
    public const int HubDegreeThreshold = 100;

    /// <summary>Multiplier applied to a trail that passes through a hub the query does not name.</summary>
    public const double HubPenaltyFactor = 0.05;

    /// <summary>
    /// Per-entity downweight: 1 / (1 + log2(degree + 1)). A degree-0 entity
    /// counts at full weight; the single live hub (degree 484 at eval time)
    /// counts at about a tenth.
    /// </summary>
    public static double Downweight(int degree)
    {
        if (degree < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(degree));
        }

        return 1.0 / (1.0 + Math.Log2(degree + 1.0));
    }

    /// <summary>True when the entity's relationship degree reaches the hub threshold.</summary>
    public static bool IsHub(int degree) => degree >= HubDegreeThreshold;

    /// <summary>
    /// True when the query names the entity: the full name after the key's
    /// kind prefix appears in the query, or any name token of three or more
    /// characters appears as a word in it. This is the mandatory override
    /// from the eval — without it, hub marking kept none of the hub's own
    /// directed edges, so a question genuinely about the hub returned nothing.
    /// </summary>
    public static bool QueryNamesEntity(string query, string entityKey)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(entityKey))
        {
            return false;
        }

        var name = entityKey.Split(':', 2).Last().Trim().ToLowerInvariant();
        var text = query.ToLowerInvariant();
        if (name.Length > 0 && text.Contains(name, StringComparison.Ordinal))
        {
            return true;
        }

        var words = new HashSet<string>(
            text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(word => word.Trim('.', ',', '?', '!', ';', ':', '"', '\'')),
            StringComparer.Ordinal);
        return name
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(token => token.Length >= 3 && words.Contains(token));
    }

    /// <summary>
    /// Scores one trail as the geometric mean of its entities' downweights,
    /// multiplied by <see cref="HubPenaltyFactor"/> when the trail passes
    /// through a hub the query does not name. A trail with no entities
    /// scores at full weight.
    /// </summary>
    public static double ScoreTrail(IReadOnlyList<int> entityDegrees, bool passesThroughUnnamedHub)
    {
        if (entityDegrees.Count == 0)
        {
            return passesThroughUnnamedHub ? HubPenaltyFactor : 1.0;
        }

        var logSum = entityDegrees.Sum(degree => Math.Log(Downweight(degree)));
        var score = Math.Exp(logSum / entityDegrees.Count);
        return passesThroughUnnamedHub ? score * HubPenaltyFactor : score;
    }
}
