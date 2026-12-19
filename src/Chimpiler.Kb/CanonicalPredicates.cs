namespace Chimpiler.Kb;

/// <summary>
/// The canonical predicate vocabulary from the 2026-12-18 step (2) proposal,
/// as scored by the step (3) eval family. A relationship's original predicate
/// spelling stays on the assertion as evidence/display text; the canonical
/// form is what conflict logic (this sub-chunk) and later predicate-aware
/// traversal key on. Resolution is exact alias first, then a head-verb
/// pattern match (longest pattern first), mirroring the analysis script
/// that measured 38.2% coverage on the asserted corpus; an unmapped
/// spelling resolves to null (provisional, in the proposal's terms) and
/// never feeds conflict logic. Cardinality: only
/// <see cref="SingleValuedCanonicals"/> may feed conflict detection.
/// moved_to was single-valued in the proposal and is DEMOTED here: the
/// step (3) eval's only moved_to candidate was a temporal migration, not a
/// contradiction, so moved_to is multi-valued until evidence earns it back.
/// </summary>
public static class CanonicalPredicates
{
    /// <summary>Canonical predicates that may feed conflict detection (exactly one true object per subject).</summary>
    public static IReadOnlySet<string> SingleValuedCanonicals { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "located_in", "is_a", "spouse_of", "held_at"
    };

    // canonical -> exact aliases (normalized spellings)
    private static readonly (string Canonical, string[] Aliases)[] AliasTable =
    {
        ("directed", new[] { "directed", "directed by", "is directed by", "was directed by" }),
        ("created", new[] { "build", "builds", "built", "created", "creates", "developed", "develops", "extracted", "first build of", "implemented", "implements", "made", "produced", "produces", "productized", "was extracted from" }),
        ("authored", new[] { "authored", "authors", "documented", "writes", "wrote" }),
        ("uses", new[] { "consumes", "is a named consumer of", "read balances through", "use", "used", "uses", "uses the peer checkout convention for" }),
        ("depends_on", new[] { "declares as its optional peer dependency", "depends on", "needed", "needs", "required", "requires" }),
        ("part_of", new[] { "belongs to", "is a feature of", "is part of", "part of", "phase 1 includes" }),
        ("includes", new[] { "contains", "has", "included", "includes" }),
        ("member_of", new[] { "is a member of", "is member of", "member of" }),
        ("works_at", new[] { "employed by", "is employed by", "worked at", "works at" }),
        ("located_in", new[] { "installed on", "is installed on", "is located in", "lives in", "located in", "resides in", "sits alongside" }),
        ("approved", new[] { "accepted", "approved", "approves", "confirmed", "endorsed" }),
        ("chose", new[] { "chooses", "chose", "decided", "picked", "selected", "settled" }),
        ("established", new[] { "configured", "defined", "established", "installed", "named", "set", "set the rule of", "set up" }),
        ("applies_to", new[] { "applies to", "cover", "covers", "covers house access for" }),
        ("is_a", new[] { "is", "is a", "is the" }),
        ("hosts", new[] { "hosted", "hosts", "runs", "runs commands on", "runs on", "served", "served by", "serves" }),
        ("represents", new[] { "represented", "represents" }),
        ("parent_of", new[] { "father of", "mother of", "parent of" }),
        ("child_of", new[] { "daughter of", "is daughter of", "is son of", "son of" }),
        ("spouse_of", new[] { "husband of", "married to", "wife of" }),
        ("friend_of", new[] { "friend of", "friends with", "is friends with" }),
        ("colleague_of", new[] { "colleague of", "former colleague of", "worked with", "works with" }),
        ("founded", new[] { "co founded", "co founder of", "founded", "founder of", "is founder and ceo of" }),
        ("manages", new[] { "is manager of", "leads", "managed", "manages" }),
        ("requested", new[] { "asked", "asked for", "asked the founders about", "booked", "requested", "was to book" }),
        ("completed", new[] { "completed", "finished", "finished unsubscribe for", "gained", "won" }),
        ("verifies", new[] { "checks", "tested", "tests", "verified", "verifies" }),
        ("sold_by", new[] { "sells", "sold", "sold by" }),
        ("moved_to", new[] { "migrated to", "moved from dreamhost to", "moved to", "resolves to" }),
        ("foundation_for", new[] { "foundation for", "is the fast visual iteration loop for", "is the rendering foundation for" }),
        ("related_to", new[] { "collides with", "has verdict", "lesson is", "produced by failure case involving", "was gravitational center of" }),
        ("offers", new[] { "offered", "offers", "provided", "provides" }),
        ("owns", new[] { "own", "owned", "owns" }),
        ("supersedes", new[] { "is transforming into", "replaced", "replaces", "superseded", "supersedes" }),
        ("sibling_of", new[] { "brother of", "is brother of", "is sister of", "sister of" }),
        ("invited", new[] { "invited", "invites" }),
        ("reported", new[] { "agreed to", "claimed", "corrected", "examined", "flagged", "reported", "reports" }),
        ("rejected", new[] { "does not want", "rejected", "rejects" }),
        ("distinct_from", new[] { "distinct from", "is distinct from" }),
        ("closes", new[] { "closed", "closes", "closes out" }),
        ("held_at", new[] { "held at", "was held at" }),
    };

    // head-verb patterns, longest first
    private static readonly (string Pattern, string Canonical)[] HeadPatterns =
    {
        ("installed on", "located_in"),
        ("implemented", "created"),
        ("established", "established"),
        ("configured", "established"),
        ("applies to", "applies_to"),
        ("represents", "represents"),
        ("co founded", "founded"),
        ("supersedes", "supersedes"),
        ("developed", "created"),
        ("extracted", "created"),
        ("confirmed", "approved"),
        ("installed", "established"),
        ("requested", "requested"),
        ("completed", "completed"),
        ("corrected", "reported"),
        ("directed", "directed"),
        ("produced", "created"),
        ("authored", "authored"),
        ("consumes", "uses"),
        ("requires", "depends_on"),
        ("includes", "includes"),
        ("contains", "includes"),
        ("works at", "works_at"),
        ("lives in", "located_in"),
        ("approved", "approved"),
        ("accepted", "approved"),
        ("selected", "chose"),
        ("finished", "completed"),
        ("verifies", "verifies"),
        ("migrated", "moved_to"),
        ("provides", "offers"),
        ("replaces", "supersedes"),
        ("reported", "reported"),
        ("examined", "reported"),
        ("directs", "directed"),
        ("created", "created"),
        ("creates", "created"),
        ("depends", "depends_on"),
        ("part of", "part_of"),
        ("located", "located_in"),
        ("decided", "chose"),
        ("settled", "chose"),
        ("defined", "established"),
        ("founded", "founded"),
        ("manages", "manages"),
        ("invited", "invited"),
        ("flagged", "reported"),
        ("builds", "created"),
        ("writes", "authored"),
        ("covers", "applies_to"),
        ("serves", "hosts"),
        ("booked", "requested"),
        ("offers", "offers"),
        ("closes", "closes"),
        ("closed", "closes"),
        ("leads", "directed"),
        ("built", "created"),
        ("wrote", "authored"),
        ("needs", "depends_on"),
        ("chose", "chose"),
        ("named", "established"),
        ("hosts", "hosts"),
        ("asked", "requested"),
        ("tests", "verifies"),
        ("sells", "sold_by"),
        ("moved", "moved_to"),
        ("uses", "uses"),
        ("used", "uses"),
        ("runs", "hosts"),
        ("sold", "sold_by"),
        ("owns", "owns"),
        ("led", "directed"),
        ("set", "established"),
        ("won", "completed"),
    };

    private static readonly IReadOnlyDictionary<string, string> ExactAliases = BuildAliasMap();

    private static IReadOnlyDictionary<string, string> BuildAliasMap()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (canonical, aliases) in AliasTable)
        {
            foreach (var alias in aliases)
            {
                map.TryAdd(alias, canonical);
            }
        }
        return map;
    }

    /// <summary>True when the canonical predicate is single-valued.</summary>
    public static bool IsSingleValued(string canonical) => SingleValuedCanonicals.Contains(canonical);

    /// <summary>
    /// Normalizes a predicate spelling the way the step (2) analysis did:
    /// lower-case, a trailing (inferred)/(unsigned) marker stripped,
    /// underscores and hyphens as spaces, other punctuation removed,
    /// whitespace collapsed.
    /// </summary>
    public static string Normalize(string predicate)
    {
        var text = predicate.Trim().ToLowerInvariant();
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*\((?:inferred|unsigned)[^)]*\)\s*$", "");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"[_-]+", " ");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"[^a-z0-9 ]", "");
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
    }

    /// <summary>
    /// Resolves a predicate spelling to its canonical predicate, or null
    /// when the spelling maps to nothing (a provisional spelling: stored
    /// and searchable, excluded from conflict logic, and traversable in
    /// graph search at the lower provisional weight until a promotion
    /// pass maps it).
    /// </summary>
    public static string? Resolve(string? predicate)
    {
        if (string.IsNullOrWhiteSpace(predicate))
        {
            return null;
        }

        var normalized = Normalize(predicate);
        if (ExactAliases.TryGetValue(normalized, out var canonical))
        {
            return canonical;
        }

        foreach (var (pattern, patternCanonical) in HeadPatterns)
        {
            if (normalized.Equals(pattern, StringComparison.Ordinal) ||
                normalized.StartsWith(pattern + " ", StringComparison.Ordinal))
            {
                return patternCanonical;
            }
        }

        return null;
    }

    /// <summary>True when the spelling resolves to a single-valued canonical predicate.</summary>
    public static bool IsSingleValuedPredicate(string? predicate)
    {
        var canonical = Resolve(predicate);
        return canonical is not null && IsSingleValued(canonical);
    }
}
