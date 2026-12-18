# `chimpiler kb` — Local GraphRAG Knowledge Base

`chimpiler kb` builds and queries a **completely local, zero-cloud, zero-Python** knowledge base
that supports GraphRAG-style retrieval. Everything lives in a single SQLite file that you can
commit, copy, or delete.

```bash
chimpiler kb init
chimpiler kb add ./docs/guide.md
# add only stages the document (invisible). Extract its entities and
# relationships into a manifest, then assert to complete indexing:
chimpiler kb assert --doc ./docs/guide.md --assertions ./guide.assertions.json
chimpiler kb graph-search "how do I generate a dacpac?"
```

## Agent quick start

`kb` is intended to be used directly by local CLI agents and agent harnesses. Install the global
tool if it is not already available:

```bash
dotnet tool install --global Chimpiler
# or, if it is already installed:
dotnet tool update --global Chimpiler
```

If a configured package mirror is behind NuGet.org or `chimpiler kb --help` is unavailable after
the update, install directly from NuGet.org:

```bash
dotnet tool update --global Chimpiler --add-source https://api.nuget.org/v3/index.json --ignore-failed-sources
chimpiler kb --help
```

Then have the agent run:

```bash
chimpiler kb prompt
```

The command prints compact operating instructions for indexing-as-extraction, local model
installation, source verification, and graph retrieval. The
repository README also provides a copy-paste bootstrap prompt for an agent that has not yet
installed Chimpiler.

## Indexing is extraction

**Success criterion: a document is not successfully indexed until its entities and relationships
have been asserted with exact evidence.** Chunking and embedding are only the first step, and
the CLI enforces the criterion with a staged two-phase flow rather than trusting the agent to
remember a second pass. Extraction happens in the same process and session as the `add`; if
extraction, assertion, or verification is incomplete, indexing is incomplete and the document
stays staged, visibly waiting, instead of half-indexed.

The workflow, per document:

1. **Stage.** `chimpiler kb add <file>` chunks and embeds the document and stores it as
   **staged**: invisible to `search`, `graph-search` (including graph neighbours), `entities`,
   `stale`, `conflicts`, and `changes`. The output prints the staged document id and the assert
   command; it never claims the document is indexed. Prefer one document at a time; a directory
   `add` stages every matching file and each one still owes its own assert. Re-adding an
   unchanged asserted document is a no-op success; re-adding a changed document re-stages it and
   withdraws the prior version's assertions (an entity another document still asserts stays live
   through that source) until it is re-asserted against the new content.
2. **Extract candidates.** Read the document and list its entity, alias, and relationship
   candidates. For each candidate record the exact evidence (quoted source text from that
   document), whether it is **stated** (the source says it) or **inferred** (the source supports
   a conclusion it does not state), a confidence, and how any alias resolves. Never present an
   inferred fact as stated. Resolve an alias to an existing stable key only when evidence proves
   it is the same entity; otherwise register a separate key and assert an `alias-candidate`
   relationship whose confidence reflects the uncertainty. KB does not infer any of this from
   prose; that judgment is the agent's.
3. **Assert.** Write the extraction as a manifest JSON file and run
   `chimpiler kb assert --doc <id-or-source-path> --assertions <manifest.json>`. The assert is
   **atomic**: every entity and relationship registers, provenance is recorded, and the document
   becomes visible in one transaction, or nothing registers and the document stays staged with
   the failure reason recorded. Validation rejects evidence that is not in that document
   (verbatim or normalized Markdown), a missing stated/inferred classification, inferred
   confidence above 0.7, a salience tier outside `durable`/`contextual`/`chore` or a salience
   weight that does not match its tier under its named profile without an explicit override
   note, relationship endpoints that are neither in the manifest nor registered
   live entities, and alias/key normalization collisions — those are rejected with the existing
   key as a suggestion, never stored as a silent duplicate. Writes are **sequential**: one writer
   at a time against a database; parallel reading and candidate extraction by subagents is fine,
   but the orchestrator serializes `add` and `assert`.
4. **Verify counts and proof.** Run `chimpiler kb assert --status` and `chimpiler kb staged`,
   reconcile documents staged against asserted and rejected (with reasons), check
   `chimpiler kb entities`, and spot-check `search` or `graph-search` where relationships were
   asserted. The completion report carries the proof counts: documents, entities asserted,
   relationships asserted, and any zero-assertion documents.

Manifest shape:

```json
{
  "entities": [
    {
      "key": "person:bob tagart",
      "kind": "person",
      "surface": "Bob Tagart",
      "evidence": "Bob Tagart authorized Electronic Arts.",
      "assertionType": "stated",
      "confidence": 0.95
    },
    {
      "key": "organization:electronic arts",
      "kind": "organization",
      "surface": "Electronic Arts",
      "evidence": "Bob Tagart authorized Electronic Arts.",
      "assertionType": "stated",
      "confidence": 0.95
    }
  ],
  "relationships": [
    {
      "subject": "person:bob tagart",
      "predicate": "authorized",
      "object": "organization:electronic arts",
      "evidence": "Bob Tagart authorized Electronic Arts.",
      "assertionType": "stated",
      "confidence": 0.95,
      "salience": { "tier": "durable", "weight": 1.0, "profile": "joel-durable-bar@1" }
    }
  ]
}
```

**Salience** is an optional per-relationship block (entities never carry salience) under the
profile `joel-durable-bar@1`. Tiers: `durable` (weight 1.0) — standing rules, lasting decisions,
architecture, compliance/security/money facts, identity and relationships; `contextual`
(weight 0.5) — real project or history state that orients, decays, or matters mainly inside its
project; `chore` (weight 0.2) — completed one-off logistics, transient status or blockers, trivia
with no future action attached. The tier, weight, and profile are stored on the relationship's
event record. The weight must match the tier under the named profile, or the block must carry an
explicit `overrideNote` explaining the exception; a mismatched weight without one is rejected, as
is an unknown tier or profile. Omitting `salience` leaves the relationship unclassified, which
consumers treat as contextual (weight 0.5). Confidence and salience are separate axes — confidence
is how sure the evidence makes you, salience is how much the fact counts in trail ranking — and
neither is derived from the other. Graph traversal weighs each edge by its salience: durable and
contextual edges form the default band, chore edges are deprioritized but never hidden or filtered
out, and plain text search is unchanged.

A **zero-assertion document** is allowed only when it genuinely contains no extractable entity
or relationship, and only with an explicit reason in the manifest:
`{"entities":[],"relationships":[],"noAssertionsReason":"..."}`. A long, complex, or ambiguous
document is not a zero-assertion document; uncertainty means indexing is incomplete and the
document stays staged. Silence about a document is never a reason.

**Staged recovery.** `chimpiler kb staged` lists every staged document with its reason and age,
including the last assert failure (bad evidence, a collision, an over-cap inferred confidence).
Fix the manifest and re-run the same assert; nothing staged is visible or lost in the meantime.

**Legacy backfill.** Documents indexed before staged indexing existed are marked **legacy** by
the schema migration and stay visible. Backfill each one with the same assert manifest — no
re-embedding when the content is unchanged — until `chimpiler kb assert --status` shows zero
legacy. A legacy document whose content changes re-stages like any other document, and its prior
assertions withdraw until re-asserted. `chimpiler kb list` shows each document's state.

`chimpiler kb entity` and `chimpiler kb relate` remain for **enrichment** of already-asserted or
legacy documents. They are not intake: registering against a staged document is rejected, and
intake success requires the assert path.

## Design

| Concern | Abstraction | Default implementation |
|---------|-------------|------------------------|
| Embeddings | `IEmbeddingProvider` | `OnnxEmbeddingProvider` (local ONNX), `HashEmbeddingProvider` (offline fallback) |
| Vectors + documents | `IVectorStore` | `SqliteVectorStore` |
| Knowledge graph | `IGraphStore` | `SqliteGraphStore` |
| Chunking | `IChunker` | Markdown, code and plain-text chunkers |
| Tokenization | `IKbTokenizer` | `BertKbTokenizer` (WordPiece via `Microsoft.ML.Tokenizers`), `WhitespaceTokenizer` |
| Everything | `IKnowledgeBase` | `KnowledgeBase` |

New providers (Azure OpenAI, OpenAI, Ollama, LM Studio, …) only need to implement
`IEmbeddingProvider`; no other component changes.

## Database

The database defaults to `.chimpiler/kb.db` and uses a versioned schema applied through
migrations recorded in `MigrationHistory`.
This project-local state is ignored by Git and should not be committed: it is a binary database
that can contain indexed source content and cannot be merged meaningfully. Use `--db` to place a
KB elsewhere when needed; commit the source corpus rather than its generated database.

Tables: `Documents`, `Chunks`, `Embeddings`, `Nodes`, `Edges`, `NodeMetadata`, `Settings`,
`MigrationHistory`, `AssertionSources`. `Documents.State` carries the indexing lifecycle
(`legacy`, `staged`, `asserted`) with the staged reason and asserted time; `AssertionSources`
records which document version asserted each entity or relationship, so a changed or removed
document can withdraw its assertions after their evidence chunks are gone. Existing assertions
were backfilled into `AssertionSources` from their mention/evidence edges by the migration that
introduced staged indexing.

Embeddings are stored as little-endian float32 blobs together with their pre-computed L2 norm so
cosine similarity is a single dot product at query time.

## Knowledge graph

Indexing creates one `document` node per file and one `chunk` node per chunk, plus structural
nodes for headings and chunk order. It deliberately does **not** infer people, organizations,
aliases, or relationships from prose. Those judgments belong to the agent reviewing the retrieved
source, where ambiguity and context can be handled explicitly rather than through brittle local
rules.

```
Document
 └── Chunk
      └── agent-verified mention → Entity ← agent-verified evidence → Event
```

An agent can register an entity tied to exact text in an indexed source, then add a typed,
evidence-backed relationship between registered entities. `graph-search` starts from vector hits
and traverses only those agent-authored mention, evidence, subject, and object edges. It never
walks document containment, heading, or sibling-chunk edges, and returns at most one expanded chunk
per document (up to the requested direct-result count). Each graph result prints its entity and
predicate trail plus the cited source chunk.

During indexing, an agent harness reads each document as it is staged and extracts candidates in
the same process (see [Indexing is extraction](#indexing-is-extraction)). It can parallelize the
reading by assigning separate source themes to subagents; subagents should return only cited
evidence and proposed entity/relationship records, each classified stated or inferred with a
confidence and alias resolution, to the orchestrator. The orchestrator verifies them and asserts
the manifest sequentially:

```bash
chimpiler kb add ./briefing.md
# Staged document 7: /path/briefing.md (3 chunk(s)). Not indexed yet.
chimpiler kb assert --doc 7 --assertions ./briefing.assertions.json
# Asserted document 7: /path/briefing.md — 2 entit(ies), 1 relationship(s). Indexing complete.
```

Use stable keys and inspect them with `kb entities`. An alias is just another evidence-backed
relationship (for example, `alias-candidate`); never treat it as proof without source review.
A stated, unambiguous fact carries high confidence; an inferred assertion is capped at 0.7 and
stored with its classification. Evidence accepts an exact source span or a normalized Markdown
equivalent (for example, link text without its URL); a failed assert prints candidate excerpts
from the document and leaves it staged with the reason recorded.

After a document is asserted, `kb entity` and `kb relate` can enrich it with further
evidence-backed facts:

```bash
chimpiler kb entity "concept:root-cause-culture" --kind concept --surface "root cause culture" \
  --source ./briefing.md --evidence "Root cause culture requires time to change the system."
chimpiler kb relate "person:bob tagart" authorized "organization:electronic arts" \
  --source ./briefing.md --evidence "Bob Tagart authorized Electronic Arts." --confidence 0.95
```

## Search pipeline

```
Query → Embedding → Vector search → Top K chunks → Agent-authored graph expansion → Rank → Results
```

`kb search` stops after vector search. `kb graph-search` additionally pulls in a bounded, diverse
set of graph neighbours through agent-authored evidence only, ranked below direct matches. Its
`--depth` is **relationship hops**, not raw graph edges: one hop follows one relationship to a
connected source; two hops follows a shared intermediate concept. The default is two hops.

This is local GraphRAG: it answers source-specific and multi-hop questions with a compact,
auditable evidence path. Corpus-wide thematic synthesis and community summaries remain harness
responsibilities: delegate focused source review to subagents, then have the orchestrating agent
combine only their cited findings. This preserves the local/offline index while applying LLM
judgment where graph construction or global synthesis needs it.

## Embedding models

By default the KB uses a dependency-free hashing provider so that everything works with no
downloads at all. For real semantic quality, install a local ONNX model:

```bash
chimpiler kb models list
chimpiler kb models install default        # BAAI/bge-small-en-v1.5
chimpiler kb models remove bge-small-en-v1.5
```

| Model | Dimension | Notes |
|-------|-----------|-------|
| `bge-small-en-v1.5` (default) | 384 | BAAI bge-small-en-v1.5, ~130 MB, excellent English retrieval quality per byte |
Models are downloaded from a pinned Hugging Face revision into `~/.chimpiler/kb/models/<model-id>/`
and are reused by every project on the machine. Downloads are written to a temporary file first and
verified against the pinned SHA-256 checksum before installation. The model's WordPiece `vocab.txt`
is a fixed tokenizer vocabulary, not indexed data; it is loaded once and does not grow with the KB.
Chunking and inference share this exact tokenizer.

Use a model for a command with `--model`:

```bash
chimpiler kb add ./docs --model default
chimpiler kb search "vector store" --model default
```

> Embeddings from different providers are not comparable. The KB rejects mixed providers. If you switch models, run
> `chimpiler kb rebuild --model <id>`.

## Commands

### `chimpiler kb init`

Creates the SQLite database and applies pending migrations.

```bash
chimpiler kb init --db ./.chimpiler/kb.db
```

### `chimpiler kb add <path>`

Stages a file, or every matching file in a directory: chunks and embeds each document and
stores it invisibly as **staged**, printing its document id and the assert command. By the
[indexing-is-extraction](#indexing-is-extraction) success criterion the document is not indexed
until its extraction manifest is asserted. An unchanged asserted document is a no-op; a changed
document re-stages and withdraws its prior assertions.

| Option | Default | Description |
|--------|---------|-------------|
| `--pattern` | `*.*` | Glob used when `<path>` is a directory |
| `--max-tokens` | `256` | Maximum tokens per chunk |
| `--overlap` | `32` | Token overlap between adjacent chunks |

```bash
chimpiler kb add ./docs --pattern "*.md" --max-tokens 320 --overlap 48
```

### `chimpiler kb staged`

Lists staged documents awaiting assertion, oldest first, with the reason (including the last
assert failure) and age, plus asserted/staged/legacy counts.

```bash
chimpiler kb staged
```

### `chimpiler kb assert --doc <id-or-source-path> --assertions <manifest.json>`

Asserts a staged or legacy document's extraction manifest atomically, completing its indexing:
every entity and relationship registers with provenance and the document becomes visible, or
nothing registers and it stays staged with the reason recorded. See
[Indexing is extraction](#indexing-is-extraction) for the manifest shape and validation rules.
`chimpiler kb assert --status` prints asserted/staged/legacy progress counts instead.

```bash
chimpiler kb assert --doc 7 --assertions ./briefing.assertions.json
chimpiler kb assert --status
```

### `chimpiler kb remove <path>`

Removes a document and all of its chunks, embeddings and graph nodes, withdrawing assertions
that no other document still asserts.

### `chimpiler kb list`

Lists documents with their lifecycle state (`legacy`, `staged`, or `asserted`), staged reason,
and asserted time.

### `chimpiler kb entities`

Lists live entity keys for graph retrieval and enrichment. Entities whose assertions are staged
or superseded are excluded.

```bash
chimpiler kb entities
```

### `chimpiler kb entity <key>`

Enrichment: registers an entity only when an agent has reviewed exact evidence in an asserted
or legacy source. Intake of a staged document goes through `kb assert`; registering against a
staged source is rejected.

```bash
chimpiler kb entity "concept:root-cause-culture" --kind concept --surface "root cause culture" \
  --source ./root-cause.md --evidence "Root cause culture requires time to change the system."
```

### `chimpiler kb relate <subject> <predicate> <object>`

Enrichment: adds a relationship that an agent has verified from evidence in an asserted or
legacy source. The entity keys must already be live; provide the source path and exact
supporting text, and pass `--confidence` explicitly (it defaults to `0.9`). Intake of a staged
document goes through `kb assert`.

```bash
chimpiler kb relate "person:bob tagart" authorized "organization:electronic arts" \
  --source ./briefing.md --evidence "Bob Tagart authorized Electronic Arts." --confidence 0.9
```

### `chimpiler kb search <query>`

Pure vector search over asserted and legacy documents. Staged documents never appear.

```bash
chimpiler kb search "how are dacpacs generated" --top 10
```

### `chimpiler kb graph-search <query>`

Vector search plus graph expansion, over asserted and legacy documents only; staged documents
and withdrawn assertions never appear, including as graph neighbours.

```bash
chimpiler kb graph-search "how does requirements churn lead to burnout?" --top 3 --depth 2
```

Graph-expanded results include a path such as:

```text
trail: concept:requirements-churn → contributes-to → concept:burnout
```

### `chimpiler kb stale [--days <n>] [--before <timestamp>]`

Lists live assertions due for re-verification. Assertions whose source is staged or superseded
are excluded.

### `chimpiler kb changes --since <timestamp>`

Lists documents and assertions changed since a watermark. Staged documents and assertions whose
source is staged or superseded are excluded; a document enters the feed when it is asserted.

### `chimpiler kb conflicts`

Lists live relationship assertions that disagree: same subject and predicate, different objects.
Withdrawn assertions do not take part.

### `chimpiler kb rebuild`

Re-chunks and re-embeds every document, preserving each document's lifecycle state and
assertions when its content is unchanged (the model-switch path). A document whose content
changed re-stages and withdraws its prior assertions. Documents whose files no longer exist are
dropped.

### `chimpiler kb optimize`

Runs `ANALYZE` and `VACUUM`.

### `chimpiler kb models <list|install|remove>`

Manages the local ONNX model cache.

### `chimpiler kb prompt`

Prints self-contained installation and operating guidance. Agent harnesses can inject the output
into an agent's context before it calls the CLI. It explains acquiring Chimpiler with `dotnet tool
install --global Chimpiler`, the indexing-is-extraction success criterion and staged workflow
(stage, extract candidates, assert the manifest atomically, verify counts and proof,
zero-assertion documents only with an explicit reason, staged recovery, and legacy backfill),
direct and graph retrieval, local model selection, subagent delegation, and evidence
requirements for agent-asserted relationships.

```bash
chimpiler kb prompt
```

## Global options

| Option | Default | Description |
|--------|---------|-------------|
| `--db`, `-d` | `.chimpiler/kb.db` | Path to the SQLite database |
| `--model` | *(none)* | Embedding model id, or `default`. Omit to use the offline hash provider |

## Embedding in your own app

```csharp
await using var provider = KnowledgeBaseFactory.Build(new KnowledgeBaseOptions
{
    DatabasePath = "kb.db",
    ModelId = "default"
});

var kb = provider.GetRequiredService<IKnowledgeBase>();
await kb.InitializeAsync();
var staged = await kb.StageDocumentAsync("README.md");   // invisible until asserted
await kb.AssertDocumentAsync(staged.Document.Id.ToString(), new KbAssertionManifest(
    new[]
    {
        new KbManifestEntity("concept:chimpiler", "concept", "Chimpiler",
            "Chimpiler translates EF Core models.", "stated", 0.95)
    },
    Array.Empty<KbManifestRelationship>()));
var hits = await kb.GraphSearchAsync("what is chimpiler?");
```

The library enforces the same staged flow as the CLI: `AddDocumentAsync`/`StageDocumentAsync`
stage invisibly, `AssertDocumentAsync` validates and registers the extraction manifest
atomically, and `ListStagedDocumentsAsync`/`GetIndexingStatusAsync` report what is waiting. The
host application still does the extraction reasoning; the library validates evidence,
classification, confidence, alias collisions, and endpoints.
