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

        foreach (var expected in new[] { "Documents", "Chunks", "Embeddings", "Nodes", "Edges", "NodeMetadata", "Settings", "MigrationHistory" })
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

        await kb.AddDocumentAsync(WriteFile("cats.txt", "cats purr and knead blankets"));
        await kb.AddDocumentAsync(WriteFile("db.txt", "sqlite stores vectors as blobs"));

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

        await kb.AddDocumentAsync(WriteFile("a.md", "# A\n\none\n\n# B\n\ntwo\n\n# C\n\nthree\n"));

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
        await kb.AddDocumentAsync(primary);
        await kb.AddDocumentAsync(related);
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
        await kb.AddDocumentAsync(source);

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
        await kb.AddDocumentAsync(bob);
        await kb.AddDocumentAsync(record);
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
        await kb.AddDocumentAsync(source);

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
        await kb.AddDocumentAsync(primary);
        await kb.AddDocumentAsync(related);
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
        await kb.AddDocumentAsync(primary);
        await kb.AddDocumentAsync(related);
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
        await kb.AddDocumentAsync(source);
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
        await kb.AddDocumentAsync(primary);
        await kb.AddDocumentAsync(related);
        await kb.AddDocumentAsync(mirror);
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
        await kb.AddDocumentAsync(source);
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

        // Updating the document after that watermark reports the document again, alone.
        File.WriteAllText(source, "Atlas controls the solar array and the mirror field.");
        await kb.UpdateDocumentAsync(source);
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
        await kb.AddDocumentAsync(oldSource);
        await kb.AddDocumentAsync(newSource);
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
        await kb.AddDocumentAsync(primary);
        await kb.AddDocumentAsync(related);
        await kb.AddDocumentAsync(mirror);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", primary);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Heliostat", "system:heliostat"), "Heliostat records identify the sunward hold setting.", related);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Mirror", "system:mirror"), "Mirror arrays track the sun across the sky.", mirror);

        // No relationships yet: no conflicts.
        Assert.Empty(await kb.ListConflictsAsync());

        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "uses", "system:heliostat", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        // A single claim cannot conflict with itself.
        Assert.Empty(await kb.ListConflictsAsync());

        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "uses", "system:mirror", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        // A different predicate on the same subject is a different claim, not a conflict.
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "orbits", "system:heliostat", "Atlas controls the solar array.", primary, 1.0, "unit-test"));

        var conflict = Assert.Single(await kb.ListConflictsAsync());
        Assert.Equal("system:atlas", conflict.SubjectKey);
        Assert.Equal("uses", conflict.Predicate);
        Assert.Equal(
            new[] { "system:heliostat", "system:mirror" },
            new[] { conflict.First.ObjectKey, conflict.Second.ObjectKey }.OrderBy(key => key).ToArray());
        // Both sides carry their evidence, so a verifier can settle the pair in place.
        Assert.Equal("Atlas controls the solar array.", conflict.First.Evidence);
        Assert.Equal("unit-test", conflict.First.Provenance);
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
        await kb.AddDocumentAsync(primary);
        await kb.AddDocumentAsync(related);
        await kb.AddDocumentAsync(mirror);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Atlas", "system:atlas"), "Atlas controls the solar array.", primary);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Heliostat", "system:heliostat"), "Heliostat records identify the sunward hold setting.", related);
        await kb.RegisterEntityAsync(new KbEntityMention("system", "Mirror", "system:mirror"), "Mirror arrays track the sun across the sky.", mirror);
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "uses", "system:heliostat", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
        await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
            "system:atlas", "uses", "system:mirror", "Atlas controls the solar array.", primary, 1.0, "unit-test"));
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
        await kb.AddDocumentAsync(oldSource);
        await kb.AddDocumentAsync(newSource);
        await kb.AddDocumentAsync(plainSource);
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
        await kb.AddDocumentAsync(oldSource);
        await kb.AddDocumentAsync(newSource);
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
}
