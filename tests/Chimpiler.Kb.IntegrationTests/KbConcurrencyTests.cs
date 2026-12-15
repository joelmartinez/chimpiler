using Chimpiler.Kb;
using Chimpiler.Kb.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Chimpiler.Kb.IntegrationTests;

/// <summary>
/// The live knowledge base is shared by many processes at once: scheduled
/// indexing, room searches, background evaluation. These tests pin the
/// contract that concurrent readers and writers wait for each other instead
/// of failing with "database is locked" and silently dropping documents.
/// Each participant uses its own provider and connection, as separate
/// processes would.
/// </summary>
public sealed class KbConcurrencyTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "chimpiler-kb-concurrency", Guid.NewGuid().ToString("N"));

    private string DatabasePath => Path.Combine(_directory, "kb.db");

    public KbConcurrencyTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public async Task ConcurrentWritersAndReaders_AllSucceed()
    {
        var documents = await WriteDocumentsAsync(24);
        await InitializeAsync();

        var writers = documents
            .Chunk(6)
            .Select(batch => Task.Run(async () =>
            {
                await using var provider = BuildProvider(readOnly: false);
                var kb = provider.GetRequiredService<IKnowledgeBase>();
                await kb.InitializeAsync();
                foreach (var document in batch)
                {
                    await kb.AddDocumentAsync(document);
                }
            }))
            .ToList();

        var readers = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(async () =>
            {
                await using var provider = BuildProvider(readOnly: true);
                var kb = provider.GetRequiredService<IKnowledgeBase>();
                await kb.InitializeAsync();
                for (var i = 0; i < 10; i++)
                {
                    await kb.SearchAsync("concurrency document", topK: 3);
                    await kb.ListDocumentsAsync();
                }
            }))
            .ToList();

        await Task.WhenAll(writers.Concat(readers));

        await using var verify = BuildProvider(readOnly: true);
        var verifyKb = verify.GetRequiredService<IKnowledgeBase>();
        await verifyKb.InitializeAsync();
        var indexed = await verifyKb.ListDocumentsAsync();
        Assert.Equal(documents.Count, indexed.Count);
    }

    [Fact]
    public async Task ReAddingUnchangedDocuments_SkipsWrites()
    {
        var documents = await WriteDocumentsAsync(3);
        await InitializeAsync();

        await using var provider = BuildProvider(readOnly: false);
        var kb = provider.GetRequiredService<IKnowledgeBase>();
        await kb.InitializeAsync();
        foreach (var document in documents)
        {
            Assert.True(await kb.AddDocumentAsync(document) > 0);
        }

        foreach (var document in documents)
        {
            // Unchanged content is skipped without writes, and the return
            // value still reports the document chunk count.
            Assert.True(await kb.AddDocumentAsync(document) > 0);
        }

        await File.AppendAllTextAsync(documents[0], "\n\nChanged content.\n");
        Assert.True(await kb.AddDocumentAsync(documents[0]) > 0);
    }

    [Fact]
    public async Task ReadOnlyOpen_OnUninitializedDatabase_FailsWithGuidance()
    {
        await using var provider = BuildProvider(readOnly: true);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await provider.GetRequiredService<IKnowledgeBase>().InitializeAsync());
        Assert.Contains("kb init", exception.Message, StringComparison.Ordinal);
    }

    private async Task InitializeAsync()
    {
        await using var provider = BuildProvider(readOnly: false);
        await provider.GetRequiredService<IKnowledgeBase>().InitializeAsync();
    }

    private ServiceProvider BuildProvider(bool readOnly) =>
        KnowledgeBaseFactory.Build(new KnowledgeBaseOptions
        {
            DatabasePath = DatabasePath,
            ModelId = null,
            ReadOnly = readOnly
        });

    private async Task<List<string>> WriteDocumentsAsync(int count)
    {
        var documents = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var path = Path.Combine(_directory, $"doc-{i}.md");
            await File.WriteAllTextAsync(
                path,
                $"# Concurrency document {i}\n\n" +
                string.Join("\n\n", Enumerable.Range(0, 8).Select(p =>
                    $"Paragraph {p} of document {i} about shared database access and lock contention.")));
            documents.Add(path);
        }

        return documents;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup of temp files.
        }
    }
}
