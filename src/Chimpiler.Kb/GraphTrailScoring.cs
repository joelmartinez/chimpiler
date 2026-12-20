namespace Chimpiler.Kb;

/// <summary>
/// Scoring for graph-search trails, from the 2026-12-18 eval family
/// (step (3) of the predicate-vocabulary / hub-handling / salience item).
/// The eval found that flat neighbour scoring lets a high-degree hub flood
/// every result: degree downweighting improved every gold trail's rank, and
/// hub marking with a mandatory explicit-query override gave the best ranks
/// on hub-flooded queries. The eval rejected canonical-predicate traversal
/// as a hard filter (two gold trails ride on tail spellings), so canonical
/// mapping ships here as a per-edge boost and provisional (unmapped)
/// spellings stay traversable at a lower per-edge weight — never excluded.
/// Salience (build sub-chunk 4) rides the same shape: each edge contributes
/// its stored salience weight, so durable (1.0) and contextual (0.5) edges
/// form the default traversal band and chore edges (0.2) are deprioritized
/// but still positive — a trail is never dropped for its salience, and an
/// explicit query reaches chore facts exactly as before, because the
/// weight only scales the score.
/// </summary>
public static class GraphTrailScoring
{
    /// <summary>Relationship degree at or above which an entity counts as a hub.</summary>
    public const int HubDegreeThreshold = 100;

    /// <summary>Multiplier applied to a trail that passes through a hub the query does not name.</summary>
    public const double HubPenaltyFactor = 0.05;

    /// <summary>
    /// Per-edge factor for a relationship whose predicate resolves to a
    /// canonical predicate. The step (3) eval's one canonical-mapped gold
    /// trail jumped to rank 8 under predicate-aware scoring, the best
    /// single-mechanism result in the family — as a boost, not a filter.
    /// </summary>
    public const double CanonicalPredicateBoostFactor = 1.25;

    /// <summary>
    /// Per-edge factor for a relationship whose predicate resolves to no
    /// canonical predicate (a provisional spelling). Provisional edges stay
    /// traversable — two of the eval's four gold trails ride on them — but
    /// count for less than a canonical edge until a promotion pass maps
    /// their spelling.
    /// </summary>
    public const double ProvisionalPredicateFactor = 0.5;

    /// <summary>
    /// The per-edge predicate factor for one relationship: the canonical
    /// boost when the spelling resolves through
    /// <see cref="CanonicalPredicates"/>, the provisional weight when it
    /// does not (including a missing predicate).
    /// </summary>
    public static double PredicateFactor(string? predicate) =>
        CanonicalPredicates.Resolve(predicate) is not null
            ? CanonicalPredicateBoostFactor
            : ProvisionalPredicateFactor;

    /// <summary>
    /// The per-edge salience factor for one relationship: its stored
    /// salience weight under <see cref="KbSalience"/>, or the unclassified
    /// (contextual) weight when the relationship carries no salience.
    /// </summary>
    public static double SalienceFactor(double? storedSalienceWeight) =>
        KbSalience.EffectiveWeight(storedSalienceWeight);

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
    /// True when a trail passes THROUGH a hub the query does not name —
    /// the hub appears on the trail with at least one more entity after
    /// it, so the trail only crosses the hub on its way somewhere else.
    /// A hub that is the trail's terminal entity is a destination, not a
    /// pass-through: the 2026-12-20 weekly eval showed the other side of
    /// hub suppression, where degree downweighting plus this penalty
    /// pushed sole-source hub documents (corpus/xaius-trialpilot.md, the
    /// only carrier of the ChronicleBio/UT Austin and Stripe Atlas facts)
    /// below the graph cutoff and graph search regressed 6/8 to 5/8.
    /// Trails that end at an unnamed hub keep their degree downweight —
    /// hubs still count less per edge — but not the pass-through penalty.
    /// </summary>
    public static bool PassesThroughUnnamedHub(
        IReadOnlyList<int> entityDegreesInTrailOrder,
        IReadOnlyList<string> entityKeysInTrailOrder,
        string query)
    {
        if (entityDegreesInTrailOrder.Count != entityKeysInTrailOrder.Count)
        {
            throw new ArgumentException("Degree and key lists must describe the same entities in the same order.");
        }

        for (var i = 0; i < entityDegreesInTrailOrder.Count - 1; i++)
        {
            if (IsHub(entityDegreesInTrailOrder[i]) && !QueryNamesEntity(query, entityKeysInTrailOrder[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Scores one trail as the geometric mean of its entities' downweights,
    /// multiplied by <see cref="HubPenaltyFactor"/> when the trail passes
    /// through a hub the query does not name, and by the geometric mean of
    /// its edges' predicate factors when <paramref name="trailPredicates"/>
    /// is supplied (canonical edges boost the trail, provisional edges
    /// weigh it down; neither is ever filtered out). When
    /// <paramref name="trailSalienceWeights"/> is supplied, the score is
    /// further multiplied by the geometric mean of its edges' salience
    /// factors: durable edges count at full weight, contextual and
    /// unclassified edges at half, chore edges at a fifth — so the
    /// durable+contextual band the step (3) eval chose as the default
    /// threshold outranks chore trails, while a chore trail's score stays
    /// positive and its chunks still surface. A trail with no
    /// entities scores at full weight before the hub and predicate factors.
    /// </summary>
    public static double ScoreTrail(
        IReadOnlyList<int> entityDegrees,
        bool passesThroughUnnamedHub,
        IReadOnlyList<string?>? trailPredicates = null,
        IReadOnlyList<double?>? trailSalienceWeights = null)
    {
        var score = entityDegrees.Count == 0
            ? 1.0
            : Math.Exp(entityDegrees.Sum(degree => Math.Log(Downweight(degree))) / entityDegrees.Count);
        if (passesThroughUnnamedHub)
        {
            score *= HubPenaltyFactor;
        }

        if (trailPredicates is { Count: > 0 })
        {
            var predicateLogSum = trailPredicates.Sum(predicate => Math.Log(PredicateFactor(predicate)));
            score *= Math.Exp(predicateLogSum / trailPredicates.Count);
        }

        if (trailSalienceWeights is { Count: > 0 })
        {
            var salienceLogSum = trailSalienceWeights.Sum(weight => Math.Log(SalienceFactor(weight)));
            score *= Math.Exp(salienceLogSum / trailSalienceWeights.Count);
        }

        return score;
    }
}
