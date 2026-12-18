using System.CommandLine;
using System.Text.Json;
using Chimpiler.Kb;
using Chimpiler.Kb.Abstractions;
using Chimpiler.Kb.Embeddings;
using Chimpiler.Kb.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Chimpiler;

/// <summary>Builds the `chimpiler kb` command tree.</summary>
internal static class KbCommandFactory
{
    public static Command Create()
    {
        var kbCommand = new Command("kb", "Agent-ready, local GraphRAG knowledge base backed by SQLite");

        var dbOption = new Option<string>(
            name: "--db",
            description: "Path to the knowledge base SQLite database",
            getDefaultValue: () => KnowledgeBaseOptions.DefaultDatabaseFile);
        dbOption.AddAlias("-d");

        var modelOption = new Option<string?>(
            name: "--model",
            description: "Embedding model id to use (e.g. 'default', 'bge-small-en-v1.5'). Omit to use the built-in offline hash provider.",
            getDefaultValue: () => null);

        kbCommand.AddGlobalOption(dbOption);
        kbCommand.AddGlobalOption(modelOption);

        kbCommand.AddCommand(CreateInit(dbOption, modelOption));
        kbCommand.AddCommand(CreateAdd(dbOption, modelOption));
        kbCommand.AddCommand(CreateStaged(dbOption, modelOption));
        kbCommand.AddCommand(CreateAssert(dbOption, modelOption));
        kbCommand.AddCommand(CreateRemove(dbOption, modelOption));
        kbCommand.AddCommand(CreateList(dbOption, modelOption));
        kbCommand.AddCommand(CreateEntities(dbOption, modelOption));
        kbCommand.AddCommand(CreateEntity(dbOption, modelOption));
        kbCommand.AddCommand(CreateRelate(dbOption, modelOption));
        kbCommand.AddCommand(CreateSearch(dbOption, modelOption, graph: false));
        kbCommand.AddCommand(CreateSearch(dbOption, modelOption, graph: true));
        kbCommand.AddCommand(CreateStale(dbOption, modelOption));
        kbCommand.AddCommand(CreateChanges(dbOption, modelOption));
        kbCommand.AddCommand(CreateConflicts(dbOption, modelOption));
        kbCommand.AddCommand(CreateRebuild(dbOption, modelOption));
        kbCommand.AddCommand(CreateOptimize(dbOption, modelOption));
        kbCommand.AddCommand(CreateModels());
        kbCommand.AddCommand(CreateAgentPrompt());

        return kbCommand;
    }

    private static Command CreateInit(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("init", "Create the knowledge base SQLite database");
        command.SetHandler(async (string db, string? model) =>
        {
            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                Console.WriteLine($"Initialized knowledge base at {Path.GetFullPath(db)}");
            });
        }, dbOption, modelOption);

        return command;
    }

    private static Command CreateAdd(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("add", "Stage a file or directory: chunk and embed it, invisible until extraction is asserted");
        var pathArg = new Argument<string>("path", "File or directory to stage");
        var patternOption = new Option<string>(
            name: "--pattern",
            description: "Glob pattern used when staging a directory",
            getDefaultValue: () => "*.*");
        var maxTokensOption = new Option<int>(
            name: "--max-tokens",
            description: "Maximum tokens per chunk",
            getDefaultValue: () => ChunkingOptions.Default.MaxTokens);
        var overlapOption = new Option<int>(
            name: "--overlap",
            description: "Token overlap between adjacent chunks",
            getDefaultValue: () => ChunkingOptions.Default.OverlapTokens);

        command.AddArgument(pathArg);
        command.AddOption(patternOption);
        command.AddOption(maxTokensOption);
        command.AddOption(overlapOption);

        command.SetHandler(async (context) =>
        {
            var db = context.ParseResult.GetValueForOption(dbOption)!;
            var model = context.ParseResult.GetValueForOption(modelOption);
            var path = context.ParseResult.GetValueForArgument(pathArg);
            var pattern = context.ParseResult.GetValueForOption(patternOption)!;
            var chunking = new ChunkingOptions
            {
                MaxTokens = context.ParseResult.GetValueForOption(maxTokensOption),
                OverlapTokens = context.ParseResult.GetValueForOption(overlapOption)
            };

            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();

                var files = Directory.Exists(path)
                    ? Directory.GetFiles(path, pattern, SearchOption.AllDirectories)
                    : new[] { path };

                var staged = 0;
                foreach (var file in files)
                {
                    var result = await kb.StageDocumentAsync(file, chunking);
                    var document = result.Document;
                    switch (result.Outcome)
                    {
                        case "unchanged-asserted":
                            Console.WriteLine($"Already indexed (asserted) document {document.Id}: {document.SourcePath} ({result.ChunkCount} chunk(s)); unchanged, no-op.");
                            break;
                        case "unchanged-staged":
                            staged++;
                            Console.WriteLine($"Already staged document {document.Id}: {document.SourcePath} ({result.ChunkCount} chunk(s)); unchanged and still not indexed.");
                            Console.WriteLine($"  Extract its assertions, then run: chimpiler kb assert --doc {document.Id} --assertions <manifest.json>");
                            break;
                        case "unchanged-legacy":
                            Console.WriteLine($"Legacy document {document.Id}: {document.SourcePath} ({result.ChunkCount} chunk(s)); unchanged and visible, but not asserted.");
                            Console.WriteLine($"  Backfill extraction with: chimpiler kb assert --doc {document.Id} --assertions <manifest.json>");
                            break;
                        default:
                            staged++;
                            Console.WriteLine($"Staged document {document.Id}: {document.SourcePath} ({result.ChunkCount} chunk(s)). Not indexed yet.");
                            Console.WriteLine($"  Extract its entities and relationships, then run: chimpiler kb assert --doc {document.Id} --assertions <manifest.json>");
                            break;
                    }
                }

                if (files.Length > 1)
                {
                    Console.WriteLine(staged > 0
                        ? $"{staged} of {files.Length} document(s) staged and awaiting assertion; indexing is not complete until each is asserted. See 'chimpiler kb staged'."
                        : $"{files.Length} document(s) processed; none awaiting assertion.");
                }
            });
        });

        return command;
    }

    private static Command CreateStaged(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("staged", "List staged documents awaiting extraction assertion, with reason and age");
        command.SetHandler(async (string db, string? model) =>
        {
            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                var status = await kb.GetIndexingStatusAsync();
                var staged = await kb.ListStagedDocumentsAsync();
                Console.WriteLine(
                    $"Documents: {status.AssertedCount} asserted, {status.StagedCount} staged, {status.LegacyCount} legacy awaiting backfill.");
                if (staged.Count == 0)
                {
                    Console.WriteLine("No staged documents.");
                    return;
                }

                foreach (var document in staged)
                {
                    Console.WriteLine(
                        $"document {document.Id}  staged {FormatAge(document.UpdatedUtc)} ago  {document.SourcePath}");
                    if (!string.IsNullOrWhiteSpace(document.StagedReason))
                    {
                        Console.WriteLine($"  reason: {document.StagedReason}");
                    }

                    Console.WriteLine($"  assert: chimpiler kb assert --doc {document.Id} --assertions <manifest.json>");
                }
            }, allowEmbeddingMismatch: true, readOnly: true);
        }, dbOption, modelOption);
        return command;
    }

    private static Command CreateAssert(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("assert", "Assert a staged or legacy document's extraction manifest, completing its indexing atomically");
        var docOption = new Option<string?>("--doc", "Document id or source path to assert (from 'kb add', 'kb staged', or 'kb list')");
        var assertionsOption = new Option<string?>("--assertions", "Path to the extraction manifest JSON file");
        var statusOption = new Option<bool>("--status", "Show indexing progress counts instead of asserting");
        command.AddOption(docOption);
        command.AddOption(assertionsOption);
        command.AddOption(statusOption);

        command.SetHandler(async (context) =>
        {
            var db = context.ParseResult.GetValueForOption(dbOption)!;
            var model = context.ParseResult.GetValueForOption(modelOption);
            var doc = context.ParseResult.GetValueForOption(docOption);
            var assertionsPath = context.ParseResult.GetValueForOption(assertionsOption);
            var status = context.ParseResult.GetValueForOption(statusOption);

            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                if (status)
                {
                    var counts = await kb.GetIndexingStatusAsync();
                    Console.WriteLine(
                        $"Indexing status: {counts.AssertedCount} asserted, {counts.StagedCount} staged awaiting assertion, " +
                        $"{counts.LegacyCount} legacy awaiting backfill, {counts.TotalCount} total.");
                    if (counts.StagedCount > 0)
                    {
                        Console.WriteLine("Run 'chimpiler kb staged' for the staged documents and their reasons.");
                    }

                    return;
                }

                if (string.IsNullOrWhiteSpace(doc) || string.IsNullOrWhiteSpace(assertionsPath))
                {
                    throw new InvalidOperationException(
                        "Usage: chimpiler kb assert --doc <id-or-source-path> --assertions <manifest.json>  (or --status for progress counts)");
                }

                var manifest = ReadManifest(assertionsPath);
                var result = await kb.AssertDocumentAsync(doc, manifest);
                if (result.NoAssertionsReason is not null)
                {
                    Console.WriteLine(
                        $"Asserted document {result.Document.Id}: {result.Document.SourcePath} with zero assertions " +
                        $"(reason: {result.NoAssertionsReason}). Indexing complete.");
                }
                else
                {
                    Console.WriteLine(
                        $"Asserted document {result.Document.Id}: {result.Document.SourcePath} — " +
                        $"{result.EntityCount} entit(ies), {result.RelationshipCount} relationship(s). Indexing complete.");
                }

                Console.WriteLine("Verify with 'chimpiler kb list', 'chimpiler kb entities', and a search or graph-search spot-check.");
            }, allowEmbeddingMismatch: true);
        });
        return command;
    }

    private sealed class ManifestDto
    {
        public List<ManifestEntityDto>? Entities { get; set; }
        public List<ManifestRelationshipDto>? Relationships { get; set; }
        public string? NoAssertionsReason { get; set; }
    }

    private sealed class ManifestEntityDto
    {
        public string? Key { get; set; }
        public string? Kind { get; set; }
        public string? Surface { get; set; }
        public string? Evidence { get; set; }
        public string? AssertionType { get; set; }
        public double? Confidence { get; set; }
    }

    private sealed class ManifestRelationshipDto
    {
        public string? Subject { get; set; }
        public string? Predicate { get; set; }
        public string? Object { get; set; }
        public string? Evidence { get; set; }
        public string? AssertionType { get; set; }
        public double? Confidence { get; set; }
        public ManifestSalienceDto? Salience { get; set; }
    }

    private sealed class ManifestSalienceDto
    {
        public string? Tier { get; set; }
        public double? Weight { get; set; }
        public string? Profile { get; set; }
        public string? OverrideNote { get; set; }
    }

    private static KbAssertionManifest ReadManifest(string assertionsPath)
    {
        if (!File.Exists(assertionsPath))
        {
            throw new FileNotFoundException($"Assertions manifest not found: {assertionsPath}", assertionsPath);
        }

        ManifestDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<ManifestDto>(
                File.ReadAllText(assertionsPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Assertions manifest '{assertionsPath}' is not valid JSON: {ex.Message}", ex);
        }

        if (dto is null)
        {
            throw new InvalidOperationException($"Assertions manifest '{assertionsPath}' is empty.");
        }

        return new KbAssertionManifest(
            (dto.Entities ?? new List<ManifestEntityDto>())
                .Select(entity => new KbManifestEntity(
                    entity.Key ?? string.Empty,
                    entity.Kind ?? string.Empty,
                    entity.Surface ?? string.Empty,
                    entity.Evidence ?? string.Empty,
                    entity.AssertionType,
                    entity.Confidence))
                .ToList(),
            (dto.Relationships ?? new List<ManifestRelationshipDto>())
                .Select(relationship => new KbManifestRelationship(
                    relationship.Subject ?? string.Empty,
                    relationship.Predicate ?? string.Empty,
                    relationship.Object ?? string.Empty,
                    relationship.Evidence ?? string.Empty,
                    relationship.AssertionType,
                    relationship.Confidence,
                    relationship.Salience is null
                        ? null
                        : new KbManifestSalience(
                            relationship.Salience.Tier,
                            relationship.Salience.Weight,
                            relationship.Salience.Profile,
                            relationship.Salience.OverrideNote)))
                .ToList(),
            dto.NoAssertionsReason);
    }

    private static string FormatAge(DateTimeOffset sinceUtc)
    {
        var age = DateTimeOffset.UtcNow - sinceUtc;
        if (age < TimeSpan.FromMinutes(1))
        {
            return "under a minute";
        }

        if (age < TimeSpan.FromHours(1))
        {
            return $"{(int)age.TotalMinutes} minute(s)";
        }

        if (age < TimeSpan.FromDays(1))
        {
            return $"{age.TotalHours:F1} hour(s)";
        }

        return $"{age.TotalDays:F1} day(s)";
    }

    private static Command CreateRemove(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("remove", "Remove a document from the knowledge base");
        var pathArg = new Argument<string>("path", "Path of the document to remove");
        command.AddArgument(pathArg);

        command.SetHandler(async (string db, string? model, string path) =>
        {
            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                await kb.RemoveDocumentAsync(path);
                Console.WriteLine($"Removed {Path.GetFullPath(path)}");
            }, allowEmbeddingMismatch: true);
        }, dbOption, modelOption, pathArg);

        return command;
    }

    private static Command CreateList(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("list", "List documents in the knowledge base, with lifecycle state");
        command.SetHandler(async (string db, string? model) =>
        {
            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                var documents = await kb.ListDocumentsAsync();
                if (documents.Count == 0)
                {
                    Console.WriteLine("No documents in the knowledge base.");
                    return;
                }

                foreach (var document in documents)
                {
                    var stateDetail = document.State switch
                    {
                        KbDocumentStates.Asserted => $"asserted {document.AssertedUtc:u}",
                        KbDocumentStates.Staged => $"staged: {document.StagedReason}",
                        _ => "legacy, awaiting backfill assertion"
                    };
                    Console.WriteLine(
                        $"document {document.Id}  [{document.State}]  {document.SourcePath}  [{document.ContentType}]  updated {document.UpdatedUtc:u}  {stateDetail}");
                }
            }, allowEmbeddingMismatch: true, readOnly: true);
        }, dbOption, modelOption);

        return command;
    }

    private static Command CreateSearch(Option<string> dbOption, Option<string?> modelOption, bool graph)
    {
        var command = graph
            ? new Command("graph-search", "Semantic search followed by knowledge-graph expansion")
            : new Command("search", "Semantic vector search over asserted and legacy chunks (staged documents are excluded)");

        var queryArg = new Argument<string>("query", "Query text");
        var topOption = new Option<int>(name: "--top", description: "Number of results", getDefaultValue: () => 5);
        var depthOption = new Option<int>(name: "--depth", description: "Maximum agent-authored relationship hops to traverse", getDefaultValue: () => 2);

        command.AddArgument(queryArg);
        command.AddOption(topOption);
        if (graph)
        {
            command.AddOption(depthOption);
        }

        command.SetHandler(async (context) =>
        {
            var db = context.ParseResult.GetValueForOption(dbOption)!;
            var model = context.ParseResult.GetValueForOption(modelOption);
            var query = context.ParseResult.GetValueForArgument(queryArg);
            var top = context.ParseResult.GetValueForOption(topOption);
            var depth = graph ? context.ParseResult.GetValueForOption(depthOption) : 0;

            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                var results = graph
                    ? await kb.GraphSearchAsync(query, top, depth)
                    : await kb.SearchAsync(query, top);

                if (results.Count == 0)
                {
                    Console.WriteLine("No results.");
                    return;
                }

                foreach (var result in results)
                {
                    var tag = result.FromGraphExpansion ? " (graph)" : string.Empty;
                    Console.WriteLine($"[{result.Score:F4}]{tag} {result.SourcePath}#{result.ChunkId}");
                    if (!string.IsNullOrWhiteSpace(result.Heading))
                    {
                        Console.WriteLine($"  ## {result.Heading}");
                    }

                    Console.WriteLine($"  {Preview(result.Text)}");
                    if (!string.IsNullOrWhiteSpace(result.GraphTrail))
                    {
                        Console.WriteLine($"  trail: {result.GraphTrail}");
                    }

                    var freshness = FormatFreshness(result);
                    if (freshness is not null)
                    {
                        Console.WriteLine($"  freshness: {freshness}");
                    }

                    Console.WriteLine();
                }
            }, readOnly: true);
        });

        return command;
    }

    private static Command CreateStale(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("stale", "List assertions due for review: last verified before the cutoff and not superseded");
        var daysOption = new Option<int>(name: "--days", description: "Assertions not verified within this many days are due", getDefaultValue: () => 30);
        var beforeOption = new Option<string?>(name: "--before", description: "Cutoff timestamp (ISO 8601); overrides --days", getDefaultValue: () => null);
        command.AddOption(daysOption);
        command.AddOption(beforeOption);

        command.SetHandler(async (context) =>
        {
            var db = context.ParseResult.GetValueForOption(dbOption)!;
            var model = context.ParseResult.GetValueForOption(modelOption);
            var days = context.ParseResult.GetValueForOption(daysOption);
            var before = context.ParseResult.GetValueForOption(beforeOption);

            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                var cutoff = before is not null
                    ? DateTimeOffset.Parse(before)
                    : DateTimeOffset.UtcNow.AddDays(-days);
                var due = await kb.GetDueForReviewAsync(cutoff);
                if (due.Count == 0)
                {
                    Console.WriteLine($"No assertions due for review (cutoff {cutoff:u}).");
                    return;
                }

                Console.WriteLine($"{due.Count} assertion(s) due for review (cutoff {cutoff:u}):");
                foreach (var assertion in due)
                {
                    Console.WriteLine($"  node {assertion.NodeId}  {DescribeAssertion(assertion)}");
                    Console.WriteLine($"    last verified {assertion.EffectiveVerifiedUtc:u}  asserted {assertion.AssertedUtc:u}{(assertion.AssertedUtcIsBackfilled ? " (backfilled)" : string.Empty)}");
                    if (!string.IsNullOrWhiteSpace(assertion.SourcePath))
                    {
                        Console.WriteLine($"    source: {assertion.SourcePath}");
                    }
                }
            }, allowEmbeddingMismatch: true);
        });

        return command;
    }

    private static Command CreateChanges(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("changes", "List documents and assertions changed since a watermark timestamp");
        var sinceOption = new Option<string>(name: "--since", description: "Watermark timestamp (ISO 8601); changes strictly after it are listed") { IsRequired = true };
        command.AddOption(sinceOption);

        command.SetHandler(async (context) =>
        {
            var db = context.ParseResult.GetValueForOption(dbOption)!;
            var model = context.ParseResult.GetValueForOption(modelOption);
            var since = context.ParseResult.GetValueForOption(sinceOption)!;

            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                var watermark = DateTimeOffset.Parse(since);
                var changes = await kb.ListChangesSinceAsync(watermark);
                if (changes.Count == 0)
                {
                    Console.WriteLine($"No changes since {watermark:u}.");
                    return;
                }

                foreach (var change in changes)
                {
                    if (change.Document is { } document)
                    {
                        Console.WriteLine($"[{change.Kind}] {change.ChangedUtc:u}  document {document.SourcePath}");
                    }
                    else if (change.Assertion is { } assertion)
                    {
                        Console.WriteLine($"[{change.Kind}] {change.ChangedUtc:u}  node {assertion.NodeId}  {DescribeAssertion(assertion)}");
                    }
                }
            }, allowEmbeddingMismatch: true);
        });

        return command;
    }

    private static Command CreateConflicts(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("conflicts", "List live assertions that disagree: same subject and predicate, different objects");
        command.SetHandler(async (string db, string? model) =>
        {
            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                var conflicts = await kb.ListConflictsAsync();
                if (conflicts.Count == 0)
                {
                    Console.WriteLine("No conflicting assertions.");
                    return;
                }

                foreach (var conflict in conflicts)
                {
                    Console.WriteLine($"{conflict.SubjectKey}  {conflict.Predicate}:");
                    Console.WriteLine($"  node {conflict.First.NodeId}  -> {conflict.First.ObjectKey}  asserted {conflict.First.AssertedUtc:u}");
                    Console.WriteLine($"  node {conflict.Second.NodeId}  -> {conflict.Second.ObjectKey}  asserted {conflict.Second.AssertedUtc:u}");
                }
            }, allowEmbeddingMismatch: true);
        }, dbOption, modelOption);

        return command;
    }

    private static string DescribeAssertion(KbAssertion assertion)
    {
        return assertion.SubjectKey is not null && assertion.Predicate is not null
            ? $"{assertion.SubjectKey} {assertion.Predicate} {assertion.ObjectKey}"
            : $"{assertion.Kind} {assertion.Key}";
    }

    private static string? FormatFreshness(SearchResult result)
    {
        if (result.AssertedUtc is null && result.DocumentUpdatedUtc is null)
        {
            return null;
        }

        var parts = new List<string>();
        if (result.AssertedUtc is { } asserted)
        {
            parts.Add($"asserted {asserted:u}{(result.AssertedUtcIsBackfilled ? " (backfilled)" : string.Empty)}");
        }

        if (result.LastVerifiedUtc is { } verified)
        {
            parts.Add($"last verified {verified:u}");
        }

        if (result.IsSuperseded)
        {
            parts.Add("superseded");
        }

        if (result.DocumentUpdatedUtc is { } updated)
        {
            parts.Add($"document updated {updated:u}");
        }

        return string.Join(", ", parts);
    }

    private static Command CreateEntities(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("entities", "List live entity keys available for graph retrieval and enrichment");
        command.SetHandler(async (string db, string? model) =>
        {
            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                var entities = await kb.ListEntitiesAsync();
                if (entities.Count == 0)
                {
                    Console.WriteLine("No live entities.");
                    return;
                }

                foreach (var entity in entities)
                {
                    Console.WriteLine($"{entity.Key}  [{entity.Kind}]  {entity.Surface}");
                }
            }, allowEmbeddingMismatch: true, readOnly: true);
        }, dbOption, modelOption);
        return command;
    }

    private static Command CreateEntity(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("entity", "Enrichment: register an agent-verified entity mention from an asserted or legacy source (staged intake uses kb assert)");
        var keyArg = new Argument<string>("key", "Stable entity key, such as 'person:bob tagart' or 'concept:root cause culture'");
        var kindOption = new Option<string>("--kind", "Entity type, such as person, organization, or concept") { IsRequired = true };
        var surfaceOption = new Option<string>("--surface", "Exact entity text in the source") { IsRequired = true };
        var sourceOption = new Option<string>("--source", "Asserted or legacy source path containing the evidence") { IsRequired = true };
        var evidenceOption = new Option<string>("--evidence", "Exact source text supporting the entity") { IsRequired = true };
        command.AddArgument(keyArg);
        command.AddOption(kindOption);
        command.AddOption(surfaceOption);
        command.AddOption(sourceOption);
        command.AddOption(evidenceOption);

        command.SetHandler(async (string db, string? model, string key, string kind, string surface, string source, string evidence) =>
        {
            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                await kb.RegisterEntityAsync(new KbEntityMention(kind, surface, key), evidence, source);
                Console.WriteLine($"Registered '{key}' from {Path.GetFullPath(source)}.");
            }, allowEmbeddingMismatch: true);
        }, dbOption, modelOption, keyArg, kindOption, surfaceOption, sourceOption, evidenceOption);
        return command;
    }

    private static Command CreateRelate(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("relate", "Enrichment: add an agent-confirmed relationship between live entity keys (staged intake uses kb assert)");
        var subjectArg = new Argument<string>("subject", "Subject entity key from `kb entities`");
        var predicateArg = new Argument<string>("predicate", "Normalized relationship verb, such as 'authorized'");
        var objectArg = new Argument<string>("object", "Object entity key from `kb entities`");
        var evidenceOption = new Option<string>("--evidence", "Source evidence supporting the relationship") { IsRequired = true };
        var sourceOption = new Option<string>("--source", "Asserted or legacy source path containing the evidence") { IsRequired = true };
        var confidenceOption = new Option<double>("--confidence", () => 0.9, "Confidence from 0 through 1");
        command.AddArgument(subjectArg);
        command.AddArgument(predicateArg);
        command.AddArgument(objectArg);
        command.AddOption(evidenceOption);
        command.AddOption(sourceOption);
        command.AddOption(confidenceOption);

        command.SetHandler(async (string db, string? model, string subject, string predicate, string target, string evidence, string source, double confidence) =>
        {
            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                await kb.AddEntityRelationshipAsync(new KbEntityRelationship(
                    subject,
                    predicate,
                    target,
                    evidence,
                    source,
                    confidence,
                    "agent-asserted"));
                Console.WriteLine($"Added '{predicate}' relationship from {subject} to {target}.");
            }, allowEmbeddingMismatch: true);
        }, dbOption, modelOption, subjectArg, predicateArg, objectArg, evidenceOption, sourceOption, confidenceOption);
        return command;
    }

    private static Command CreateRebuild(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("rebuild", "Re-chunk and re-embed every document, preserving state and assertions for unchanged content");
        command.SetHandler(async (string db, string? model) =>
        {
            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                var chunks = await kb.RebuildAsync();
                Console.WriteLine($"Rebuilt {chunks} chunk(s).");
                var status = await kb.GetIndexingStatusAsync();
                if (status.StagedCount > 0)
                {
                    Console.WriteLine(
                        $"{status.StagedCount} document(s) are staged awaiting assertion (changed content re-stages). Run 'chimpiler kb staged'.");
                }
            }, allowEmbeddingMismatch: true);
        }, dbOption, modelOption);

        return command;
    }

    private static Command CreateOptimize(Option<string> dbOption, Option<string?> modelOption)
    {
        var command = new Command("optimize", "Compact the database and refresh statistics");
        command.SetHandler(async (string db, string? model) =>
        {
            await RunAsync(db, model, async kb =>
            {
                await kb.InitializeAsync();
                await kb.OptimizeAsync();
                Console.WriteLine("Optimized.");
            }, allowEmbeddingMismatch: true);
        }, dbOption, modelOption);

        return command;
    }

    private static Command CreateModels()
    {
        var models = new Command("models", "Manage local ONNX embedding models");
        var catalog = new HuggingFaceModelCatalog();

        var list = new Command("list", "List available and installed embedding models");
        list.SetHandler(() =>
        {
            foreach (var descriptor in catalog.Available)
            {
                var state = catalog.IsInstalled(descriptor.Id) ? "installed" : "not installed";
                var isDefault = descriptor.Id == catalog.DefaultModelId ? " (default)" : string.Empty;
                Console.WriteLine($"{descriptor.Id}{isDefault} [{descriptor.Dimension}d] - {state}");
                Console.WriteLine($"  {descriptor.Description}");
            }
        });
        models.AddCommand(list);

        var install = new Command("install", "Download an embedding model for offline use");
        var installArg = new Argument<string>("model", () => "default", "Model id, or 'default'");
        install.AddArgument(installArg);
        install.SetHandler(async (string model) =>
        {
            try
            {
                var directory = await catalog.EnsureInstalledAsync(model);
                Console.WriteLine($"Model '{catalog.Resolve(model).Id}' installed at {directory}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, installArg);
        models.AddCommand(install);

        var remove = new Command("remove", "Delete a downloaded embedding model");
        var removeArg = new Argument<string>("model", "Model id to remove");
        remove.AddArgument(removeArg);
        remove.SetHandler((string model) =>
        {
            try
            {
                catalog.Remove(model);
                Console.WriteLine($"Model '{model}' removed.");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Error: {ex.Message}");
                Environment.ExitCode = 1;
            }
        }, removeArg);
        models.AddCommand(remove);

        return models;
    }

    private static Command CreateAgentPrompt()
    {
        var command = new Command("prompt", "Print install and usage instructions for a local agent harness");
        command.SetHandler(() => Console.WriteLine("""
            You can use `chimpiler kb` as a local, agent-ready knowledge-retrieval tool.

            Bootstrap:
            - If `chimpiler` is unavailable, install it with `dotnet tool install --global Chimpiler`.
            - If it is already installed, update it with `dotnet tool update --global Chimpiler`.
            - If a package mirror provides an older CLI without `kb`, add `--add-source https://api.nuget.org/v3/index.json --ignore-failed-sources` to the install or update command.
            - Run `chimpiler kb prompt` again after installation to get this guidance.

            Setup:
            - `chimpiler kb init`

            Indexing is extraction (success criterion, enforced by staged assert):
            - A document is not successfully indexed until its entities and relationships have been asserted with exact evidence. `chimpiler kb add <file>` only stages it: chunks and embeddings are stored, the document is invisible to search, graph-search, entities, stale, conflicts, and changes, and the output prints the staged document id. Never report a document or corpus as indexed on the `add` exit code or chunk count alone.
            - Workflow, per document, in the same process and session: (1) stage with `chimpiler kb add <file>`, (2) extract entity, alias, and relationship candidates from the document, (3) write a manifest JSON and assert it with `chimpiler kb assert --doc <id-or-source-path> --assertions <manifest.json>`, (4) verify counts and report proof. The assert is atomic: every assertion registers and the document becomes visible, or nothing registers and the document stays staged with the failure reason recorded. Prefer one document at a time; a directory `add` stages every file and each one still owes its own assert.
            - Manifest shape: {"entities":[{"key":"person:bob tagart","kind":"person","surface":"Bob Tagart","evidence":"Bob Tagart authorized Electronic Arts.","assertionType":"stated","confidence":0.95}],"relationships":[{"subject":"person:bob tagart","predicate":"authorized","object":"organization:electronic arts","evidence":"Bob Tagart authorized Electronic Arts.","assertionType":"stated","confidence":0.95,"salience":{"tier":"durable","weight":1.0,"profile":"joel-durable-bar@1"}}]}. Relationship endpoints must be entities in the same manifest or already-registered live entities (see `chimpiler kb entities`).
            - Salience (per relationship only, never on entities): add the optional `salience` block to each relationship under profile `joel-durable-bar@1`. Tiers: `durable` (weight 1.0) — standing rules, lasting decisions, architecture, compliance/security/money facts, identity and relationships; `contextual` (weight 0.5) — real project or history state that orients, decays, or matters mainly inside its project; `chore` (weight 0.2) — completed one-off logistics, transient status or blockers, trivia with no future action attached. The weight must match the tier under the profile, or the block must carry an explicit `overrideNote` explaining the exception; a mismatched weight without one is rejected. Omitting `salience` leaves the relationship unclassified, which consumers treat as contextual (weight 0.5). Confidence and salience are separate axes: confidence is how sure the evidence makes you, salience is how much the fact should count in trail ranking — never derive one from the other. Graph traversal weighs edges by salience (durable and contextual form the default band; chore edges are deprioritized, never hidden), and plain text search ignores it.
            - For each candidate, record exact evidence (quoted source text from that document), whether it is stated or inferred, a confidence, and how aliases resolve. Stated means the source says it; inferred means the source supports a conclusion it does not state, and inferred confidence is capped at 0.7. Never present an inferred fact as stated. Resolve an alias to an existing stable key only when evidence proves it is the same entity; otherwise register a separate key and assert an `alias-candidate` relationship whose confidence reflects the uncertainty. A key or surface that collides with an existing entity after normalization is rejected with the existing key as a suggestion; use that key or clearly disambiguate, never register a silent duplicate.
            - KB indexes chunks and local embeddings; it does not infer entities, aliases, or relationships from prose. That judgment is yours, over the source text.
            - Assert sequentially: one writer at a time against a database. Parallel reading and candidate extraction by subagents is fine, but the orchestrator serializes the `add` and `assert` writes.
            - Evidence may omit Markdown link URLs; KB matches verbatim or normalized Markdown text in that document's chunks and prints candidate excerpts if it cannot match. Fix the manifest and re-run the same assert; the document stays staged until an assert succeeds.
            - A zero-assertion document is allowed only when it genuinely contains no extractable entity or relationship, and only with an explicit reason: {"entities":[],"relationships":[],"noAssertionsReason":"..."}. A long, complex, or ambiguous document is not a zero-assertion document; if you are unsure, indexing is incomplete and the document stays staged.
            - Verify before claiming success: run `chimpiler kb assert --status` and `chimpiler kb staged`, reconcile documents staged against asserted and rejected (with reasons), check `chimpiler kb entities`, and spot-check `search` or `graph-search` where relationships were asserted. Report the proof counts: documents, entities asserted, relationships asserted, and any zero-assertion documents with their reasons.
            - Staged recovery: `chimpiler kb staged` lists every staged document with its reason and age, including the last assert failure. Nothing staged is visible or lost; finish its extraction and assert it, or report indexing incomplete naming what is missing.
            - Changed documents: re-adding a changed file re-stages it, withdraws the prior version's assertions (an entity asserted by another document stays live through that source), and hides it until re-asserted against the new content. Re-adding an unchanged asserted document is a no-op success.
            - Legacy documents predate staged indexing: they stay visible, and `chimpiler kb list` marks them legacy. Backfill each one with the same assert manifest (no re-embedding when unchanged) until `chimpiler kb assert --status` shows zero legacy.
            - `chimpiler kb entity` and `chimpiler kb relate` remain for enrichment of already-asserted or legacy documents. They are not intake: registering against a staged document is rejected, and intake success requires the assert path.
            - Do not add speculative or uncited facts. The graph is an agent-maintained evidence index, not an automatic truth extractor.

            Retrieval:
            - Use `chimpiler kb search "<question>" --top 5` for direct semantic retrieval over asserted and legacy documents; staged documents never appear.
            - Read the cited source chunks before making connections. For broad questions, delegate one focused source/theme to each subagent, then return only evidence, entity candidates, and relationships to the orchestrator.
            - Use `chimpiler kb graph-search "<question>" --top 3 --depth 2` only after you have asserted relevant evidence-backed graph facts. Depth means relationship hops: one hop reaches one connected source; two hops bridges a shared concept. It traverses agent-authored evidence edges, not document structure, and never through staged or withdrawn assertions.
            - Results marked `(graph)` include a `trail:` of entities and predicates. Verify the cited source text and trail before making a claim.

            Freshness:
            - Search results carry a `freshness:` line when the hit rests on assertions: when the oldest assertion behind the hit was asserted and last verified, and when its document was updated. A backfilled asserted time is an estimate from before assertion stamping existed, not a true assertion time.
            - Hits resting only on superseded assertions are excluded by default; a hit shown with a superseded note was explicitly opted in.
            - Use `chimpiler kb stale --days 30` to list live assertions due for re-verification, `chimpiler kb changes --since <ISO timestamp>` to follow what changed since a watermark instead of re-scanning, and `chimpiler kb conflicts` to list live assertions that disagree on the same subject and predicate.

            Models:
            - `chimpiler kb models install default` installs the local embedding model.
            - Add `--model default` to `init`, `add`, `assert`, `search`, and `graph-search` for semantic ONNX embeddings; omit it for the offline hash fallback.
            """));
        return command;
    }

    private static async Task RunAsync(
        string databasePath,
        string? modelId,
        Func<IKnowledgeBase, Task> action,
        bool allowEmbeddingMismatch = false,
        bool readOnly = false)
    {
        try
        {
            var options = new KnowledgeBaseOptions
            {
                DatabasePath = databasePath,
                ModelId = modelId,
                AllowEmbeddingMismatch = allowEmbeddingMismatch,
                ReadOnly = readOnly
            };

            await using var provider = KnowledgeBaseFactory.Build(options);
            await action(provider.GetRequiredService<IKnowledgeBase>());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            Environment.ExitCode = 1;
        }
    }

    private static string Preview(string text)
    {
        var single = text.ReplaceLineEndings(" ").Trim();
        return single.Length <= 160 ? single : single[..160] + "…";
    }
}
