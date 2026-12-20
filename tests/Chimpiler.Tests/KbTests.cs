using Chimpiler.Kb;
using Chimpiler.Kb.Abstractions;
using Chimpiler.Kb.Chunking;
using Chimpiler.Kb.Embeddings;
using Chimpiler.Kb.Models;
using Chimpiler.Kb.Storage;

namespace Chimpiler.Tests;

public class KbTests : IDisposable
{
    private readonly string _directory;

    public KbTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "chimpiler-kb-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
    }

    private KbDatabase CreateDatabase()
    {
        var database = new KbDatabase(Path.Combine(_directory, "kb.db"));
        database.EnsureSchema();
        return database;
    }

    private static KnowledgeBase CreateKnowledgeBase(KbDatabase database, IEmbeddingProvider? provider = null)
    {
        var tokenizer = new WhitespaceTokenizer();
        return new KnowledgeBase(
            new SqliteVectorStore(database),
            new SqliteGraphStore(database),
            provider ?? new HashEmbeddingProvider(),
            KnowledgeBaseFactory.CreateRegistry(tokenizer));
    }

    private string WriteFile(string name, string content)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>Stages a document and completes indexing with an explicit zero-assertion manifest.</summary>
    private static async Task AssertZeroAsync(IKnowledgeBase kb, string path)
    {
        await kb.AssertDocumentAsync(path, KbAssertionManifest.Empty("test fixture: no assertions extracted"));
    }

    /// <summary>Stages and asserts a document so it is visible, returning the staged chunk count.</summary>
    private static async Task<int> AddAssertedAsync(IKnowledgeBase kb, string path)
    {
        var chunks = await kb.AddDocumentAsync(path);
        await AssertZeroAsync(kb, path);
        return chunks;
    }

    [Fact]
    public void Schema_CreatesAllTables_AndRecordsMigrations()
    {
        using var database = CreateDatabase();

        using var command = database.CreateCommand("SELECT name FROM sqlite_master WHERE type = 'table';");
        using var reader = command.ExecuteReader();
        var tables = new List<string>();
        while (reader.Read())
        {
            tables.Add(reader.GetString(0));
        }

        foreach (var expected in new[] { "Documents", "Chunks", "Embeddings", "Nodes", "Edges", "NodeMetadata", "Settings", "MigrationHistory", "AssertionSources" })
        {
            Assert.Contains(expected, tables);
        }
    }

    [Fact]
    public void Schema_Apply_IsIdempotent()
    {
        using var database = CreateDatabase();
        SqliteSchema.Apply(database.Connection);
        SqliteSchema.Apply(database.Connection);

        using var command = database.CreateCommand("SELECT COUNT(*) FROM MigrationHistory;");
        Assert.Equal(SqliteSchema.Migrations.Count, Convert.ToInt32(command.ExecuteScalar()));
    }

    [Fact]
    public void VectorCodec_RoundTripsVectors()
    {
        var vector = new[] { 0.5f, -1.25f, 3f };
        var decoded = VectorCodec.Decode(VectorCodec.Encode(vector), vector.Length);
        Assert.Equal(vector, decoded);
    }

    [Fact]
    public void VectorCodec_CosineSimilarity_IsOneForIdenticalVectors()
    {
        var vector = new[] { 1f, 2f, 3f };
        var norm = VectorCodec.Norm(vector);
        Assert.Equal(1.0, VectorCodec.CosineSimilarity(vector, norm, vector, norm), 6);
    }

    [Fact]
    public void VectorCodec_CosineSimilarity_ReturnsZeroForDegenerateVector()
    {
        var vector = new[] { 1f, 0f };
        var zero = new[] { 0f, 0f };
        Assert.Equal(0.0, VectorCodec.CosineSimilarity(vector, VectorCodec.Norm(vector), zero, VectorCodec.Norm(zero)));
    }

    [Fact]
    public async Task HashEmbeddingProvider_IsDeterministicAndFixedSize()
    {
        var provider = new HashEmbeddingProvider(64);
        var first = await provider.EmbedAsync(new[] { "hello world" });
        var second = await provider.EmbedAsync(new[] { "hello world" });

        Assert.Equal(64, first[0].Length);
        Assert.Equal(first[0], second[0]);
    }

    [Fact]
    public void MarkdownChunker_SplitsOnHeadings()
    {
        var chunker = new MarkdownChunker(new WhitespaceTokenizer());
        var chunks = chunker.Chunk("# One\n\nalpha text\n\n# Two\n\nbeta text\n", ChunkingOptions.Default);

        Assert.Equal(2, chunks.Count);
        Assert.Equal("One", chunks[0].Heading);
        Assert.Equal("Two", chunks[1].Heading);
        Assert.Equal(new[] { 0, 1 }, chunks.Select(c => c.Ordinal));
    }

    [Fact]
    public void Chunker_RespectsMaxTokenBudget()
    {
        var tokenizer = new WhitespaceTokenizer();
        var chunker = new TextChunker(tokenizer);
        var text = string.Join("\n\n", Enumerable.Range(0, 20).Select(i => $"word{i} word{i}b word{i}c"));

        var chunks = chunker.Chunk(text, new ChunkingOptions { MaxTokens = 6, OverlapTokens = 0 });

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, chunk => Assert.True(tokenizer.CountTokens(chunk.Text) <= 6));
    }

    [Fact]
    public void Chunker_SplitsSingleOversizedParagraph()
    {
        var tokenizer = new WhitespaceTokenizer();
        var chunker = new TextChunker(tokenizer);
        var text = string.Join(' ', Enumerable.Range(0, 50).Select(i => $"w{i}"));

        var chunks = chunker.Chunk(text, new ChunkingOptions { MaxTokens = 10, OverlapTokens = 0 });

        Assert.True(chunks.Count >= 5);
        Assert.All(chunks, chunk => Assert.True(tokenizer.CountTokens(chunk.Text) <= 10));
    }

    [Fact]
    public void CodeChunker_UsesDeclarationAsHeading()
    {
        var chunker = new CodeChunker(new WhitespaceTokenizer());
        var chunks = chunker.Chunk("public class Widget\n{\n    int x;\n}\n", ChunkingOptions.Default);

        Assert.Single(chunks);
        Assert.Equal("public class Widget", chunks[0].Heading);
    }

    [Fact]
    public void ContentTypes_AreInferredFromExtension()
    {
        Assert.Equal(ContentTypes.Markdown, ContentTypes.FromPath("a/b.md"));
        Assert.Equal(ContentTypes.Code, ContentTypes.FromPath("a/b.cs"));
        Assert.Equal(ContentTypes.Text, ContentTypes.FromPath("a/b.log"));
    }

    [Fact]
    public async Task AddDocument_IndexesChunksAndIsIdempotent()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var path = WriteFile("doc.md", "# Alpha\n\nalpha content here\n\n# Beta\n\nbeta content here\n");

        var first = await kb.AddDocumentAsync(path);
        var second = await kb.AddDocumentAsync(path);

        Assert.Equal(2, first);
        Assert.Equal(2, second);

        var documents = await kb.ListDocumentsAsync();
        Assert.Single(documents);

        using var command = database.CreateCommand("SELECT COUNT(*) FROM Chunks;");
        Assert.Equal(2, Convert.ToInt32(command.ExecuteScalar()));
    }

    [Fact]
    public async Task RemoveDocument_DeletesChunksAndEmbeddings()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var path = WriteFile("doc.md", "# Alpha\n\nalpha content here\n");
        await kb.AddDocumentAsync(path);
        await kb.RemoveDocumentAsync(path);

        Assert.Empty(await kb.ListDocumentsAsync());

        using var chunks = database.CreateCommand("SELECT COUNT(*) FROM Chunks;");
        Assert.Equal(0, Convert.ToInt32(chunks.ExecuteScalar()));

        using var embeddings = database.CreateCommand("SELECT COUNT(*) FROM Embeddings;");
        Assert.Equal(0, Convert.ToInt32(embeddings.ExecuteScalar()));
    }

    [Fact]
    public async Task Search_RanksTheMostRelevantChunkFirst()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        await AddAssertedAsync(kb, WriteFile("cats.txt", "cats purr and knead blankets"));
        await AddAssertedAsync(kb, WriteFile("db.txt", "sqlite stores vectors as blobs"));

        var results = await kb.SearchAsync("sqlite vectors blobs", topK: 2);

        Assert.NotEmpty(results);
        Assert.EndsWith("db.txt", results[0].SourcePath);
        Assert.True(results[0].Score > 0);
    }

    [Fact]
    public async Task Search_RespectsTopK()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        await AddAssertedAsync(kb, WriteFile("a.md", "# A\n\none\n\n# B\n\ntwo\n\n# C\n\nthree\n"));

        Assert.Single(await kb.SearchAsync("one", topK: 1));
    }

    [Fact]
    public async Task GraphSearch_TraversesOnlyAgentAuthoredEvidence()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("primary.md", "Atlas controls the solar array.");
        var related = WriteFile("related.md", "Heliostat records identify the sunward hold setting.");
        await AddAssertedAsync(kb, primary);
        await AddAssertedAsync(kb, related);
        await kb.RegisterEntityAsync(
            new KbEntityMention("system", "Atlas", "system:atlas"),
            "Atlas controls the solar array.",
            primary);
        await kb.RegisterEntityAsync(
            new KbEntityMention("system", "Heliostat", "system:heliostat"),
            "Heliostat records identify the sunward hold setting.",
            related);
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas",
            "uses",
            "system:heliostat",
            "Atlas controls the solar array.",
            primary));

        var plain = await kb.SearchAsync("Atlas solar array", topK: 1);
        var graph = await kb.GraphSearchAsync("Atlas solar array", topK: 1, depth: 1);

        Assert.Single(plain);
        Assert.True(graph.Count > plain.Count);
        Assert.Contains(graph, r => r.FromGraphExpansion);
        Assert.False(graph[0].FromGraphExpansion);
        var graphHit = Assert.Single(graph, result => result.SourcePath == Path.GetFullPath(related));
        Assert.Equal("system:atlas \u2192 uses \u2192 system:heliostat", graphHit.GraphTrail);
    }

    [Fact]
    public async Task GraphSearch_ProvisionalPredicateTrailStillSurfaces()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("pred-primary.md", "Atlas controls the solar array.");
        var related = WriteFile("pred-related.md", "Heliostat records identify the sunward hold setting.");
        await AddAssertedAsync(kb, primary);
        await AddAssertedAsync(kb, related);
        await kb.RegisterEntityAsync(
            new KbEntityMention("system", "Atlas", "system:atlas"),
            "Atlas controls the solar array.",
            primary);
        await kb.RegisterEntityAsync(
            new KbEntityMention("system", "Heliostat", "system:heliostat"),
            "Heliostat records identify the sunward hold setting.",
            related);
        // "orbits" resolves to no canonical predicate: the trail is
        // provisional, weighed down by the predicate factor but never
        // filtered out of traversal.
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas",
            "orbits",
            "system:heliostat",
            "Atlas controls the solar array.",
            primary));

        var graph = await kb.GraphSearchAsync("Atlas solar array", topK: 1, depth: 1);

        var graphHit = Assert.Single(graph, result => result.SourcePath == Path.GetFullPath(related));
        Assert.True(graphHit.FromGraphExpansion);
        Assert.Equal("system:atlas \u2192 orbits \u2192 system:heliostat", graphHit.GraphTrail);
    }

    [Fact]
    public void GraphTrailScoring_DownweightFallsWithDegree()
    {
        Assert.Equal(1.0, GraphTrailScoring.Downweight(0));
        Assert.True(GraphTrailScoring.Downweight(1) < GraphTrailScoring.Downweight(0));
        Assert.True(GraphTrailScoring.Downweight(484) < GraphTrailScoring.Downweight(10));
        Assert.False(GraphTrailScoring.IsHub(99));
        Assert.True(GraphTrailScoring.IsHub(GraphTrailScoring.HubDegreeThreshold));
    }

    [Fact]
    public void GraphTrailScoring_UnnamedHubPenalizesTrail_NamedHubDoesNot()
    {
        var degrees = new[] { 2, GraphTrailScoring.HubDegreeThreshold + 50, 3 };
        var named = GraphTrailScoring.ScoreTrail(degrees, passesThroughUnnamedHub: false);
        var unnamed = GraphTrailScoring.ScoreTrail(degrees, passesThroughUnnamedHub: true);
        Assert.Equal(named * GraphTrailScoring.HubPenaltyFactor, unnamed, precision: 10);
        Assert.True(GraphTrailScoring.QueryNamesEntity("What did Joel Martinez direct?", "person:joel martinez"));
        Assert.True(GraphTrailScoring.QueryNamesEntity("What did Joel direct?", "person:joel martinez"));
        Assert.False(GraphTrailScoring.QueryNamesEntity("Who is handling the UCSF researcher lead?", "person:joel martinez"));
    }

    [Fact]
    public void GraphTrailScoring_PassThroughHubPenalized_TerminalHubIsDestination()
    {
        var hub = GraphTrailScoring.HubDegreeThreshold + 50;
        // Hub mid-trail with another entity after it: pass-through.
        Assert.True(GraphTrailScoring.PassesThroughUnnamedHub(
            new[] { 2, hub, 3 },
            new[] { "concept:alpha", "person:joel martinez", "concept:beta" },
            "Who is handling the UCSF researcher lead?"));
        // Hub as the terminal entity: a destination, not a pass-through,
        // even when the query does not name it (sole-source protection).
        Assert.False(GraphTrailScoring.PassesThroughUnnamedHub(
            new[] { 2, hub },
            new[] { "concept:alpha", "person:joel martinez" },
            "Who is handling the UCSF researcher lead?"));
        // Hub mid-trail but named by the query: the mandatory override.
        Assert.False(GraphTrailScoring.PassesThroughUnnamedHub(
            new[] { 2, hub, 3 },
            new[] { "concept:alpha", "person:joel martinez", "concept:beta" },
            "What did Joel Martinez direct?"));
        // No hub on the trail at all.
        Assert.False(GraphTrailScoring.PassesThroughUnnamedHub(
            new[] { 2, 3 },
            new[] { "concept:alpha", "concept:beta" },
            "Who is handling the UCSF researcher lead?"));
    }

    [Fact]
    public void GraphTrailScoring_HubTrailScoresBelowDirectTrail()
    {
        var direct = GraphTrailScoring.ScoreTrail(new[] { 2, 3 }, passesThroughUnnamedHub: false);
        var throughHub = GraphTrailScoring.ScoreTrail(new[] { 2, 484, 3 }, passesThroughUnnamedHub: true);
        Assert.True(throughHub < direct);
    }

    [Fact]
    public void GraphTrailScoring_PredicateFactorBoostsCanonicalAndWeighsProvisional()
    {
        Assert.Equal(GraphTrailScoring.CanonicalPredicateBoostFactor, GraphTrailScoring.PredicateFactor("uses"));
        Assert.Equal(GraphTrailScoring.CanonicalPredicateBoostFactor, GraphTrailScoring.PredicateFactor("is located in"));
        Assert.Equal(GraphTrailScoring.ProvisionalPredicateFactor, GraphTrailScoring.PredicateFactor("orbits"));
        Assert.Equal(GraphTrailScoring.ProvisionalPredicateFactor, GraphTrailScoring.PredicateFactor(null));
    }

    [Fact]
    public void GraphTrailScoring_CanonicalTrailScoresAboveProvisionalTrail_NeitherFiltered()
    {
        var degrees = new[] { 2, 3 };
        var plain = GraphTrailScoring.ScoreTrail(degrees, passesThroughUnnamedHub: false);
        var canonical = GraphTrailScoring.ScoreTrail(degrees, passesThroughUnnamedHub: false, new string?[] { "uses", "directed" });
        var provisional = GraphTrailScoring.ScoreTrail(degrees, passesThroughUnnamedHub: false, new string?[] { "orbits", "handles" });
        var mixed = GraphTrailScoring.ScoreTrail(degrees, passesThroughUnnamedHub: false, new string?[] { "uses", "orbits" });
        Assert.Equal(plain * GraphTrailScoring.CanonicalPredicateBoostFactor, canonical, precision: 10);
        Assert.Equal(plain * GraphTrailScoring.ProvisionalPredicateFactor, provisional, precision: 10);
        Assert.True(canonical > plain);
        Assert.True(plain > mixed);
        Assert.True(mixed > provisional);
        Assert.True(provisional > 0);
    }

    [Fact]
    public void GraphTrailScoring_SalienceFactorUsesStoredWeightOrUnclassifiedDefault()
    {
        Assert.Equal(KbSalience.DurableWeight, GraphTrailScoring.SalienceFactor(KbSalience.DurableWeight));
        Assert.Equal(KbSalience.ContextualWeight, GraphTrailScoring.SalienceFactor(KbSalience.ContextualWeight));
        Assert.Equal(KbSalience.ChoreWeight, GraphTrailScoring.SalienceFactor(KbSalience.ChoreWeight));
        // Absent salience is unclassified, treated as contextual.
        Assert.Equal(KbSalience.UnclassifiedWeight, GraphTrailScoring.SalienceFactor(null));
        Assert.Equal(KbSalience.ContextualWeight, KbSalience.UnclassifiedWeight);
    }

    [Fact]
    public void GraphTrailScoring_SalienceOrdersDurableAboveContextualAboveChore_ChoreStillPositive()
    {
        var degrees = new[] { 2, 3 };
        var plain = GraphTrailScoring.ScoreTrail(degrees, passesThroughUnnamedHub: false);
        var durable = GraphTrailScoring.ScoreTrail(degrees, passesThroughUnnamedHub: false,
            trailSalienceWeights: new double?[] { KbSalience.DurableWeight, KbSalience.DurableWeight });
        var contextual = GraphTrailScoring.ScoreTrail(degrees, passesThroughUnnamedHub: false,
            trailSalienceWeights: new double?[] { KbSalience.ContextualWeight, KbSalience.ContextualWeight });
        var unclassified = GraphTrailScoring.ScoreTrail(degrees, passesThroughUnnamedHub: false,
            trailSalienceWeights: new double?[] { null, null });
        var chore = GraphTrailScoring.ScoreTrail(degrees, passesThroughUnnamedHub: false,
            trailSalienceWeights: new double?[] { KbSalience.ChoreWeight, KbSalience.ChoreWeight });
        Assert.Equal(plain * KbSalience.DurableWeight, durable, precision: 10);
        Assert.Equal(plain * KbSalience.ContextualWeight, contextual, precision: 10);
        Assert.Equal(contextual, unclassified, precision: 10);
        Assert.Equal(plain * KbSalience.ChoreWeight, chore, precision: 10);
        Assert.True(durable > contextual);
        Assert.True(contextual > chore);
        Assert.True(chore > 0);
    }

    [Fact]
    public void KbSalience_ValidateNormalizesAndRejectsBadBlocks()
    {
        var durable = KbSalience.Validate(new KbManifestSalience("durable", 1.0, "joel-durable-bar@1"), "relationship");
        Assert.Equal("durable", durable.Tier);
        Assert.Equal(1.0, durable.Weight);
        Assert.Equal("joel-durable-bar@1", durable.Profile);

        // Weight omitted: the tier's profile weight is filled in; profile omitted: the v1 profile is assumed.
        var chore = KbSalience.Validate(new KbManifestSalience("chore"), "relationship");
        Assert.Equal(KbSalience.ChoreWeight, chore.Weight);
        Assert.Equal(KbSalience.ProfileId, chore.Profile);

        Assert.Throws<InvalidOperationException>(() =>
            KbSalience.Validate(new KbManifestSalience("eternal", 1.0, "joel-durable-bar@1"), "relationship"));
        Assert.Throws<InvalidOperationException>(() =>
            KbSalience.Validate(new KbManifestSalience("durable", 0.5, "joel-durable-bar@1"), "relationship"));
        Assert.Throws<InvalidOperationException>(() =>
            KbSalience.Validate(new KbManifestSalience("durable", 1.0, "someone-else@9"), "relationship"));

        // A mismatched weight is allowed only with an explicit override note.
        var overridden = KbSalience.Validate(
            new KbManifestSalience("durable", 0.8, "joel-durable-bar@1", "standing rule, but stated once in passing"),
            "relationship");
        Assert.Equal(0.8, overridden.Weight);
        Assert.Equal("standing rule, but stated once in passing", overridden.OverrideNote);
    }

    [Fact]
    public async Task GraphSearch_OnEmptyKnowledgeBase_ReturnsNoResults()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        Assert.Empty(await kb.GraphSearchAsync("anything"));
    }

    [Fact]
    public async Task Rebuild_DropsDocumentsWhoseFilesAreGone()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var keep = WriteFile("keep.txt", "kept content");
        var remove = WriteFile("gone.txt", "temporary content");
        await kb.AddDocumentAsync(keep);
        await kb.AddDocumentAsync(remove);

        File.Delete(remove);
        await kb.RebuildAsync();

        var documents = await kb.ListDocumentsAsync();
        Assert.Single(documents);
        Assert.Equal(Path.GetFullPath(keep), documents[0].SourcePath);
    }

    [Fact]
    public async Task Initialize_RecordsProviderSettings()
    {
        using var database = CreateDatabase();
        var store = new SqliteVectorStore(database);
        var kb = new KnowledgeBase(store, new SqliteGraphStore(database), new HashEmbeddingProvider(128), KnowledgeBaseFactory.CreateRegistry(new WhitespaceTokenizer()));
        await kb.InitializeAsync();

        Assert.Equal("hash", await store.GetSettingAsync("embedding.provider"));
        Assert.Equal("128", await store.GetSettingAsync("embedding.dimension"));
    }

    [Fact]
    public async Task Optimize_Succeeds()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();
        await kb.AddDocumentAsync(WriteFile("a.txt", "some content"));

        await kb.OptimizeAsync();
    }

    [Fact]
    public async Task AddDocument_ThrowsForMissingFile()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        await Assert.ThrowsAsync<FileNotFoundException>(() => kb.AddDocumentAsync(Path.Combine(_directory, "nope.txt")));
    }

    [Fact]
    public void ModelCatalog_ResolvesDefaultAndRejectsUnknownModels()
    {
        var catalog = new HuggingFaceModelCatalog(Path.Combine(_directory, "models"));

        Assert.Equal(HuggingFaceModelCatalog.BgeSmallEn, catalog.Resolve("default").Id);
        Assert.False(catalog.IsInstalled("default"));
        Assert.Single(catalog.Available);
        Assert.Throws<ArgumentException>(() => catalog.Resolve("not-a-model"));
    }

    [Fact]
    public void ModelCatalog_RemoveIsSafeWhenNotInstalled()
    {
        var catalog = new HuggingFaceModelCatalog(Path.Combine(_directory, "models"));
        catalog.Remove("default");
    }

    [Fact]
    public async Task Initialize_RejectsMixedEmbeddingProviders()
    {
        using var database = CreateDatabase();
        var hashKnowledgeBase = CreateKnowledgeBase(database, new HashEmbeddingProvider(128));
        await hashKnowledgeBase.InitializeAsync();

        var secondKnowledgeBase = CreateKnowledgeBase(database, new HashEmbeddingProvider(256));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => secondKnowledgeBase.InitializeAsync());
        Assert.Contains("embeddings use 'hash' (128 dimensions)", error.Message);
    }

    [Fact]
    public async Task Initialize_ForModelRebuild_KeepsExistingProviderSettingsUntilRebuildCompletes()
    {
        using var database = CreateDatabase();
        var originalKnowledgeBase = CreateKnowledgeBase(database, new HashEmbeddingProvider(128));
        await originalKnowledgeBase.InitializeAsync();

        var replacementKnowledgeBase = new KnowledgeBase(
            new SqliteVectorStore(database),
            new SqliteGraphStore(database),
            new HashEmbeddingProvider(256),
            KnowledgeBaseFactory.CreateRegistry(new WhitespaceTokenizer()),
            allowEmbeddingMismatch: true);
        await replacementKnowledgeBase.InitializeAsync();

        var store = new SqliteVectorStore(database);
        Assert.Equal("128", await store.GetSettingAsync("embedding.dimension"));
    }

    [Fact]
    public async Task Indexing_DoesNotAutomaticallyExtractEntitiesOrRelationships()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        await kb.AddDocumentAsync(WriteFile("authorization.md", "Bob Tagart authorized Electronic Arts to distribute the velora ledger."));

        Assert.Empty(await kb.ListEntitiesAsync());
    }

    [Fact]
    public async Task RegisterEntity_AcceptsNormalizedMarkdownEvidenceAndStoresCanonicalSourceText()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var source = WriteFile("source.md", "The [delivery team](https://example.test/team) prevents burnout.");
        await AddAssertedAsync(kb, source);

        await kb.RegisterEntityAsync(
            new KbEntityMention("concept", "delivery team", "concept:delivery-team"),
            "The delivery team prevents burnout.",
            source);

        Assert.Contains(await kb.ListEntitiesAsync(), entity => entity.Key == "concept:delivery-team");
    }

    [Fact]
    public async Task AddEntityRelationship_AddsAgentVerifiedGraphEvidence()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var bob = WriteFile("bob.md", "Bob Tagart maintains the velora routing plan.");
        var record = WriteFile("publisher.md", "Electronic Arts maintains the `NorthstarReceipt` publisher record.");
        await AddAssertedAsync(kb, bob);
        await AddAssertedAsync(kb, record);
        await kb.RegisterEntityAsync(new KbEntityMention("person", "Bob Tagart", "person:bob tagart"), "Bob Tagart maintains the velora routing plan.", bob);
        await kb.RegisterEntityAsync(new KbEntityMention("organization", "Electronic Arts", "organization:electronic arts"), "Electronic Arts maintains the `NorthstarReceipt` publisher record.", record);

        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "person:bob tagart",
            "authorized",
            "organization:electronic arts",
            "Bob Tagart maintains the velora routing plan.",
            bob,
            0.9,
            "agent-asserted"));

        var entities = await kb.ListEntitiesAsync();
        var graph = await kb.GraphSearchAsync("What did Bob Tagart authorize?", topK: 1, depth: 4);

        Assert.Contains(entities, entity => entity.Key == "person:bob tagart");
        Assert.Contains(entities, entity => entity.Key == "organization:electronic arts");
        Assert.Contains(graph, result => result.SourcePath == Path.GetFullPath(record) && result.Text.Contains("NorthstarReceipt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RegisterEntity_StampsAssertedUtcAutomatically_IgnoringCallerSuppliedValue()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var source = WriteFile("source.md", "Atlas controls the solar array.");
        await AddAssertedAsync(kb, source);

        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        var callerSupplied = new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await kb.RegisterEntityAsync(
            new KbEntityMention("system", "Atlas", "system:atlas", callerSupplied, callerSupplied),
            "Atlas controls the solar array.",
            source);

        var entity = Assert.Single(await kb.ListEntitiesAsync());
        Assert.NotNull(entity.AssertedUtc);
        Assert.True(entity.AssertedUtc > before);
        Assert.NotEqual(callerSupplied, entity.AssertedUtc);
        Assert.Equal(entity.AssertedUtc, entity.LastVerifiedUtc);
        Assert.False(entity.AssertedUtcIsBackfilled);

        var node = await new SqliteGraphStore(database).GetNodeAsync(NodeKinds.Entity, "system:atlas");
        Assert.NotNull(node);
        Assert.Equal(entity.AssertedUtc, node.AssertedUtc);
        Assert.Equal(entity.LastVerifiedUtc, node.LastVerifiedUtc);
    }

    [Fact]
    public async Task AddEntityRelationship_StampsEventNodeAutomatically()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("primary.md", "Atlas controls the solar array.");
        var related = WriteFile("related.md", "Heliostat records identify the sunward hold setting.");
        await AddAssertedAsync(kb, primary);
        await AddAssertedAsync(kb, related);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", primary);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Heliostat", "system:heliostat"), "Heliostat records identify the sunward hold setting.", related);

        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas",
            "uses",
            "system:heliostat",
            "Atlas controls the solar array.",
            primary,
            AssertedUtc: new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero)));

        var eventNode = Assert.Single(await new SqliteGraphStore(database).GetNodesByKindAsync(NodeKinds.Event));
        Assert.NotNull(eventNode.AssertedUtc);
        Assert.True(eventNode.AssertedUtc > before);
        Assert.Equal(eventNode.AssertedUtc, eventNode.LastVerifiedUtc);
        Assert.False(eventNode.AssertedUtcIsBackfilled);
    }

    [Fact]
    public async Task GetDueForReview_ReturnsOnlyAssertionsOlderThanCutoff_WithEvidenceAndProvenance()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("primary.md", "Atlas controls the solar array.");
        var related = WriteFile("related.md", "Heliostat records identify the sunward hold setting.");
        await AddAssertedAsync(kb, primary);
        await AddAssertedAsync(kb, related);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", primary);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Heliostat", "system:heliostat"), "Heliostat records identify the sunward hold setting.", related);
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas",
            "uses",
            "system:heliostat",
            "Atlas controls the solar array.",
            primary,
            1.0,
            "unit-test"));

        // Everything was just asserted and verified, so nothing is due against a past cutoff.
        Assert.Empty(await kb.GetDueForReviewAsync(DateTimeOffset.UtcNow.AddMinutes(-5)));

        // Age the relationship's last verification by two days; the mentions stay fresh.
        var graphStore = new SqliteGraphStore(database);
        var eventNode = Assert.Single(await graphStore.GetNodesByKindAsync(NodeKinds.Event));
        await graphStore.StampNodeAssertionAsync(eventNode.Id, DateTimeOffset.UtcNow.AddDays(-2));

        var due = await kb.GetDueForReviewAsync(DateTimeOffset.UtcNow.AddDays(-1));
        var assertion = Assert.Single(due);
        Assert.Equal(eventNode.Id, assertion.NodeId);
        Assert.Equal("system:atlas", assertion.SubjectKey);
        Assert.Equal("uses", assertion.Predicate);
        Assert.Equal("system:heliostat", assertion.ObjectKey);
        Assert.Equal("Atlas controls the solar array.", assertion.Evidence);
        Assert.Equal("unit-test", assertion.Provenance);
        Assert.Equal(Path.GetFullPath(primary), assertion.SourcePath);
        Assert.NotNull(assertion.AssertedUtc);
        Assert.True(assertion.EffectiveVerifiedUtc < DateTimeOffset.UtcNow.AddDays(-1));
        Assert.True(assertion.EffectiveVerifiedUtc > DateTimeOffset.UtcNow.AddDays(-3));
        Assert.Null(assertion.SupersededByNodeId);

        // A future cutoff sweeps in the fresh mention too, carrying its evidence chunk.
        var allDue = await kb.GetDueForReviewAsync(DateTimeOffset.UtcNow.AddHours(1));
        var mention = Assert.Single(allDue, candidate => candidate.Kind == NodeKinds.Entity && candidate.Key == "system:atlas");
        Assert.Contains("Atlas controls the solar array.", mention.Evidence);
        Assert.Equal(Path.GetFullPath(primary), mention.SourcePath);
        Assert.Null(mention.Provenance);
        Assert.Null(mention.SubjectKey);
    }

    [Fact]
    public async Task VerifyAssertion_RestampsLastVerified_LeavesAsserted_AndClearsDue()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var source = WriteFile("source.md", "Atlas controls the solar array.");
        await AddAssertedAsync(kb, source);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", source);

        var graphStore = new SqliteGraphStore(database);
        var entityNode = await graphStore.GetNodeAsync(NodeKinds.Entity, "system:atlas");
        Assert.NotNull(entityNode);
        var assertedUtc = entityNode.AssertedUtc;
        await graphStore.StampNodeAssertionAsync(entityNode.Id, DateTimeOffset.UtcNow.AddDays(-2));
        Assert.Single(await kb.GetDueForReviewAsync(DateTimeOffset.UtcNow.AddDays(-1)));

        await kb.VerifyAssertionAsync(entityNode.Id);

        var verifiedNode = await graphStore.GetNodeAsync(NodeKinds.Entity, "system:atlas");
        Assert.NotNull(verifiedNode);
        Assert.Equal(assertedUtc, verifiedNode.AssertedUtc);
        Assert.True(verifiedNode.LastVerifiedUtc > DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Empty(await kb.GetDueForReviewAsync(DateTimeOffset.UtcNow.AddDays(-1)));

        // A node that is not an assertion cannot be verified.
        var documentNode = await graphStore.GetNodeAsync(NodeKinds.Document, Path.GetFullPath(source));
        Assert.NotNull(documentNode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => kb.VerifyAssertionAsync(documentNode.Id));
    }

    [Fact]
    public async Task SupersedeAssertion_LinksReplacement_AndRetiresOldFromDue()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("primary.md", "Atlas controls the solar array.");
        var related = WriteFile("related.md", "Heliostat records identify the sunward hold setting.");
        var mirror = WriteFile("mirror.md", "Mirror arrays track the sun across the sky.");
        await AddAssertedAsync(kb, primary);
        await AddAssertedAsync(kb, related);
        await AddAssertedAsync(kb, mirror);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", primary);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Heliostat", "system:heliostat"), "Heliostat records identify the sunward hold setting.", related);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Mirror", "system:mirror"), "Mirror arrays track the sun across the sky.", mirror);
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "uses", "system:heliostat", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "uses", "system:mirror", "Atlas controls the solar array.", primary, 1.0, "unit-test"));

        var graphStore = new SqliteGraphStore(database);
        var events = await graphStore.GetNodesByKindAsync(NodeKinds.Event);
        Assert.Equal(2, events.Count);
        // Identify the two event nodes by their object metadata instead of key internals.
        KbNode? oldNode = null;
        KbNode? newNode = null;
        foreach (var candidate in events)
        {
            var metadata = await graphStore.GetNodeMetadataAsync(candidate.Id);
            if (metadata.GetValueOrDefault("event.object") == "system:heliostat")
            {
                oldNode = candidate;
            }
            else if (metadata.GetValueOrDefault("event.object") == "system:mirror")
            {
                newNode = candidate;
            }
        }

        Assert.NotNull(oldNode);
        Assert.NotNull(newNode);

        // Age the old assertion so it would be due, then supersede it.
        await graphStore.StampNodeAssertionAsync(oldNode.Id, DateTimeOffset.UtcNow.AddDays(-2));
        Assert.Contains(await kb.GetDueForReviewAsync(DateTimeOffset.UtcNow.AddDays(-1)), assertion => assertion.NodeId == oldNode.Id);

        await kb.SupersedeAssertionAsync(oldNode.Id, newNode.Id);

        var edges = await graphStore.GetEdgesForNodesAsync(new[] { oldNode.Id });
        Assert.Contains(edges, edge => edge.Kind == EdgeKinds.Supersedes && edge.SourceNodeId == newNode.Id && edge.TargetNodeId == oldNode.Id);
        var oldMetadata = await graphStore.GetNodeMetadataAsync(oldNode.Id);
        Assert.Equal(newNode.Id.ToString(), oldMetadata.GetValueOrDefault("superseded-by-node-id"));
        Assert.DoesNotContain(await kb.GetDueForReviewAsync(DateTimeOffset.UtcNow.AddDays(-1)), assertion => assertion.NodeId == oldNode.Id);

        await Assert.ThrowsAsync<ArgumentException>(() => kb.SupersedeAssertionAsync(newNode.Id, newNode.Id));
        var documentNode = await graphStore.GetNodeAsync(NodeKinds.Document, Path.GetFullPath(primary));
        Assert.NotNull(documentNode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => kb.SupersedeAssertionAsync(documentNode.Id, newNode.Id));
    }

    [Fact]
    public async Task ListChangesSince_ReportsDocumentsAndAssertionsAddedAfterWatermark()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var source = WriteFile("feed.md", "Atlas controls the solar array.");
        await AddAssertedAsync(kb, source);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", source);

        // A watermark before everything reports the document and the assertion, oldest first.
        var feed = await kb.ListChangesSinceAsync(DateTimeOffset.UtcNow.AddMinutes(-5));
        var documentChange = Assert.Single(feed, change => change.Kind == KbChangeKinds.DocumentChanged);
        Assert.Equal(Path.GetFullPath(source), documentChange.Document?.SourcePath);
        Assert.Null(documentChange.Assertion);
        var added = Assert.Single(feed, change => change.Kind == KbChangeKinds.AssertionAdded);
        Assert.Equal("system:atlas", added.Assertion?.Key);
        Assert.Equal("Atlas controls the solar array.", added.Assertion?.Evidence);
        Assert.Null(added.Document);
        Assert.True(feed[0].ChangedUtc <= feed[^1].ChangedUtc);

        // A watermark at the newest change leaves nothing: the feed is incremental.
        var latest = feed.Max(change => change.ChangedUtc);
        Assert.Empty(await kb.ListChangesSinceAsync(latest));

        // Updating the document re-stages it: the staged version and its withdrawn
        // assertion stay out of the feed until extraction is asserted again.
        File.WriteAllText(source, "Atlas controls the solar array and the mirror field.");
        await kb.UpdateDocumentAsync(source);
        Assert.Empty(await kb.ListChangesSinceAsync(latest));

        await AssertZeroAsync(kb, source);
        var afterUpdate = await kb.ListChangesSinceAsync(latest);
        var updated = Assert.Single(afterUpdate);
        Assert.Equal(KbChangeKinds.DocumentChanged, updated.Kind);
        Assert.True(updated.ChangedUtc > latest);
    }

    [Fact]
    public async Task ListChangesSince_ReportsVerificationAndSupersedeAtTheirOwnMoments()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var oldSource = WriteFile("old-feed.md", "Zephyr lanterns guide the harbor ferries at night.");
        var newSource = WriteFile("new-feed.md", "Quill lanterns guide the harbor ferries at dusk.");
        await AddAssertedAsync(kb, oldSource);
        await AddAssertedAsync(kb, newSource);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Zephyr", "system:zephyr"), "Zephyr lanterns guide the harbor ferries at night.", oldSource);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Quill", "system:quill"), "Quill lanterns guide the harbor ferries at dusk.", newSource);

        var graphStore = new SqliteGraphStore(database);
        var oldNode = await graphStore.GetNodeAsync(NodeKinds.Entity, "system:zephyr");
        var newNode = await graphStore.GetNodeAsync(NodeKinds.Entity, "system:quill");
        Assert.NotNull(oldNode);
        Assert.NotNull(newNode);

        // Verify after a watermark taken once everything above exists: the verification
        // is the only change after it, reported at its own moment rather than the
        // assertion's, and the earlier registration is not re-reported.
        var beforeVerify = DateTimeOffset.UtcNow;
        await kb.VerifyAssertionAsync(oldNode.Id);
        var afterVerify = await kb.ListChangesSinceAsync(beforeVerify);
        var verified = Assert.Single(afterVerify);
        Assert.Equal(KbChangeKinds.AssertionVerified, verified.Kind);
        Assert.Equal(oldNode.Id, verified.Assertion?.NodeId);
        Assert.True(verified.ChangedUtc >= beforeVerify);

        // Superseding after a fresh watermark reports only the supersede, for the
        // replaced assertion, linked to its replacement.
        var beforeSupersede = DateTimeOffset.UtcNow;
        await kb.SupersedeAssertionAsync(oldNode.Id, newNode.Id);
        var afterSupersede = await kb.ListChangesSinceAsync(beforeSupersede);
        var superseded = Assert.Single(afterSupersede);
        Assert.Equal(KbChangeKinds.AssertionSuperseded, superseded.Kind);
        Assert.Equal(oldNode.Id, superseded.Assertion?.NodeId);
        Assert.Equal(newNode.Id, superseded.Assertion?.SupersededByNodeId);
        Assert.True(superseded.ChangedUtc >= beforeSupersede);
    }

    [Fact]
    public async Task ListConflicts_ReportsSameSubjectAndPredicateWithDifferentObjects()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("conflict-primary.md", "Atlas controls the solar array.");
        var related = WriteFile("conflict-related.md", "Heliostat records identify the sunward hold setting.");
        var mirror = WriteFile("conflict-mirror.md", "Mirror arrays track the sun across the sky.");
        await AddAssertedAsync(kb, primary);
        await AddAssertedAsync(kb, related);
        await AddAssertedAsync(kb, mirror);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", primary);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Heliostat", "system:heliostat"), "Heliostat records identify the sunward hold setting.", related);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Mirror", "system:mirror"), "Mirror arrays track the sun across the sky.", mirror);

        // No relationships yet: no conflicts.
        Assert.Empty(await kb.ListConflictsAsync());

        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "is located in", "system:heliostat", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        // A single claim cannot conflict with itself.
        Assert.Empty(await kb.ListConflictsAsync());

        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "is located in", "system:mirror", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        // A different predicate on the same subject is a different claim, not a conflict.
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "orbits", "system:heliostat", "Atlas controls the solar array.", primary, 1.0, "unit-test"));

        var conflict = Assert.Single(await kb.ListConflictsAsync());
        Assert.Equal("system:atlas", conflict.SubjectKey);
        Assert.Equal("is located in", conflict.Predicate);
        Assert.Equal(
            new[] { "system:heliostat", "system:mirror" },
            new[] { conflict.First.ObjectKey, conflict.Second.ObjectKey }.OrderBy(key => key).ToArray());
        // Both sides carry their evidence, so a verifier can settle the pair in place.
        Assert.Equal("Atlas controls the solar array.", conflict.First.Evidence);
        Assert.Equal("unit-test", conflict.First.Provenance);
    }

    [Fact]
    public async Task ListConflicts_MultiValuedAndDemotedPredicatesWithDifferentObjects_AreNotConflicts()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("conflict3-primary.md", "Atlas controls the solar array.");
        var related = WriteFile("conflict3-related.md", "Heliostat records identify the sunward hold setting.");
        var mirror = WriteFile("conflict3-mirror.md", "Mirror arrays track the sun across the sky.");
        await AddAssertedAsync(kb, primary);
        await AddAssertedAsync(kb, related);
        await AddAssertedAsync(kb, mirror);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", primary);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Heliostat", "system:heliostat"), "Heliostat records identify the sunward hold setting.", related);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Mirror", "system:mirror"), "Mirror arrays track the sun across the sky.", mirror);

        // Multi-valued: one subject can use many things without contradiction.
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "uses", "system:heliostat", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "uses", "system:mirror", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        // moved_to was demoted from single-valued by the step (3) eval: a
        // temporal migration names two objects over time, not a contradiction.
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "moved to", "system:heliostat", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "moved to", "system:mirror", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        // An unmapped (provisional) spelling never feeds conflict logic either.
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "orbits", "system:heliostat", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "orbits", "system:mirror", "Atlas controls the solar array.", primary, 1.0, "unit-test"));

        Assert.Empty(await kb.ListConflictsAsync());
    }

    [Fact]
    public async Task ListConflicts_DifferentSpellingsOfOneCanonicalPredicate_StillMeet()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("conflict4-primary.md", "Atlas controls the solar array.");
        var related = WriteFile("conflict4-related.md", "Heliostat records identify the sunward hold setting.");
        var mirror = WriteFile("conflict4-mirror.md", "Mirror arrays track the sun across the sky.");
        await AddAssertedAsync(kb, primary);
        await AddAssertedAsync(kb, related);
        await AddAssertedAsync(kb, mirror);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", primary);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Heliostat", "system:heliostat"), "Heliostat records identify the sunward hold setting.", related);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Mirror", "system:mirror"), "Mirror arrays track the sun across the sky.", mirror);

        // "lives in" and "is located in" are two spellings of located_in.
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "lives in", "system:heliostat", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "is located in", "system:mirror", "Atlas controls the solar array.", primary, 1.0, "unit-test"));

        Assert.Single(await kb.ListConflictsAsync());
    }

    [Fact]
    public void CanonicalPredicates_ResolvesAliasesPatternsAndSingleValuedSet()
    {
        Assert.Equal("located_in", CanonicalPredicates.Resolve("is located in"));
        Assert.Equal("located_in", CanonicalPredicates.Resolve("Lives In"));
        Assert.Equal("directed", CanonicalPredicates.Resolve("was directed by"));
        Assert.Equal("created", CanonicalPredicates.Resolve("built the first version of"));
        Assert.Equal("moved_to", CanonicalPredicates.Resolve("moved to"));
        Assert.Null(CanonicalPredicates.Resolve("orbits"));
        Assert.Null(CanonicalPredicates.Resolve(null));
        Assert.True(CanonicalPredicates.IsSingleValuedPredicate("is located in"));
        Assert.True(CanonicalPredicates.IsSingleValuedPredicate("held at"));
        Assert.False(CanonicalPredicates.IsSingleValuedPredicate("moved to"));
        Assert.False(CanonicalPredicates.IsSingleValuedPredicate("uses"));
        Assert.Equal(
            new[] { "held_at", "is_a", "located_in", "spouse_of" },
            CanonicalPredicates.SingleValuedCanonicals.OrderBy(name => name).ToArray());
    }

    [Fact]
    public async Task ListConflicts_SupersededAssertionDropsOut_AndBothStayStored()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("conflict2-primary.md", "Atlas controls the solar array.");
        var related = WriteFile("conflict2-related.md", "Heliostat records identify the sunward hold setting.");
        var mirror = WriteFile("conflict2-mirror.md", "Mirror arrays track the sun across the sky.");
        await AddAssertedAsync(kb, primary);
        await AddAssertedAsync(kb, related);
        await AddAssertedAsync(kb, mirror);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", primary);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Heliostat", "system:heliostat"), "Heliostat records identify the sunward hold setting.", related);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Mirror", "system:mirror"), "Mirror arrays track the sun across the sky.", mirror);
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "is located in", "system:heliostat", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "is located in", "system:mirror", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        Assert.Single(await kb.ListConflictsAsync());

        var graphStore = new SqliteGraphStore(database);
        var events = await graphStore.GetNodesByKindAsync(NodeKinds.Event);
        Assert.Equal(2, events.Count);
        KbNode? oldNode = null;
        KbNode? newNode = null;
        foreach (var candidate in events)
        {
            var metadata = await graphStore.GetNodeMetadataAsync(candidate.Id);
            if (metadata.GetValueOrDefault("event.object") == "system:heliostat")
            {
                oldNode = candidate;
            }
            else if (metadata.GetValueOrDefault("event.object") == "system:mirror")
            {
                newNode = candidate;
            }
        }

        Assert.NotNull(oldNode);
        Assert.NotNull(newNode);
        await kb.SupersedeAssertionAsync(oldNode.Id, newNode.Id);

        // The superseded claim is history: the conflict is settled, and nothing was deleted.
        Assert.Empty(await kb.ListConflictsAsync());
        Assert.Equal(2, (await graphStore.GetNodesByKindAsync(NodeKinds.Event)).Count);
    }

    [Fact]
    public async Task Search_ReportsFreshness_AndExcludesSupersededAssertionEvidenceByDefault()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var oldSource = WriteFile("old.md", "Zephyr lanterns guide the harbor ferries at night.");
        var newSource = WriteFile("new.md", "Quill lanterns guide the harbor ferries at dusk.");
        var plainSource = WriteFile("plain.md", "Harbor ferries publish their sailing times each morning.");
        await AddAssertedAsync(kb, oldSource);
        await AddAssertedAsync(kb, newSource);
        await AddAssertedAsync(kb, plainSource);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Zephyr", "system:zephyr"), "Zephyr lanterns guide the harbor ferries at night.", oldSource);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Quill", "system:quill"), "Quill lanterns guide the harbor ferries at dusk.", newSource);

        var graphStore = new SqliteGraphStore(database);
        var oldNode = await graphStore.GetNodeAsync(NodeKinds.Entity, "system:zephyr");
        var newNode = await graphStore.GetNodeAsync(NodeKinds.Entity, "system:quill");
        Assert.NotNull(oldNode);
        Assert.NotNull(newNode);
        await kb.SupersedeAssertionAsync(oldNode.Id, newNode.Id);

        // The superseded mention's evidence chunk is excluded by default.
        var defaultResults = await kb.SearchAsync("Zephyr lanterns guide the harbor ferries at night.", topK: 5);
        Assert.DoesNotContain(defaultResults, result => result.SourcePath == Path.GetFullPath(oldSource));

        // Opting in returns it, flagged superseded and carrying its stamps.
        var included = await kb.SearchAsync("Zephyr lanterns guide the harbor ferries at night.", topK: 5, includeSuperseded: true);
        var oldHit = Assert.Single(included, result => result.SourcePath == Path.GetFullPath(oldSource));
        Assert.True(oldHit.IsSuperseded);
        Assert.NotNull(oldHit.AssertedUtc);
        Assert.NotNull(oldHit.LastVerifiedUtc);
        Assert.False(oldHit.AssertedUtcIsBackfilled);
        Assert.NotNull(oldHit.DocumentUpdatedUtc);

        // A live assertion's evidence hit stays, carrying stamps and not flagged.
        var live = await kb.SearchAsync("Quill lanterns guide the harbor ferries at dusk.", topK: 5);
        var newHit = Assert.Single(live, result => result.SourcePath == Path.GetFullPath(newSource));
        Assert.False(newHit.IsSuperseded);
        Assert.NotNull(newHit.AssertedUtc);
        Assert.NotNull(newHit.LastVerifiedUtc);
        Assert.NotNull(newHit.DocumentUpdatedUtc);

        // A chunk carrying no assertion keeps null stamps and is never excluded.
        var plain = await kb.SearchAsync("Harbor ferries publish their sailing times each morning.", topK: 5);
        var plainHit = Assert.Single(plain, result => result.SourcePath == Path.GetFullPath(plainSource));
        Assert.False(plainHit.IsSuperseded);
        Assert.Null(plainHit.AssertedUtc);
        Assert.Null(plainHit.LastVerifiedUtc);
        Assert.NotNull(plainHit.DocumentUpdatedUtc);
    }

    [Fact]
    public async Task GraphSearch_ExcludesSupersededAssertionEvidenceByDefault()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var oldSource = WriteFile("old.md", "Zephyr lanterns guide the harbor ferries at night.");
        var newSource = WriteFile("new.md", "Quill lanterns guide the harbor ferries at dusk.");
        await AddAssertedAsync(kb, oldSource);
        await AddAssertedAsync(kb, newSource);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Zephyr", "system:zephyr"), "Zephyr lanterns guide the harbor ferries at night.", oldSource);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Quill", "system:quill"), "Quill lanterns guide the harbor ferries at dusk.", newSource);

        var graphStore = new SqliteGraphStore(database);
        var oldNode = await graphStore.GetNodeAsync(NodeKinds.Entity, "system:zephyr");
        var newNode = await graphStore.GetNodeAsync(NodeKinds.Entity, "system:quill");
        Assert.NotNull(oldNode);
        Assert.NotNull(newNode);
        await kb.SupersedeAssertionAsync(oldNode.Id, newNode.Id);

        var defaultResults = await kb.GraphSearchAsync("Zephyr lanterns guide the harbor ferries at night.", topK: 5, depth: 1);
        Assert.DoesNotContain(defaultResults, result => result.SourcePath == Path.GetFullPath(oldSource));

        var included = await kb.GraphSearchAsync("Zephyr lanterns guide the harbor ferries at night.", topK: 5, depth: 1, includeSuperseded: true);
        var oldHit = Assert.Single(included, result => result.SourcePath == Path.GetFullPath(oldSource));
        Assert.True(oldHit.IsSuperseded);
        Assert.NotNull(oldHit.AssertedUtc);
    }

    [Fact]
    public async Task Migration_BackfillsAssertionTimestamps_FromOwningDocument_AndMarksBackfilled()
    {
        var databasePath = Path.Combine(_directory, "legacy.db");
        using var database = new KbDatabase(databasePath);

        // Bring the database to the pre-freshness schema only: migration 0001 plus its history row.
        using (var create = database.CreateCommand("""
            CREATE TABLE IF NOT EXISTS MigrationHistory (Id TEXT PRIMARY KEY, AppliedUtc TEXT NOT NULL);
            """))
        {
            create.ExecuteNonQuery();
        }

        using (var first = database.CreateCommand(SqliteSchema.Migrations[0].Sql))
        {
            first.ExecuteNonQuery();
        }

        using (var record = database.CreateCommand("INSERT INTO MigrationHistory (Id, AppliedUtc) VALUES ($id, $utc);"))
        {
            record.Parameters.AddWithValue("$id", SqliteSchema.Migrations[0].Id);
            record.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
            record.ExecuteNonQuery();
        }

        var documentUpdated = new DateTimeOffset(2024, 3, 4, 5, 6, 7, TimeSpan.Zero);
        using (var insertDoc = database.CreateCommand(
            "INSERT INTO Documents (Id, SourcePath, Title, ContentHash, ContentType, UpdatedUtc) VALUES (1, 'doc.md', 'doc', 'hash', 'text/markdown', $utc);"))
        {
            insertDoc.Parameters.AddWithValue("$utc", documentUpdated.ToString("O"));
            insertDoc.ExecuteNonQuery();
        }

        using (var insertNodes = database.CreateCommand("""
            INSERT INTO Nodes (Id, Kind, Key, ChunkId, DocumentId) VALUES (1, 'chunk', 'doc.md#0', NULL, 1);
            INSERT INTO Nodes (Id, Kind, Key, ChunkId, DocumentId) VALUES (2, 'entity', 'system:atlas', NULL, NULL);
            INSERT INTO Nodes (Id, Kind, Key, ChunkId, DocumentId) VALUES (3, 'event', 'event:orphan', NULL, NULL);
            INSERT INTO Nodes (Id, Kind, Key, ChunkId, DocumentId) VALUES (4, 'document', 'doc.md', NULL, 1);
            INSERT INTO Edges (SourceNodeId, TargetNodeId, Kind, Weight) VALUES (1, 2, 'mentions', 1.0);
            """))
        {
            insertNodes.ExecuteNonQuery();
        }

        SqliteSchema.Apply(database.Connection);

        var graphStore = new SqliteGraphStore(database);

        var entity = await graphStore.GetNodeAsync(NodeKinds.Entity, "system:atlas");
        Assert.NotNull(entity);
        Assert.Equal(documentUpdated, entity.AssertedUtc);
        Assert.Equal(entity.AssertedUtc, entity.LastVerifiedUtc);
        Assert.True(entity.AssertedUtcIsBackfilled);

        // No owning document can be reached, so the migration time is the estimate; still marked.
        var orphanEvent = await graphStore.GetNodeAsync(NodeKinds.Event, "event:orphan");
        Assert.NotNull(orphanEvent);
        Assert.NotNull(orphanEvent.AssertedUtc);
        Assert.True(orphanEvent.AssertedUtc > documentUpdated);
        Assert.Equal(orphanEvent.AssertedUtc, orphanEvent.LastVerifiedUtc);
        Assert.True(orphanEvent.AssertedUtcIsBackfilled);

        // Non-assertion nodes are not stamped or marked.
        var documentNode = await graphStore.GetNodeAsync(NodeKinds.Document, "doc.md");
        Assert.NotNull(documentNode);
        Assert.Null(documentNode.AssertedUtc);
        Assert.Null(documentNode.LastVerifiedUtc);
        Assert.False(documentNode.AssertedUtcIsBackfilled);
    }
    private static KbAssertionManifest AtlasManifest() => new(
        new[]
        {
            new KbManifestEntity("system:atlas", "system", "Atlas", "Atlas controls the solar array.", "stated", 0.95),
            new KbManifestEntity("system:heliostat", "system", "Heliostat", "Heliostat records identify the sunward hold setting.", "stated", 0.9)
        },
        new[]
        {
            new KbManifestRelationship("system:atlas", "uses", "system:heliostat", "Atlas controls the solar array.", "inferred", 0.6)
        });

    [Fact]
    public async Task Stage_StagedDocumentIsInvisibleUntilAsserted()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var source = WriteFile("staged.md", "Atlas controls the solar array. Heliostat records identify the sunward hold setting.");
        var staged = await kb.StageDocumentAsync(source);

        Assert.Equal(KbDocumentStates.Staged, staged.Document.State);
        Assert.Equal("staged", staged.Outcome);
        Assert.Empty(await kb.SearchAsync("Atlas solar array", topK: 5));
        Assert.Empty(await kb.GraphSearchAsync("Atlas solar array", topK: 5, depth: 1));
        Assert.Empty(await kb.ListEntitiesAsync());
        Assert.Empty(await kb.ListConflictsAsync());
        Assert.Empty(await kb.GetDueForReviewAsync(DateTimeOffset.UtcNow.AddDays(1)));
        Assert.Empty(await kb.ListChangesSinceAsync(DateTimeOffset.UtcNow.AddMinutes(-5)));

        var stagedList = await kb.ListStagedDocumentsAsync();
        var stagedDoc = Assert.Single(stagedList);
        Assert.Equal(staged.Document.Id, stagedDoc.Id);
        Assert.Contains("awaiting extraction", stagedDoc.StagedReason);
        var status = await kb.GetIndexingStatusAsync();
        Assert.Equal(1, status.StagedCount);
        Assert.Equal(0, status.AssertedCount);

        // Re-adding unchanged staged content is a no-op that stays staged.
        var again = await kb.StageDocumentAsync(source);
        Assert.Equal("unchanged-staged", again.Outcome);
        Assert.Equal(KbDocumentStates.Staged, again.Document.State);

        // Standalone enrichment cannot bypass the assert intake path.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => kb.RegisterEntityAsync(
            new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", source));
        Assert.Contains("kb assert", error.Message);
    }

    [Fact]
    public async Task Assert_RegistersAtomicallyAndMakesDocumentVisible()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("primary.md", "Atlas controls the solar array.");
        var related = WriteFile("related.md", "Heliostat records identify the sunward hold setting.");
        await kb.AddDocumentAsync(primary);
        await kb.AddDocumentAsync(related);
        await kb.AssertDocumentAsync(related, new KbAssertionManifest(
            new[] { new KbManifestEntity("system:heliostat", "system", "Heliostat", "Heliostat records identify the sunward hold setting.", "stated", 0.9) },
            Array.Empty<KbManifestRelationship>()));

        // Relationship endpoint resolves against the already-registered live entity.
        var result = await kb.AssertDocumentAsync(primary, new KbAssertionManifest(
            new[] { new KbManifestEntity("system:atlas", "system", "Atlas", "Atlas controls the solar array.", "stated", 0.95) },
            new[] { new KbManifestRelationship("system:atlas", "uses", "system:heliostat", "Atlas controls the solar array.", "inferred", 0.6) }));

        Assert.Equal(KbDocumentStates.Asserted, result.Document.State);
        Assert.NotNull(result.Document.AssertedUtc);
        Assert.Equal(1, result.EntityCount);
        Assert.Equal(1, result.RelationshipCount);
        Assert.Equal(2, (await kb.ListEntitiesAsync()).Count);
        Assert.NotEmpty(await kb.SearchAsync("Atlas solar array", topK: 5));
        var graph = await kb.GraphSearchAsync("Atlas solar array", topK: 1, depth: 1);
        Assert.Contains(graph, hit => hit.SourcePath == Path.GetFullPath(related) && hit.FromGraphExpansion);
        Assert.Empty(await kb.ListStagedDocumentsAsync());

        // Unchanged asserted document re-adds as a no-op success.
        var again = await kb.StageDocumentAsync(primary);
        Assert.Equal("unchanged-asserted", again.Outcome);
    }

    [Fact]
    public async Task Assert_SalienceRoundTripsOnRelationshipEvent_AbsentSalienceStaysUnclassified()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var source = WriteFile("salience.md", "Atlas controls the solar array. Heliostat records identify the sunward hold setting.");
        await kb.AddDocumentAsync(source);
        await kb.AssertDocumentAsync(source, new KbAssertionManifest(
            new[]
            {
                new KbManifestEntity("system:atlas", "system", "Atlas", "Atlas controls the solar array.", "stated", 0.95),
                new KbManifestEntity("system:heliostat", "system", "Heliostat", "Heliostat records identify the sunward hold setting.", "stated", 0.9)
            },
            new[]
            {
                new KbManifestRelationship("system:atlas", "uses", "system:heliostat", "Atlas controls the solar array.", "stated", 0.95,
                    new KbManifestSalience("durable", 1.0, "joel-durable-bar@1")),
                new KbManifestRelationship("system:heliostat", "monitors", "system:atlas", "Heliostat records identify the sunward hold setting.", "stated", 0.9)
            }));

        var assertions = await kb.GetDueForReviewAsync(DateTimeOffset.UtcNow.AddDays(1));
        var durable = Assert.Single(assertions, assertion => assertion.Predicate == "uses");
        Assert.Equal("durable", durable.SalienceTier);
        Assert.Equal(1.0, durable.SalienceWeight);
        Assert.Equal("joel-durable-bar@1", durable.SalienceProfile);

        // No salience block: nothing stored, and consumers treat the
        // instance as unclassified (contextual weight).
        var unclassified = Assert.Single(assertions, assertion => assertion.Predicate == "monitors");
        Assert.Null(unclassified.SalienceTier);
        Assert.Null(unclassified.SalienceWeight);
        Assert.Null(unclassified.SalienceProfile);
        Assert.Equal(KbSalience.ContextualWeight, GraphTrailScoring.SalienceFactor(unclassified.SalienceWeight));

        // Entities never carry salience.
        Assert.All(assertions.Where(assertion => assertion.Kind == "entity"),
            assertion =>
            {
                Assert.Null(assertion.SalienceTier);
                Assert.Null(assertion.SalienceWeight);
            });
    }

    [Fact]
    public async Task Assert_InvalidTierOrMismatchedSalienceWeightIsRejected_OverrideNoteIsAccepted()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var source = WriteFile("salience-invalid.md", "Atlas controls the solar array. Heliostat records identify the sunward hold setting.");
        await kb.AddDocumentAsync(source);

        KbAssertionManifest ManifestWith(KbManifestSalience salience) => AtlasManifest() with
        {
            Relationships = new[]
            {
                new KbManifestRelationship("system:atlas", "uses", "system:heliostat", "Atlas controls the solar array.", "stated", 0.95, salience)
            }
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            kb.AssertDocumentAsync(source, ManifestWith(new KbManifestSalience("eternal", 1.0, "joel-durable-bar@1"))));
        Assert.Contains("salience tier", error.Message);

        error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            kb.AssertDocumentAsync(source, ManifestWith(new KbManifestSalience("durable", 0.5, "joel-durable-bar@1"))));
        Assert.Contains("does not match tier", error.Message);

        // Nothing registered by the rejected asserts; the document stays staged.
        Assert.Empty(await kb.ListEntitiesAsync());
        Assert.Single(await kb.ListStagedDocumentsAsync());

        // The same mismatch asserts cleanly with an explicit override note.
        var result = await kb.AssertDocumentAsync(source, ManifestWith(
            new KbManifestSalience("durable", 0.5, "joel-durable-bar@1", "durable rule recorded in a passing status note")));
        Assert.Equal(KbDocumentStates.Asserted, result.Document.State);
        var assertions = await kb.GetDueForReviewAsync(DateTimeOffset.UtcNow.AddDays(1));
        var stored = Assert.Single(assertions, assertion => assertion.Predicate == "uses");
        Assert.Equal("durable", stored.SalienceTier);
        Assert.Equal(0.5, stored.SalienceWeight);
    }

    [Fact]
    public async Task GraphSearch_ChoreSalienceTrailStillSurfaces()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("chore-primary.md", "Atlas controls the solar array.");
        var related = WriteFile("chore-related.md", "Heliostat records identify the sunward hold setting.");
        await kb.AddDocumentAsync(primary);
        await kb.AddDocumentAsync(related);
        await kb.AssertDocumentAsync(related, new KbAssertionManifest(
            new[] { new KbManifestEntity("system:heliostat", "system", "Heliostat", "Heliostat records identify the sunward hold setting.", "stated", 0.9) },
            Array.Empty<KbManifestRelationship>()));
        // The only trail to the related chunk rides a chore-tier edge:
        // salience deprioritizes it in scoring but never filters it out.
        await kb.AssertDocumentAsync(primary, new KbAssertionManifest(
            new[] { new KbManifestEntity("system:atlas", "system", "Atlas", "Atlas controls the solar array.", "stated", 0.95) },
            new[]
            {
                new KbManifestRelationship("system:atlas", "uses", "system:heliostat", "Atlas controls the solar array.", "stated", 0.95,
                    new KbManifestSalience("chore", 0.2, "joel-durable-bar@1"))
            }));

        var graph = await kb.GraphSearchAsync("Atlas solar array", topK: 1, depth: 1);

        var graphHit = Assert.Single(graph, result => result.SourcePath == Path.GetFullPath(related));
        Assert.True(graphHit.FromGraphExpansion);
        Assert.Equal("system:atlas \u2192 uses \u2192 system:heliostat", graphHit.GraphTrail);
        Assert.True(graphHit.Score > 0);
    }

    [Fact]
    public async Task Assert_BadEvidence_RollsBackAndStaysStagedWithReason()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var source = WriteFile("bad-evidence.md", "Atlas controls the solar array. Heliostat records identify the sunward hold setting.");
        await kb.AddDocumentAsync(source);

        var manifest = AtlasManifest() with
        {
            Relationships = new[]
            {
                new KbManifestRelationship("system:atlas", "uses", "system:heliostat", "This sentence is not in the document.", "stated", 0.9)
            }
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => kb.AssertDocumentAsync(source, manifest));
        Assert.Contains("evidence was not found", error.Message);

        // Nothing registered: no entities, document still staged with the reason.
        Assert.Empty(await kb.ListEntitiesAsync());
        Assert.Empty(await kb.SearchAsync("Atlas solar array", topK: 5));
        var stagedDoc = Assert.Single(await kb.ListStagedDocumentsAsync());
        Assert.Contains("evidence was not found", stagedDoc.StagedReason);

        // The same document asserts cleanly once the manifest is fixed.
        await kb.AssertDocumentAsync(source, AtlasManifest());
        Assert.Equal(2, (await kb.ListEntitiesAsync()).Count);
    }

    [Fact]
    public async Task Assert_InferredConfidenceCapAndClassificationAreEnforced()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var source = WriteFile("inferred.md", "Atlas controls the solar array.");
        await kb.AddDocumentAsync(source);

        var overCap = new KbAssertionManifest(
            new[] { new KbManifestEntity("system:atlas", "system", "Atlas", "Atlas controls the solar array.", "inferred", 0.71) },
            Array.Empty<KbManifestRelationship>());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => kb.AssertDocumentAsync(source, overCap));
        Assert.Contains("inferred cap", error.Message);

        var unclassified = new KbAssertionManifest(
            new[] { new KbManifestEntity("system:atlas", "system", "Atlas", "Atlas controls the solar array.", null, 0.9) },
            Array.Empty<KbManifestRelationship>());
        error = await Assert.ThrowsAsync<InvalidOperationException>(() => kb.AssertDocumentAsync(source, unclassified));
        Assert.Contains("assertionType", error.Message);

        Assert.Single(await kb.ListStagedDocumentsAsync());
        Assert.Empty(await kb.ListEntitiesAsync());

        // Inferred at the cap is accepted.
        await kb.AssertDocumentAsync(source, new KbAssertionManifest(
            new[] { new KbManifestEntity("system:atlas", "system", "Atlas", "Atlas controls the solar array.", "inferred", 0.7) },
            Array.Empty<KbManifestRelationship>()));
        Assert.Single(await kb.ListEntitiesAsync());
    }

    [Fact]
    public async Task Assert_ZeroAssertionsRequireExplicitReason()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var source = WriteFile("plain.md", "Harbor ferries publish their sailing times each morning.");
        await kb.AddDocumentAsync(source);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => kb.AssertDocumentAsync(
            source, new KbAssertionManifest(Array.Empty<KbManifestEntity>(), Array.Empty<KbManifestRelationship>())));
        Assert.Contains("noAssertionsReason", error.Message);
        Assert.Single(await kb.ListStagedDocumentsAsync());

        var result = await kb.AssertDocumentAsync(
            source, KbAssertionManifest.Empty("timetable notice with no extractable entities or relationships"));
        Assert.Equal(KbDocumentStates.Asserted, result.Document.State);
        Assert.Equal("timetable notice with no extractable entities or relationships", result.NoAssertionsReason);
        Assert.NotEmpty(await kb.SearchAsync("Harbor ferries sailing times", topK: 5));
    }

    [Fact]
    public async Task Assert_AliasCollisionIsRejectedWithExistingKeySuggestion()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var bob = WriteFile("bob.md", "Bob Tagart authorized Electronic Arts.");
        await kb.AddDocumentAsync(bob);
        await kb.AssertDocumentAsync(bob, new KbAssertionManifest(
            new[] { new KbManifestEntity("person:bob tagart", "person", "Bob Tagart", "Bob Tagart authorized Electronic Arts.", "stated", 0.95) },
            Array.Empty<KbManifestRelationship>()));

        var duplicate = WriteFile("duplicate.md", "Bob Tagart signed the ledger.");
        await kb.AddDocumentAsync(duplicate);

        // Same entity under a differently-separated key: rejected, existing key suggested.
        var keyCollision = new KbAssertionManifest(
            new[] { new KbManifestEntity("person:bob-tagart", "person", "Bob Tagart", "Bob Tagart signed the ledger.", "stated", 0.9) },
            Array.Empty<KbManifestRelationship>());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => kb.AssertDocumentAsync(duplicate, keyCollision));
        Assert.Contains("person:bob tagart", error.Message);
        Assert.Contains("collides", error.Message);

        // Same surface under a new key: also rejected with the existing key.
        var surfaceCollision = new KbAssertionManifest(
            new[] { new KbManifestEntity("person:robert tagart", "person", "Bob Tagart", "Bob Tagart signed the ledger.", "stated", 0.9) },
            Array.Empty<KbManifestRelationship>());
        error = await Assert.ThrowsAsync<InvalidOperationException>(() => kb.AssertDocumentAsync(duplicate, surfaceCollision));
        Assert.Contains("person:bob tagart", error.Message);

        Assert.Single(await kb.ListEntitiesAsync());
        Assert.Single(await kb.ListStagedDocumentsAsync());

        // Using the existing key asserts cleanly and adds a second live source.
        await kb.AssertDocumentAsync(duplicate, new KbAssertionManifest(
            new[] { new KbManifestEntity("person:bob tagart", "person", "Bob Tagart", "Bob Tagart signed the ledger.", "stated", 0.9) },
            Array.Empty<KbManifestRelationship>()));
        Assert.Single(await kb.ListEntitiesAsync());
    }

    [Fact]
    public async Task ChangedDocument_SupersedesPriorAssertionsAndRestagesUntilReasserted()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("changing.md", "Atlas controls the solar array. Heliostat records identify the sunward hold setting.");
        var shared = WriteFile("shared.md", "Atlas also guides the harbor ferries.");
        await kb.AddDocumentAsync(primary);
        await kb.AssertDocumentAsync(primary, AtlasManifest());
        await kb.AddDocumentAsync(shared);
        await kb.AssertDocumentAsync(shared, new KbAssertionManifest(
            new[] { new KbManifestEntity("system:atlas", "system", "Atlas", "Atlas also guides the harbor ferries.", "stated", 0.9) },
            Array.Empty<KbManifestRelationship>()));
        Assert.Equal(2, (await kb.ListEntitiesAsync()).Count);

        // Change the primary document: it re-stages, its relationship and the
        // heliostat entity withdraw, but Atlas stays live through the shared doc.
        File.WriteAllText(primary, "Atlas controls the mirror field now. Zephyr records identify the night setting.");
        var restaged = await kb.StageDocumentAsync(primary);
        Assert.Equal(KbDocumentStates.Staged, restaged.Document.State);
        Assert.Contains("changed", restaged.Document.StagedReason);

        var entities = await kb.ListEntitiesAsync();
        Assert.Contains(entities, entity => entity.Key == "system:atlas");
        Assert.DoesNotContain(entities, entity => entity.Key == "system:heliostat");
        Assert.Empty(await kb.ListConflictsAsync());
        Assert.DoesNotContain(
            await kb.SearchAsync("Atlas mirror field", topK: 5),
            hit => hit.SourcePath == Path.GetFullPath(primary));
        Assert.DoesNotContain(
            await kb.GraphSearchAsync("Atlas harbor ferries", topK: 5, depth: 2),
            hit => hit.SourcePath == Path.GetFullPath(primary));
        var due = await kb.GetDueForReviewAsync(DateTimeOffset.UtcNow.AddDays(1));
        Assert.DoesNotContain(due, assertion => assertion.Key == "system:heliostat");
        Assert.DoesNotContain(due, assertion => assertion.Predicate == "uses");

        // Re-asserting against the new content completes indexing again.
        await kb.AssertDocumentAsync(primary, new KbAssertionManifest(
            new[]
            {
                new KbManifestEntity("system:atlas", "system", "Atlas", "Atlas controls the mirror field now.", "stated", 0.95),
                new KbManifestEntity("system:zephyr", "system", "Zephyr", "Zephyr records identify the night setting.", "stated", 0.9)
            },
            new[]
            {
                new KbManifestRelationship("system:atlas", "uses", "system:zephyr", "Atlas controls the mirror field now.", "inferred", 0.6)
            }));
        Assert.Contains(await kb.ListEntitiesAsync(), entity => entity.Key == "system:zephyr");
        Assert.Contains(
            await kb.SearchAsync("Atlas mirror field", topK: 5),
            hit => hit.SourcePath == Path.GetFullPath(primary));
    }

    [Fact]
    public async Task LegacyDocument_BackfillAssertCompletesWithoutReembedding()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var source = WriteFile("legacy.md", "Atlas controls the solar array. Heliostat records identify the sunward hold setting.");
        await kb.AddDocumentAsync(source);

        // Simulate a pre-staged-indexing document: legacy state, visible.
        using (var command = database.CreateCommand("UPDATE Documents SET State = 'legacy', StagedReason = NULL;"))
        {
            command.ExecuteNonQuery();
        }

        var chunkIdsBefore = await ReadChunkIdsAsync(database);
        Assert.NotEmpty(await kb.SearchAsync("Atlas solar array", topK: 5));
        var status = await kb.GetIndexingStatusAsync();
        Assert.Equal(1, status.LegacyCount);

        var result = await kb.AssertDocumentAsync(source, AtlasManifest());
        Assert.Equal(KbDocumentStates.Asserted, result.Document.State);
        Assert.Equal(chunkIdsBefore, await ReadChunkIdsAsync(database));
        Assert.Equal(2, (await kb.ListEntitiesAsync()).Count);
        Assert.Equal(0, (await kb.GetIndexingStatusAsync()).LegacyCount);
    }

    private static async Task<List<long>> ReadChunkIdsAsync(KbDatabase database)
    {
        using var command = database.CreateCommand("SELECT Id FROM Chunks ORDER BY Id;");
        using var reader = await command.ExecuteReaderAsync();
        var ids = new List<long>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return ids;
    }

    [Fact]
    public async Task Migration0003_MarksExistingDocumentsLegacyAndBackfillsAssertionSources()
    {
        var databasePath = Path.Combine(_directory, "pre-staged.db");
        using var database = new KbDatabase(databasePath);

        using (var create = database.CreateCommand(
                   "CREATE TABLE IF NOT EXISTS MigrationHistory (Id TEXT PRIMARY KEY, AppliedUtc TEXT NOT NULL);"))
        {
            create.ExecuteNonQuery();
        }

        // Bring the database to the pre-staged schema (0001 + 0002) only.
        foreach (var migration in SqliteSchema.Migrations.Take(2))
        {
            using var apply = database.CreateCommand(migration.Sql);
            apply.ExecuteNonQuery();
            using var record = database.CreateCommand("INSERT INTO MigrationHistory (Id, AppliedUtc) VALUES ($id, $utc);");
            record.Parameters.AddWithValue("$id", migration.Id);
            record.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
            record.ExecuteNonQuery();
        }

        using (var seed = database.CreateCommand("""
            INSERT INTO Documents (Id, SourcePath, Title, ContentHash, ContentType, UpdatedUtc)
            VALUES (1, 'doc.md', 'doc', 'hash-1', 'text/markdown', '2026-01-01T00:00:00.0000000+00:00');
            INSERT INTO Nodes (Id, Kind, Key, ChunkId, DocumentId) VALUES (1, 'chunk', 'doc.md#0', NULL, 1);
            INSERT INTO Nodes (Id, Kind, Key, ChunkId, DocumentId) VALUES (2, 'entity', 'system:atlas', NULL, NULL);
            INSERT INTO Edges (SourceNodeId, TargetNodeId, Kind, Weight) VALUES (1, 2, 'mentions', 1.0);
            """))
        {
            seed.ExecuteNonQuery();
        }

        SqliteSchema.Apply(database.Connection);

        var store = new SqliteVectorStore(database);
        var document = await store.GetDocumentByIdAsync(1);
        Assert.NotNull(document);
        Assert.Equal(KbDocumentStates.Legacy, document.State);

        var sources = await new SqliteGraphStore(database).GetAssertionSourcesAsync(new long[] { 2 });
        var source = Assert.Single(sources);
        Assert.Equal(1, source.DocumentId);
        Assert.Equal("doc.md", source.SourcePath);
        Assert.Equal("hash-1", source.ContentHash);
        Assert.Equal(KbAssertionSourceStates.Live, source.State);
    }

    [Fact]
    public async Task GraphSearch_StagedNeighbourIsExcluded()
    {
        using var database = CreateDatabase();
        var kb = CreateKnowledgeBase(database);
        await kb.InitializeAsync();

        var primary = WriteFile("graph-primary.md", "Atlas controls the solar array.");
        var related = WriteFile("graph-related.md", "Heliostat records identify the sunward hold setting.");
        await kb.AddDocumentAsync(primary);
        await kb.AddDocumentAsync(related);
        await kb.AssertDocumentAsync(related, new KbAssertionManifest(
            new[] { new KbManifestEntity("system:heliostat", "system", "Heliostat", "Heliostat records identify the sunward hold setting.", "stated", 0.9) },
            Array.Empty<KbManifestRelationship>()));
        await kb.AssertDocumentAsync(primary, new KbAssertionManifest(
            new[] { new KbManifestEntity("system:atlas", "system", "Atlas", "Atlas controls the solar array.", "stated", 0.95) },
            new[] { new KbManifestRelationship("system:atlas", "uses", "system:heliostat", "Atlas controls the solar array.", "stated", 0.9) }));

        var before = await kb.GraphSearchAsync("Atlas solar array", topK: 1, depth: 1);
        Assert.Contains(before, hit => hit.SourcePath == Path.GetFullPath(related));

        // Changing the neighbour re-stages it; graph expansion must not reach it,
        // and the withdrawn heliostat entity leaves the live entity list.
        File.WriteAllText(related, "Heliostat records identify the moonward hold setting instead.");
        await kb.AddDocumentAsync(related);

        var after = await kb.GraphSearchAsync("Atlas solar array", topK: 5, depth: 2);
        Assert.DoesNotContain(after, hit => hit.SourcePath == Path.GetFullPath(related));
        Assert.DoesNotContain(await kb.ListEntitiesAsync(), entity => entity.Key == "system:heliostat");
    }

}
