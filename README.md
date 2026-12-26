# SemanticSourceCode

Search C# by meaning, trace method calls with Roslyn, and see which callers a change could affect. Use the CLI or connect an AI agent through fifteen [MCP tools](#4-mcp-server-for-ai-agents).

![License](https://img.shields.io/badge/License-MIT-blue.svg)
![.NET Version](https://img.shields.io/badge/.NET-10.0-purple.svg)
![Tests](https://img.shields.io/badge/Tests-380%20passing-brightgreen.svg)
![Build](https://img.shields.io/badge/Build-passing-brightgreen.svg)

## Why local-first?

The index and call graph live in SQLite. Indexing and semantic search send code chunks and query text to your configured embedding provider. Use a local instance of [Ollama](https://ollama.com), [LM Studio](https://lmstudio.ai) or an OpenAI-compatible server to keep those requests on your machine. A remote endpoint receives that data. An MCP client can also forward tool results to its own model.

**Once indexed**, you can look up symbols, inspect direct calls and [trace the impact of a change](#impact-analysis) without an embedding server.

### Scope

SemanticSourceCode is a command-line and MCP tool for C# projects. It requires a local
index and a configured embedding provider. It does not include a hosted service or GUI.

## Highlights

- 🔍 **Semantic Chunking** — Analyzes C# classes, methods, properties, constructors and fields separately
- 🧠 **Local Embeddings** — Uses Ollama, LM Studio or any OpenAI-compatible server (llama.cpp, vLLM) on your own hardware
- 💾 **SQLite Vector Database** — Simple embedded database with cosine similarity search
- 🔎 **Semantic Search** — Find code based on meaning, not just keywords
- 👀 **Watch Mode** — Live incremental re-indexing on file changes (500 ms debounce, Ctrl+C to stop)
- 🔌 **MCP Server** — Give agents fifteen tools for search, source retrieval, symbol lookup and call analysis.
- 📜 **Scriptable Search** — Non-interactive one-shot mode with `--query` for pipes, scripts and agentic use
- ⚡ **Multiple Providers** — Switch between Ollama and LM Studio via configuration
- 🚀 **Enhanced Search Quality** — Content boosting and query expansion for better results
- 🏷️ **Framework Detection** — Automatic detection of ASP.NET Controllers, Services and Middleware
- 📊 **Call Graph Analysis** — Inspect direct callers and callees with source line numbers
- 🧭 **Impact Analysis** — Trace one shortest call path from each upstream caller to the selected method
- **Persistent embedding cache** — Reuse vectors after file moves and branch switches. [Configure retention](#persistent-embedding-cache).
- 🚀 **Bulk Indexing** — Single-transaction WAL writes + batched embedding calls for fast re-indexing

## Search Features

### Hybrid Search (Keyword + Semantic)

The search engine combines semantic similarity with keyword matching:

- **Semantic Score** — Cosine similarity of embeddings (weight: 0.7)
- **Keyword Score** — Matches in class names, member names, and content (weight: 0.3)
- **Base score** — `hybrid_score = 0.7 * semantic + 0.3 * keyword`

For queries with at least three whitespace-separated terms after expansion,
the unique top vector hit receives a small bonus if the keyword list also
contains that chunk. Both scores and weights must be positive and the
vector list must contain a runner-up. By default, the bonus adds 10% of the gap between
the base score and the sum of the weights. With default weights, a base
score of 0.51 becomes 0.559. The factor is an empirical heuristic.

Adaptive threshold estimation uses base scores. Eligibility uses the adjusted
score against the same configured minimum and adaptive cutoff. Weighted
ranking uses the adjusted score too. No extra retrieval or re-index is needed.

#### One result per split method

CLI and MCP searches default to `Search.GroupSplitMethods = true`. After
threshold filtering, the highest-ranked matching fragment represents each
split method. Its chunk ID and line range still point to the matching code.
Grouping uses the stored parent ID, so overloads remain separate. The display
limit applies after grouping. Fewer results may be returned when the ranked
candidate pool contains too few distinct matches. Set this option to `false`
to see each matching fragment separately. No re-index is required.

#### Optional reciprocal rank fusion

Set `Search.Hybrid.UseRrf` to `true` in `appsettings.json` for CLI and MCP.
The default is `false`. Each list contributes `weight * 61 / (60 + rank)`
using one-based ranks. Missing hits contribute zero. Structural boosts apply
after fusion. Eligibility still uses the adjusted hybrid score, so a high rank alone cannot bypass the similarity cutoff.
For example, use semantic and keyword weights of 0.7 and 0.3 respectively.
No re-index is required to change this option.

During a full index run, identical input strings among changed chunks share
one embedding per batch. Each chunk retains its own metadata and ID.
The persistent cache also reuses matching inputs from earlier runs.

### Context Filters

Narrow down search results with structural filters:

```bash
# Only search in controllers
./SemanticSourceCode --mode search --namespace Api.Controllers --http-method GET

# Only search in specific class
./SemanticSourceCode --mode search --class DatabaseService

# File path pattern
./SemanticSourceCode --mode search --file-pattern "*/Controllers/*"
```

Available filters:
| Filter | CLI Flag | Description |
|--------|----------|-------------|
| Namespace | `--namespace` | Match namespace name (exact or partial) |
| Class | `--class` | Match class name |
| HTTP Method | `--http-method` | Match HTTP method (GET, POST, etc.) |
| File Pattern | `--file-pattern` | Match file path (glob pattern) |

### Query Suggestions ("Did you mean...?")

When no strong matches are found, the engine suggests alternative queries based on Levenshtein distance to known class and member names:

```
> DataBase
Do you mean: DatabaseService?
```

Suggestions are computed from the indexed codebase and require no external dependencies.

### Adaptive Threshold

The similarity threshold adjusts automatically based on:

- **Score Distribution** — Percentile-based analysis of result scores
- **Gap Detection** — Elbow method to find natural cutoffs
- **Query Specificity** — Shorter queries get lower thresholds (generic), longer queries get higher thresholds (specific)

Configure in `appsettings.json`:

```json
{
  "Search": {
    "AdaptiveThreshold": {
      "Enabled": true,
      "FloorThreshold": 0.30,
      "CeilingThreshold": 0.85,
      "Percentile": 70
    }
  }
}
```

### Re-Ranking with Structural Signals

Results are re-ranked using structural boosts:

| Signal | Boost | Description |
|--------|-------|-------------|
| ClassName Match | ×1.3 | Query matches class name |
| MemberName Match | ×1.0 | Query matches member name |
| Controller | ×1.1 | ASP.NET Controller detected |
| Service | ×1.1 | Service class detected |
| Middleware | ×1.1 | Middleware class detected |
| Documentation | ×1.05 | Has XML documentation |
| Small File | ×0.9 | Penalty for very small files (often helpers) |

### Configuration

All search features can be configured in `appsettings.json`:

```json
{
  "Search": {
    "MinimumSimilarity": 0.35,
    "TopK": 20,
    "DisplayCount": 5,
    "GroupSplitMethods": true,
    "WeakMatchThreshold": 0.30,
    "Hybrid": {
      "SemanticWeight": 0.7,
      "KeywordWeight": 0.3
    },
    "AdaptiveThreshold": {
      "Enabled": true,
      "FloorThreshold": 0.30,
      "CeilingThreshold": 0.85,
      "Percentile": 70
    },
    "ReRanking": {
      "ClassNameBoost": 1.3,
      "MemberNameBoost": 1.0,
      "ControllerBoost": 1.1,
      "DocumentationBoost": 1.05
    }
  }
}
```

### Embedding Providers

SSC supports three embedding providers, selected via `"Embedding": "Provider"`:

| Provider | Value | Best for |
|----------|-------|----------|
| [Ollama](https://ollama.com) | `ollama` | Default local setup (`ollama pull nomic-embed-text`) |
| [LM Studio](https://lmstudio.ai) | `lmstudio` | LM Studio's local server |
| **OpenAI-compatible** | `openai-compatible` | Any server exposing the OpenAI `/v1/embeddings` API: llama.cpp (`llama-server`), vLLM, a remote endpoint, etc. |

For the OpenAI-compatible provider, configure the endpoint in `appsettings.json`:

```json
{
  "Embedding": {
    "Provider": "openai-compatible"
  },
  "OpenAICompatible": {
    "BaseUrl": "http://localhost:8080/v1",
    "EmbeddingModel": "nomic-embed-text",
    "ApiKey": ""
  }
}
```

- `BaseUrl` may include the `/v1` suffix or not — both work.
- `EmbeddingModel` is optional; when empty, the first model reported by `/v1/models` is used.
- `ApiKey` is sent as a `Bearer` token when set (required for remote endpoints, ignored by local llama.cpp).
Keep API keys out of version control. The CLI loads `appsettings.json` from its working directory. Use a private, untracked copy for credentials.

**Note:** the `auto` provider (default) only auto-detects LM Studio and Ollama. The OpenAI-compatible provider is only used when explicitly configured — pointing it at a remote endpoint is a deliberate choice, since embeddings leave your machine.

## Architecture

```
┌─────────────────┐      ┌──────────────────┐
│  C# Files       │ ───> │   CodeAnalyzer   │ (Roslyn)
└─────────────────┘      └────────┬─────────┘
                                 │ CodeChunks
                                 v
                        ┌──────────────────┐
                        │ EmbeddingProvider│ (Ollama/LM Studio)
                        └────────┬─────────┘
                                 │ float[]
                                 v
                        ┌──────────────────┐
                        │ SqliteVssDatabase│ (vec0)
                        └────────┬─────────┘
                                 │
                                 v
                        ┌──────────────────┐
                        │ SearchEngine     │ (Cosine Sim)
                        └──────────────────┘
```

| Components | Responsibility | File |
|------------|--------------|-------|
| CodeAnalyzer | Roslyn-based code decomposition | Services/CodeAnalyzer.cs |
| SemanticCallGraph | Resolve calls using Roslyn symbols | Services/SemanticCallGraph.cs |
| CallGraphQuery | Query direct calls and traverse upstream callers | Services/CallGraphQuery.cs |
| GraphTools | Register the thirteen graph and symbol tools | Mcp/GraphTools.cs |
| DependencyGraph | Page type dependencies and find shortest directed paths | Services/DependencyGraph.cs |
| Architecture | Aggregate type and method counts, namespace links and coupling rankings | Services/Architecture.cs |
| LegacyRoutes | Conventional Web API routes and WebRequest factories | Services/LegacyRoutes.cs |
| RestRoutes and RestSettings | Match client calls to attributed controller actions and read static URL settings | Services/RestRoutes.cs, Services/RestSettings.cs |
| ReflectionUse | Identify reflection lookup sites during indexing | Services/ReflectionUse.cs |
| EmbeddingCache | Reuse active and archived vectors | Services/EmbeddingCache.cs |
| IEmbeddingService | Provider abstraction | Services/IEmbeddingService.cs |
| EmbeddingServiceFactory | Auto-detect provider | Services/EmbeddingServiceFactory.cs |
| IVectorDatabase | Vector storage with cosine similarity | Services/IVectorDatabase.cs |
| SqliteVssDatabase | SQLite + vec0 implementation | Services/SqliteVssDatabase.cs |
| HybridSearchService | Combines semantic + keyword search | Search/HybridSearchService.cs |
| ResultRanker | Re-ranking with structural signals | Search/ResultRanker.cs |
| QuerySuggester | Levenshtein-based suggestions | Search/QuerySuggester.cs |
| AdaptiveThreshold | Dynamic similarity threshold | Search/AdaptiveThreshold.cs |
| SearchFilter | Context filters (namespace, class, etc.) | Search/SearchFilter.cs |
| QueryExpander | Synonym expansion | Search/QueryExpander.cs |
| CodeChunk | Data model | Models/CodeChunk.cs |

## Getting Started

### Prerequisites

- [.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Either [Ollama](https://ollama.com) or [LM Studio](https://lmstudio.ai) (locally installed)

### Install .NET 10

```bash
# Using the dotnet-install script
curl -sSL https://dot.net/v1/dotnet-install.sh | bash /dev/stdin --channel 10.0 --install-dir ~/.dotnet

# Add to PATH
export PATH="$HOME/.dotnet:$PATH"

# Verify version
dotnet --version  # Should print 10.0.x
```

For other installation methods (Windows, package managers), see the [official .NET 10 documentation](https://learn.microsoft.com/en-us/dotnet/core/install/).

### Setup Ollama (Option 1)

```bash
# Install Ollama (Linux/macOS)
curl -fsSL https://ollama.com/install.sh | sh

# Pull an embedding model
ollama pull nomic-embed-text
```

Default Ollama endpoint: `http://localhost:11434`

### Setup LM Studio (Option 2)

1. Download and install [LM Studio](https://lmstudio.ai) for your platform
2. Open LM Studio and go to the **Developer** tab
3. Start the local server (default port: 1234)
4. Load an embedding model, e.g.:
   - `nomic-ai/nomic-embed-text-v1.5`
   - `sentence-transformers/all-MiniLM-L6-v2`

Default LM Studio endpoint: `http://localhost:1234`

## Auto-Detect Mode

By default, the app uses **auto-detect** — you don't need to configure anything.

Just set:

```json
{
  "Embedding": {
    "Provider": "auto"
  }
}
```

The app will automatically:
1. **Check LM Studio first** (faster, local UI) — port 1234
2. **Fall back to Ollama** — port 11434
3. **Pick whichever is available** with a loaded embedding model

### Why Auto-Detect?

- **Zero-config out-of-the-box** — Install either LM Studio or Ollama, the app just works
- **Respects explicit choice** — Set `"ollama"` or `"lmstudio"` to pin a provider (fallback still works if that one is down)
- **Transparent logging** — The console tells you exactly which provider was chosen and why

### Fallback Behavior

| Config | First Try | Fallback |
|--------|-----------|----------|
| `auto` | LM Studio | Ollama |
| `lmstudio` | LM Studio | Ollama |
| `ollama` | Ollama | LM Studio |

If neither provider is reachable, you'll get a clear error with installation instructions for both.

### Build

```bash
dotnet restore
dotnet build
dotnet test SemanticSourceCode.Tests -c Release
dotnet publish SemanticSourceCode.csproj -c Release
```

## Search benchmark

Compare weighted hybrid search and reciprocal rank fusion (RRF) on the same
snapshot of this repository's `Services/` directory. Run from the repository
root with Python 3.10+, .NET 10 and a local Ollama instance.

```bash
ollama pull nomic-embed-text
dotnet publish SemanticSourceCode.csproj -c Release -o /tmp/ssc-bench
python3 scripts/benchmark_search.py /tmp/ssc-bench/SemanticSourceCode.dll --rounds 3 > results.json
python3 -c 'import json; print(json.load(open("results.json"))["summary"])'
```

Use `--url` for another loopback address and `--model` to request a different
Ollama model. Check the resolved model in the report. The benchmark uses
temporary settings and a fresh SQLite database. It reads the repository's
`Search` settings and changes only `Hybrid.UseRrf` between ranking modes.
Your existing index and configuration remain untouched.

### Compare agreement factors

Run the extended benchmark with the published DLL from this checkout.
The original benchmark above keeps its 24 queries for historical comparisons.

```bash
python3 scripts/benchmark_agreement.py /tmp/ssc-bench/SemanticSourceCode.dll > agreement.json
```

The script uses a single temporary index of `Services/` and tests weighted
ranking and RRF at 0, 0.05, 0.10, 0.15 and 0.20. Each combination runs 120
queries once. The 32 identifiers, 32 English descriptions and 32 German
descriptions target the same 32 members. Each positive group reports
`top1` and `top5` as counts and `mrr5` as the mean reciprocal rank with
misses scored as zero. For 12 unrelated questions per language, `nonempty`
counts queries with any hit and `returned` counts all hits. Lower is better
for these negative controls. Inspect `runs[].samples` for individual ranks.
A single small C# corpus cannot establish the best setting for other projects.

`Search.Hybrid.AgreementFactor` accepts a finite value from 0 to 1. The
default remains 0.10. Set it to 0 to disable the bonus without rebuilding
the index. The sweep overrides this value only in temporary settings.
Use a matching binary because older versions ignore the setting.

### Diagnose missing search results

Run a single diagnostic round against a temporary index.

```bash
python3 scripts/benchmark_search.py /tmp/ssc-bench/SemanticSourceCode.dll --rounds 1 --diagnostics > trace.json
```

Each sample includes the effective threshold and a `stages` object. Each stage
reports candidate count, one-based rank and score for the first matching chunk.
A null rank means no matching chunk at that stage. Different fragments of the
same member may represent it at different stages.

| Stage | Score and order |
|---|---|
| vector, keyword | Original retrieval order and scores, limited to twice TopK per list |
| fusion | Weighted or RRF score, sorted for inspection before filters |
| reranked | Final score after filters and structural boosts, before TopK |
| topK, threshold | Adjusted hybrid score in ranked order, before and after the cutoff |
| grouped, final | Final score after grouping and after the display limit |

`lostAt` identifies the first exclusion (retrieval, filter, topK, threshold,
grouping or displayLimit). It is null for a hit. Compare fusion and reranked
ranks to see whether structural boosts moved a target below a limit.
Retrieval misses only describe the bounded candidate lists.

The flag enables `Search.Diagnostics` only in temporary MCP settings. The
optional MCP field contains candidate IDs and scores. Avoid enabling it on
shared servers. No extra embedding or retrieval calls are made. Use ordinary
runs for timing because trace construction and serialization add overhead.

Each round uses 12 exact member names and 12 English descriptions, each with
one expected class and member. A match on any chunk of that member counts.
The first matching position among five returned chunks determines the score.
A missing target in the index stops the benchmark. A missing search hit
scores zero. Repeated rounds measure variability on the same 24 prompts.

| JSON field | Meaning |
|---|---|
| `initial_seconds`, `unchanged_seconds` | Wall time of a full index and an unchanged repeat, including CLI startup |
| `hit1`, `hit5` | Fraction of queries with the target at rank one or within the first five |
| `mrr5` | Mean reciprocal rank through position five. A second-place hit contributes 0.5 |
| `p50_ms`, `p95_ms` | Median and nearest-rank 95th percentile of MCP request latency |
| `samples` | Per-query rank, elapsed milliseconds, round, expected member and ranking mode |

Two long-lived MCP servers share the index. Each gets one untimed warm-up.
Requests run serially and the mode order alternates across targets and rounds.
Timing includes the embedding request, search and JSON-RPC response. For
comparisons, use the same hardware, model, source revision and settings.
`vec_table` indicates that a native vector table exists. Individual queries
may still fall back to cosine search.

CI runs `python3 -B scripts/test_benchmark_search.py` and exercises one round
with fixed vectors via `scripts/index-integrity.py --benchmark` (supply the
published DLL as the first argument). These checks validate scoring and the
protocol. Use the real-model run above to assess relevance and latency.

## Usage

### 1. Index

```bash
# Index C# files in a directory
./SemanticSourceCode --mode index --path ./src

# Example with absolute path
./SemanticSourceCode --mode index --path /home/user/projects/MyApp
```

#### Persistent embedding cache

Schema v4 adds a history table and a content hash index. Upgrading a v3 index
does not require another embedding pass. Set the history limit in the existing
`Embedding` section of `appsettings.json`.

```json
{
  "Embedding": {
    "Provider": "auto",
    "CacheMaxEntries": 10000
  },
  "Index": {
    "References": true
  }
}
```

`Index:References` controls the source-reference scan behind `find_references`, the dependency tools, `get_dependency_graph`, `get_dependency_path` and `get_architecture`
(default `true`). Turning it off roughly halves a full-scan analysis again;
rows collected by an earlier run are kept.

On an edit or move, the indexer checks the active index for identical input,
then looks up the content hash in SQLite history for the same provider and
model name. Only missing inputs go to the embedding endpoint. Indexing still
checks provider availability. The cache does not accelerate Roslyn analysis.

The log counts reused **chunks** and newly generated **distinct vectors**.
Batching can combine many vectors in a single HTTP request. Run
`--mode doctor` to check cache sizes and non-finite vector values.

Only displaced vectors are retained in history. Entries store a model ID,
content hash, dimension and vector. This includes vectors from deleted files.
The default 10,000 entries need about 29 MiB for 768-dimensional float vectors
plus SQLite overhead. The oldest archived entries are evicted first. To disable
cross-run reuse for changed chunks and clear history, set the limit to zero
and complete an index run. Unchanged chunks still keep their current vectors.
SQLite may retain allocated space. Cache updates commit with the index.

#### Index integrity and upgrades

Schema v3 records the declaration ID in `CodeChunks.ParentChunkId` for every
continuation of a split method. The upgrade derives links from the stored file,
namespace, class, member, type and signature, using chunk index zero. It does
not regenerate embeddings. Read-only graph commands also handle v2 databases
before migration. Back up your index before upgrading.

Schema v2 stores the resolved embedding provider and model name.
Run the first index over the entire
source tree. A legacy index without a model record needs one full embedding
pass. Switching providers or model names requires scanning all roots. Matching history can supply vectors when switching back. If the
database covers unrelated trees, use their common parent or separate databases.
Replacing weights behind an unchanged model name is undetectable. Use a fresh
database for that case.

Indexing reconciles the selected directory with the C# chunks found on disk.
A successful empty scan removes that directory's old entries. Files outside
the selected tree are preserved. Run from the original working directory when
upgrading a database with relative paths. File read errors abort the scan.
Roslyn can still return partial results for syntactically incomplete C#.

Embedding requests finish before the SQLite write transaction begins. Changed
chunks, keywords, native vectors, orphan edge cleanup and the model record
commit together. Pure line shifts update positions without new embeddings.
A concurrent write aborts the update. Run the command again to retry.
An existing native index requires a compatible vec0.so beside the executable.
A new database can use the cosine fallback when the extension is unavailable.

Check the database without starting an embedding service or writing repairs.

```bash
./SemanticSourceCode --mode doctor
```

Exit code 0 means the SQLite integrity check, embedding sizes and relationship
checks passed. Exit code 1 indicates an anomaly or an unreadable database.
This check does not compare the index with the filesystem. Use index mode
to reconcile the source tree.

Run the CLI, watcher and MCP lifecycle test with a local HTTP fixture.
Append `--native` to require a working sqlite-vec module.

```bash
dotnet publish SemanticSourceCode.csproj -c Release -o /tmp/ssc-publish
python3 scripts/index-integrity.py /tmp/ssc-publish/SemanticSourceCode.dll
```

#### Roslyn call graph

Run a full index once after upgrading to populate the existing CallEdges table.
Use a method or constructor ID from the JSON search results.

```bash
./SemanticSourceCode --mode index --path ./src
./SemanticSourceCode --mode search --query Save --format json
./SemanticSourceCode --mode graph --id <chunk-id>
```

Replace `<chunk-id>` with the selected result's `id`. Graph queries read SQLite
directly and work without an embedding server. The JSON arrays `callers` and
`callees` contain the adjacent member's ID, file, class, signature and the
one-based call line in the caller's file. Multiple calls to the same target
on one line share an entry. For split methods, pass any result ID to `graph`
or `impact`. Both resolve it to the declaration. The returned graph `id` and
impact `root.id` identify the first chunk. Overloads remain separate.

Each directory scan creates a single Roslyn compilation with runtime framework
references. It does not evaluate MSBuild projects, NuGet dependencies or custom
compilation symbols. Index one coherent source tree at a time. Results describe
static bindings in that compilation. They can differ from a project build.
The index includes declared methods on classes, interfaces, records and structs,
plus explicit class constructors. Calls through interface variables point to
their statically bound interface method. Generic types carry their arity in the
reported class name (`IStore`1`, nested `Outer`1.Inner`2`), so `IStore` and
`IStore<T>` never share a chunk ID; non-generic names and IDs are unchanged.
Overloads, generic calls and extension methods use the compiler's selected symbol.
Unresolved, ambiguous and dynamic calls are skipped. Runtime interface dispatch, virtual
overrides, reflection, deferred lambdas and local function bodies are outside
the graph. An empty list therefore does not prove a member is unused.

#### Impact analysis

Suppose `Checkout.Submit` calls `OrderService.Save`, which calls `Repository.Write`. Before changing `Write`, inspect both callers. Run these commands from the directory containing the same `appsettings.json` used for indexing.

```bash
./SemanticSourceCode --mode search --query "Repository.Write" --format json
```

Check the class, signature and file before copying the matching result's `id`. If the embedding server is offline, use the MCP tool `find_symbol` to get an ID instead.

```bash
CHUNK_ID='replace-with-the-selected-id'
./SemanticSourceCode --mode impact --id "$CHUNK_ID" --depth 2 --limit 50
```

| Result | Depth | Call path shown here as names |
|---|---:|---|
| Direct caller | 1 | OrderService.Save → Repository.Write |
| Indirect caller | 2 | Checkout.Submit → OrderService.Save → Repository.Write |

The JSON report contains `root`, `results`, `maxDepth` and `truncated`. Each result includes `symbol`, `depth`, `callLine` and a `path` of IDs. The line number points to the first call along that path in the reported caller. Recursive paths cannot return the root as its own impact result.

Use `--mode graph` for direct call sites in both directions. Use `--mode impact` for distinct upstream callers. Depth defaults to 3 (1–10), and the result limit defaults to 50 (1–200). A true `truncated` means the result limit omitted callers within the requested depth. Even a complete result only covers statically resolved calls in the index.

### 2. Watch (live incremental indexing)

```bash
# Start watch mode on a directory
./SemanticSourceCode --mode watch --path ./src
```

Watch mode scans the directory again after each burst of C# changes. This
refreshes bindings in untouched files when another file introduces a better
overload. Embeddings remain incremental. The full compilation costs extra CPU
and memory on large trees. Searches see the previous snapshot until commit.

- **Debounce** — Rapid file events are coalesced
  into a single re-index (default: 500 ms).
- **Excluded directories** — `bin/`, `obj/`, `.git/`, `.vs/`, `.idea/`,
  `node_modules/`, `dist/`, `build/` are ignored by the watcher. A full scan still reads the entire tree.
- **Stop** — Press `Ctrl+C` to stop watching. The watcher exits cleanly,
  no leftover background tasks.

Example workflow:

```bash
# Terminal 1: start watching
./SemanticSourceCode --mode watch --path ./src

# Terminal 2: edit a file
vim ./src/Services/MyService.cs   # → re-indexes automatically

# Terminal 3: search while watching
./SemanticSourceCode --mode search
```

### 3. Search

**Interactive mode:**

```bash
# Start interactive search mode
./SemanticSourceCode --mode search
```

Example queries:
- "How do I find all files in a directory?"
- "Database connection handling"
- "Async HTTP client"
- "User authentication"

**Non-interactive (one-shot) mode:**

```bash
# Default (text format) — prints human-readable results, exits
./SemanticSourceCode --mode search --query "arithmetic calculation"

# JSON output — for piping into jq, scripts, or other tools
./SemanticSourceCode --mode search --query "arithmetic calculation" --format json

# Quiet output — only the top-1 result, one line
./SemanticSourceCode --mode search --query "Add" --quiet

# Short flags
./SemanticSourceCode --mode search -q "Add" -f json -l 2

# With structural filter
./SemanticSourceCode --mode search -q "Query" --namespace MyApp.Data
```

The one-shot mode is perfect for scripts and agentic use:

| Flag | Description |
|------|-------------|
| `--query, -q` | The search query (triggers non-interactive mode) |
| `--format, -f` | `text` (default), `json`, or `quiet` |
| `--limit, -l` | Max results to display |
| `--quiet` | Shorthand for `--format quiet` |
| `--namespace` | Filter to chunks in this namespace |
| `--class` | Filter to chunks in this class |
| `--http-method` | Filter to controller methods with this verb |
| `--file-pattern` | Filter to files matching this glob |

**Exit codes** (non-interactive only):
- `0` — at least one result found
- `1` — no results, validation error, or DB not initialized

### 4. MCP Server (for AI agents)

```bash
# Start the MCP server over stdio
./SemanticSourceCode --mode mcp
```

The server speaks **JSON-RPC 2.0** over **stdin/stdout** (MCP standard). It
exposes fifteen tools for AI agents.

| Tool | Description |
|------|-------------|
| `search_code` | Semantic search with optional `namespace`, `class`, `filePattern`, `limit` filters |
| `get_chunk_by_id` | Fetch a single indexed chunk by its semantic ID |
| `find_symbol` | Exact case-sensitive member `name`, optional `className`. Returns matching indexed chunks and IDs |
| `get_symbol_context` | Declaration, direct calls and interface mappings in one read-only snapshot |
| `find_implementations` | Indexed implementation methods for an interface method ID |
| `find_contracts` | Interface methods implemented by the supplied method ID |
| `get_dependency_graph` | Directed type graph with source, reflection and REST evidence |
| `get_dependency_path` | Shortest dependency path between two source type IDs |
| `get_architecture` | Namespace counts, coupling, connected source types and reflection sites |
| `find_references` | Bound source locations for a method, constructor, property, field or type |
| `find_dependencies` | Direct source types used by the given type |
| `find_dependents` | Source types directly using the given type |
| `find_callers` | Distinct direct callers of `id`, including direct recursion |
| `find_callees` | Distinct direct targets of `id`, including direct recursion |
| `analyze_impact` | Potential upstream callers of `id` up to `depth` hops (default 3, range 1–10) |

The last thirteen tools read SQLite directly. They accept `limit` from 1 to 200 (default 20 for `get_architecture`, 50 otherwise). Run `--mode index` once with the Roslyn graph version before using them. For split methods, pass any chunk ID to `get_symbol_context`, `find_callers`, `find_callees` or `analyze_impact`. Each returns the declaration as `root`. Use the original search result ID with `get_chunk_by_id` to fetch the exact matching section.

**Explore the dependency graph**

Run `--mode index --path ./src` per source root with `Index:References` enabled
(default). Schema v8 adds nullable `Line`, `Col` and `SiteKind` to `TypeEdges`.
Reindexing fills these fields for unchanged code too. Existing embeddings can
be reused. Disabling reference collection leaves the last snapshot in place.
Both tools read SQLite offline. When multiple roots are indexed, supply
`scope` as an absolute index root. Each query covers one root.

Call `get_dependency_graph` with `{}` or `{"offset":0,"limit":50}`.
Nodes have a Roslyn type `id`, `kind` and `namespace`. Directed edges include
`source`, `target`, `kind`, `confidence`, `file`, `line`, `column` and `siteKind`.
The direction goes from the consumer to the type it uses. For example:

```json
{
  "source": "T:Demo.Service",
  "target": "T:Demo.Store",
  "kind": "member",
  "confidence": "resolved",
  "file": "/src/Service.cs",
  "line": 12,
  "column": 17,
  "siteKind": "call"
}
```

| Confidence | Evidence | Path behavior |
|---|---|---|
| `resolved` | Direct source type dependency bound by Roslyn | Included |
| `candidate` | Reflection lookup or REST call with a possible indexed target | Opt in with `includeCandidates` |
| `unresolved` | Target unavailable, returned as JSON null | Never traversed |

`kind` is one of the dependency reasons listed below, or `reflection` or `rest` for
evidence outside the static type graph.
`confidence` says how firm that evidence is. Filtering on the reason list alone
therefore drops all reflection and REST rows. `siteKind` names the reference that
produced the example: `call` (method invocation), `method` (method group),
`property`, `field`, `constructor` (object creation or `base`/`this`
initializer) or `type` (type reference). REST uses the HTTP verb. Reflection keeps each lookup and puts
the API name in `siteKind`.

Static edges retain one example per source, target, reason and file; the
dependency reasons are listed further down. A constructor parameter does not
prove a DI registration. Positions use one-based lines and UTF-16 columns: a
constructor site points at `new`, a reflection site at the API name. For
individual method calls use `find_callers` and `find_callees`. COM/DCOM
discovery is outside this version.

Use `nextOffset` as the next `offset` until it is null. Each page contains
up to `limit` edges and up to `limit` types (including isolated types), plus
all endpoint nodes for the page. Merge nodes by ID and keep parallel edges.
`truncated` is true exactly when `nextOffset` is not null — further pages
exist; it does not mean the current page dropped something. Each page reads a
separate snapshot. Restart pagination after reindexing.

Call `get_dependency_path` with
`{"source":"T:Demo.Service","target":"T:Demo.Store","includeCandidates":false}`.
Breadth-first search returns one shortest directed path by hop count. When
enabled, candidate edges cost one hop too. The response includes `found`,
`hops`, ordered `edges` and `truncated`. The limit caps returned steps only.
Known identical endpoints have zero hops. Unreachable pairs have null hops.
Unknown IDs return an error. Paths describe structural dependencies and
do not establish runtime execution order.

**Trace REST calls**

Schema v9 adds `RestSites`. Existing v8 graphs remain readable. Reindex with
`Index:References` enabled to populate REST evidence. Include client and
controller source under the same index root. The scanner uses the existing
Roslyn compilation, makes no HTTP requests and generates no extra embeddings.

For example, consider this client call and controller action:

```csharp
// Inside Demo.Frontend, with a System.Net.Http.HttpClient named client
await client.GetAsync($"api/orders/{orderId}");

[Route("api/[controller]")]
public class OrdersController : ControllerBase
{
    [HttpGet("{id:int}")]
    public IActionResult Get(int id) => Ok(id);
}
```

With both classes in namespace `Demo`, a `get_dependency_graph` edge can look like this:

```json
{
  "source": "T:Demo.Frontend",
  "target": "T:Demo.OrdersController",
  "kind": "rest",
  "confidence": "candidate",
  "file": "/src/Frontend.cs",
  "line": 12,
  "column": 22,
  "siteKind": "GET",
  "actionId": "M:Demo.OrdersController.Get(System.Int32)"
}
```

The position identifies the client method name. `siteKind` holds the HTTP
verb or `?`. A single matching action is a candidate. Host and deployment
identity are not verified. Zero or multiple matches produce an unresolved
edge with null target and no action ID. Use `get_dependency_path` with
`includeCandidates: true` to traverse candidates, including reflection.
REST evidence does not change static type rankings or caller lists.

| Input | Supported examples |
|---|---|
| ASP.NET Web API 2 and ASP.NET Core | Public instance actions with GET, POST, PUT, PATCH or DELETE attributes, `RoutePrefix`, `Route`, `[controller]`, `[action]` and absolute templates |
| HttpClient | GetAsync, GetStringAsync, GetByteArrayAsync, GetStreamAsync, PostAsync, PutAsync, PatchAsync, DeleteAsync and common JSON helpers |
| WebClient | DownloadString, DownloadData, their TaskAsync forms, UploadString and UploadData |
| RestSharp | Execute/ExecuteAsync with simple RestRequest construction inline or in a local variable, plus ExecuteGetAsync and ExecutePostAsync |
| Address | String literals, constants, simple concatenation, interpolated parameter segments and single-argument Uri construction |

Matching ignores case, query and fragment. Whole-segment route parameters
are supported; `int`, `long` and `guid` check literal values, while every other
constraint (`min(1)`, `alpha`, `regex(...)`) accepts any value and can therefore
produce a false candidate. Interpolated parameters are placeholders. They do not
prove a constraint is satisfied. Controllers are recognised through the
`Controller` suffix, an `[ApiController]` attribute or a base type chain that
reaches `Controller`, `ControllerBase` or `ApiController`. Custom routing,
minimal APIs, wrappers, request mutation, arbitrary data flow, catch-all and
multi-segment templates may be missed or misclassified. Calls from a controller
to its own route are not reported. The lightweight scan uses syntax hints for
framework attributes and client types when project references or implicit
imports are unavailable.

A partial controller keeps one row per call, in the file that holds it, so
designer files and split classes stay separate. Address matching does not
follow reassignment: once a local is written again, its initializer no longer
counts and the call stays unresolved.

Configuration lookup starts at the caller's directory and stops at the index
root. It uses the nearest matching file (up to 1 MiB). Examples include
`_configuration["Remote:Base"]` from nested appsettings.json keys and
`ConfigurationManager.AppSettings["Api"]` from web.config appSettings.
A simple BaseAddress initializer or earlier assignment in the same block can
supply the base for a relative URL; the two are combined with `Uri` rules, so a
base without a trailing slash drops its last segment — the same resolution the
runtime applies. Environment overrides and runtime configuration providers are
not evaluated. Rerun indexing after config-only edits. REST rows store
identifiers, verb and location only. The existing source index still contains
code literals and may send code to the configured embedding provider. Keep
secrets out of source.

**Classic .NET Framework Web API**

The REST scan also recognizes conventional routes on classes directly
derived from `ApiController`. Include the route registration, client and
controller sources in the same index root. For example, a registration in
`WebApiConfig.cs` or `Global.asax.cs` can look like this:

```csharp
config.Routes.MapHttpRoute(
    name: "DefaultApi",
    routeTemplate: "api/{controller}/{id}",
    defaults: new { id = RouteParameter.Optional });
```

With this mapping, a GET to `api/customer/123` can point to
`CustomerController.Get(int id)`. A GET to `api/customer` can select
`Get()`. Known HTTP attributes override method-name prefixes. The scanner
also recognizes a literal `{action}` segment and common integer and GUID
ID parameters. A method with an `id` parameter keeps its `{action}` route and
binds the value from the query string; the id guard only applies to a template
that ends in `{id}`. A missing map does not imply a default route. A method
with an explicit `Route` can still use a verb inferred from its name.

The scanner recognizes framework `WebRequest.Create` and
`WebRequest.CreateHttp` calls, including a cast to `HttpWebRequest`.
For a simple local variable it follows constant `Method` assignments and
property writes such as `Headers` or `ContentType` up to the first send call.
Handing the request to another method leaves the verb unknown. GET is the
default. Dynamic verbs and unknown targets stay unresolved.
Locations refer to the factory call. The analysis does not prove a request
was sent. It does not execute startup code, read Global.asax markup, follow
aliases or reproduce route ordering, custom handlers, arbitrary defaults,
query-string selection, model binding or runtime controller selection.
All matching registrations under a root are considered together. Use
separate roots for unrelated applications when their route names overlap.

**Isolated regression sample**

`SemanticSourceCode.Tests/Fixtures/LegacyWebApi` targets .NET Framework 4.7.2.
It is a separate build fixture. SemanticSourceCode itself still uses .NET 10.
Its entry point initializes a Web API configuration without sending requests.
The end-to-end test scans only its C# sources, checks both HTTP verbs offline
and removes the registration to verify stale links disappear.

```bash
dotnet restore SemanticSourceCode.Tests/Fixtures/LegacyWebApi --locked-mode
python3 -B scripts/check_legacy_fixture.py
dotnet build SemanticSourceCode.Tests/Fixtures/LegacyWebApi -c Release --no-restore
```

The sample has a separate lockfile and license metadata check. Its Web API
packages use Microsoft license terms. The fixture and its build outputs are
excluded from the application dependency inventory and distribution. Do not
ship its binaries with the application. Review changed terms and hashes
before updating `reviewed-licenses.json`.

**Explore architecture**

Run `--mode index --path ./src` once per root after upgrading to schema v9.
Keep `Index:References` enabled. Disabling it retains the previous snapshot.
`get_architecture` reads SQLite offline without invoking Roslyn or an embedding provider.

Start with `{}`, or pass `{"namespace":"App.Services","limit":10}`.
The case-sensitive namespace filter includes descendants such as `App.Services.Api`
and excludes `App.ServicesExtra`. Use `""` for the global namespace.
When several roots have architecture data, supply one absolute `scope`; a
relative path is rejected.

- `totals` covers the entire selection. `namespaces` ranks individual namespaces by type count.
  Types include classes, interfaces, structs, enums and delegates. Record classes count as classes.
  `classes`, `interfaces`, `structs`, `enums` and `delegates` are counted separately and add up
  to `types`. Methods count explicit method declarations, including overloads and interface methods.
  Constructors, accessors, operators and local functions are excluded. Partial declarations count once.
  Top-level statements and code outside a type declaration are outside the type graph, so they
  contribute neither types nor reflection sites.
- `dependencies` ranks directed namespace links by distinct source/target type pairs.
  Repeated references and multiple reasons count once. Links crossing the filter boundary
  are included in both directions. Links within one namespace are omitted.
- `topTypes` ranks selected types by incoming plus outgoing direct dependencies across the
  whole root, breaking ties by incoming count and then type ID. Follow a returned `id`
  with `find_dependencies` or `find_dependents` to investigate. These are starting points
  for exploring coupling, not runtime entry points.
- `limit` applies independently to each list. The corresponding `truncated` flags indicate
  omitted items. An unmatched namespace returns empty lists and zero totals.

**Reflection in the architecture report**

The same scan stores type metadata in `ArchitectureTypes` and reflection call
locations in `ReflectionSites`. Both refresh with the reference snapshot.
No user assembly is loaded or executed to infer these links.

For example, given `System.Type.GetType("Demo.Order")` inside `App.Loader`
and an indexed `Demo.Order`, the response includes a section like this:

```json
{
  "reflection": {
    "candidates": 1,
    "unresolved": 0,
    "sites": [
      {
        "source": "T:App.Loader",
        "target": "T:Demo.Order",
        "api": "System.Type.GetType",
        "file": "/src/Loader.cs",
        "line": 8,
        "column": 21
      }
    ]
  }
}
```

Counts are call sites before limiting. Sites are ordered by file, line and
column (one-based UTF-16). The column is the start of the API name (`GetType`,
`GetMethod`), not of the receiver or the `typeof` expression. The namespace
filter matches either endpoint. For an unresolved site only the source can match.
Check `truncated.reflection` for omitted sites. A candidate identifies a possible
source type, not a successful lookup, member invocation or DI registration.

| Bound API | Candidate source |
|---|---|
| `Type.GetType`, `Assembly.GetType`, `Assembly.CreateInstance` | Constant metadata name, including constant concatenation and nested types with `+` |
| `Activator.CreateInstance` | Generic type argument, direct `typeof(T)` with a known named type, or constant type name |
| `Type.GetMethod`, `GetProperty`, `GetField`, `GetConstructor`, `GetEvent`, `GetMember`, `InvokeMember` | Direct receiver such as `typeof(Order).GetMethod("Save")` |

Dynamic names, assembly-qualified strings, external types and indirect receivers
usually yield `target: null` and increment `unresolved`. The scan does not follow
variable assignments or verify assembly identity. Unbound calls, custom wrappers
and other APIs can be missed. Ordinary `object.GetType()` is ignored.
Reflection evidence does not add edges to `find_dependencies`, `find_dependents`
or the coupling rankings. Explicit type references such as `typeof(Order)`
still count through the normal source graph.

**Find source references**

After upgrading, run `--mode index --path ./src` once for each source root to
populate schema v9. Keep declarations and uses under the same root. Reference
locations require no extra embeddings and can be queried offline.

Call `find_references` with a chunk ID from `find_symbol` or a case-sensitive
Roslyn documentation ID, for example `{"id":"P:Demo.Order.Price","limit":20}`.
For types use `T:Demo.Order` (generic example ``T:Demo.Box`1``). For a field
use `F:Demo.Order.count`. A shared field chunk identifies the first variable.
Use the field documentation ID for additional variables.

The response contains the resolved `target`, ordered `results` and a `truncated`
flag. Each hit has a `file`, one-based `line` and `column` (UTF-16), and `kind`.
Multiple uses on one line are separate hits. A known symbol with no uses
returns an empty list. Unknown IDs and ambiguous IDs across roots return errors.

Roslyn must bind the reference to an indexed declaration. Declarations,
comments, string matches and unresolved calls are excluded.
The scan covers names, object creation and constructor initializers.
Implicit calls such as enumeration and reflection targets may be missed.

Tracked declarations are types (class, struct, interface, record, enum),
delegates, methods, explicit constructors, properties and fields. Enum members,
events and indexers are not tracked; their documentation IDs answer with an
unknown-symbol error. A constructor reference is only reported when the
constructor is declared explicitly, and a target-typed `new()` records nothing:
`new Box()` records the type use, not an implicit constructor.

Collecting references roughly doubles the analysis time of a full scan. Set
`"Index": { "References": false }` in `appsettings.json` to skip collection;
the rows of an earlier run stay untouched and queries keep serving them.

**Explore direct type dependencies**

Run `--mode index --path ./src` once after upgrading to schema v9. Keep
`Index:References` enabled (default). Disabling it freezes architecture, REST, reflection, reference
and dependency data. Queries run offline and require no extra embeddings.

- Call `find_dependencies` with `{"id":"T:Demo.OrderService"}` to see which
  source types the service uses.
- Call `find_dependents` with `{"id":"T:Demo.IStore"}` to see who uses the
  interface. This includes implementers and consumers.

Use case-sensitive Roslyn type IDs, including generic arity (e.g. ``T:Demo.Box`1``).
If multiple roots declare the same ID, pass the absolute index root as `scope`;
a relative path is rejected.
Each response includes `id`, `scope`, `results` and `truncated`. Each result
contains a type `id` and sorted `reasons`. The limit counts distinct types.

| Reason | What Roslyn found |
|---|---|
| `constructorParameter` | Type in a constructor parameter, including primary constructors and generic arguments |
| `baseList` | Type in a base class or interface list |
| `construction` | Reference to an explicitly declared constructor |
| `member` | Use of a method, property or field declared by the type |
| `type` | Other type use, such as a return type, local declaration, type constraint or attribute |

Only direct, non-self references bound by the source scan are included.
External libraries and unresolved symbols are omitted. Constructor parameters
are evidence of a dependency but do not establish runtime DI registrations.
An attribute application counts as a `type` dependency even when its
constructor is implicit and therefore not indexed. The table also holds one
internal `declaration` row per indexed type, so a type without neighbours
still resolves; it is never returned.

`scope` is normalised to an absolute root without a trailing separator. A
scope without data for the requested type answers with its own error, distinct
from an unknown type ID.

**Navigate interface methods**

Run `--mode index --path ./src` once after upgrading, with contracts and
implementations under the same root. Existing indexes can be reused. New
declarations may need embeddings. Subsequent graph queries work offline.

1. Call `find_symbol` with `{"className":"IOrderService","name":"CancelOrder"}`.
   Inspect the signature to select the correct overload.
2. Pass its ID to `find_implementations`. Each `results[].symbol` identifies
   a method declaration. An inherited implementation points to the declaring
   base method, and every override in a derived class is its own declaration,
   so a slot with overrides returns one result per declaration. Multiple
   classes sharing one body produce one result.
3. Pass an implementation ID to `find_contracts` to navigate back. To trace
   callers through an interface, run `find_callers` on the contract ID.

Roslyn resolves implicit and explicit implementations and maps constructed
generic methods back to source declarations. Relationships are stored as
`roslyn-implements` edges, separate from calls. They do not expand impact
paths. The tools do not select runtime DI registrations, report property
accessors or infer implementations outside the scanned sources. Default
interface bodies do not produce self-links, and a body declared on a derived
interface is reported as the implementation of the slot it serves, even when no
class implements that interface yet. A mapping has no call site.

**One-call symbol context**

Choose the exact overload by ID from `find_symbol` or `search_code`. After MCP
initialization, send the following request on one line.

```json
{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_symbol_context","arguments":{"id":"replace-with-the-selected-id","limit":10,"maxBytes":16384}}}
```

Parse `result.content[0].text` as JSON after checking `result.isError`.
The `root` includes the declaration ID, file, namespace, class, member,
signature and start line. Each entry in `callers` and `callees` contains a
`symbol` and the first `callLine` in the calling method. Direct recursion is
included. The `contracts` and `implementations` lists contain related symbols
with a null `callLine`. Their flags are `contractsTruncated` and
`implementationsTruncated`.

The limit applies separately to each list. The builder alternates between
callers, callees, contracts and implementations. It keeps a prefix per list.
If one entry does not fit, smaller entries later in that list are also omitted.
Check each truncation flag before assuming the corresponding list is complete.

`maxBytes` bounds the inner JSON text in UTF-8 bytes (1,024–65,536, default
16,384). All four lists share this budget with the declaration. At about 400
bytes per neighbour, roughly 38 entries **in total** may fit, depending on
paths and signatures. Raise `maxBytes` or use a directional tool if needed.
The MCP envelope is extra. An oversized declaration returns a tool error.
Use `get_chunk_by_id` for source text. The graph tools work offline after
indexing with interface support.

**Example agent workflow**

1. Call `find_symbol` with `{"name":"Write","className":"Repository"}`. Inspect `results[].symbol.signature` and copy the matching `results[].symbol.id`.
2. Call `analyze_impact` with that ID. It returns the same [impact report](#impact-analysis) as the CLI.
3. For each caller you want to inspect, pass its `symbol.id` to `get_chunk_by_id`. Use `find_callees` to check the calls it makes.

Example JSON-RPC request after MCP initialization. Replace the ID placeholder and send the request on one line over stdin.

```json
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"analyze_impact","arguments":{"id":"replace-with-the-selected-id","depth":2,"limit":50}}}
```

Check `result.isError` before parsing `result.content[0].text` as JSON. An unknown chunk ID returns a tool error. A valid ID with no indexed callers returns an empty `results` array.

Status messages go to **stderr** so the JSON-RPC channel on **stdout**
stays clean for client parsing.

**Example project-local `.mcp.json`**

```json
{
  "mcpServers": {
    "semantic-source-code": {
      "command": "SemanticSourceCode",
      "args": ["--mode", "mcp"]
    }
  }
}
```

Start the client with the correct working directory for `appsettings.json` and the index. After restarting the client, use `tools/list` to verify that all fifteen tools are available.

## Configuration

Edit `appsettings.json` to switch providers. Use `"auto"` (default) for zero-config behavior, or explicitly pin a provider.

### Auto-Detect (default — recommended)

```json
{
  "Embedding": {
    "Provider": "auto"
  },
  "Ollama": {
    "BaseUrl": "http://localhost:11434",
    "EmbeddingModel": "nomic-embed-text"
  },
  "LMStudio": {
    "BaseUrl": "http://localhost:1234",
    "EmbeddingModel": "text-embedding-nomic-embed-text-v1.5"
  },
  "Database": {
    "Path": "codechunks.db"
  }
}
```

### Use Ollama (explicit)

```json
{
  "Embedding": {
    "Provider": "ollama"
  },
  "Ollama": {
    "BaseUrl": "http://localhost:11434",
    "EmbeddingModel": "nomic-embed-text"
  },
  "Database": {
    "Path": "codechunks.db"
  }
}
```

### Use LM Studio (explicit)

```json
{
  "Embedding": {
    "Provider": "lmstudio"
  },
  "LMStudio": {
    "BaseUrl": "http://localhost:1234",
    "EmbeddingModel": "text-embedding-nomic-embed-text-v1.5"
  },
  "Database": {
    "Path": "codechunks.db"
  }
}
```

### Configuration Options

| Section | Key | Default | Description |
|---------|-----|---------|-------------|
| `Embedding` | `Provider` | `auto` | Provider: `auto`, `ollama`, or `lmstudio` |
| `Ollama` | `BaseUrl` | `http://localhost:11434` | Ollama API endpoint |
| `Ollama` | `EmbeddingModel` | `nomic-embed-text` | Model name in Ollama |
| `LMStudio` | `BaseUrl` | `http://localhost:1234` | LM Studio API endpoint |
| `LMStudio` | `EmbeddingModel` | `text-embedding-nomic-embed-text-v1.5` | Model identifier for LM Studio |
| `Database` | `Path` | `codechunks.db` | SQLite database file path |
| `Chunking` | `MaxChunkSize` | `1000` | Maximum tokens per chunk |
| `Chunking` | `OverlapTokens` | `100` | Overlap between chunks |

### Query Expansion

Search queries are automatically expanded with synonyms and related terms. You can customize this in `appsettings.json`:

```json
{
  "QueryExpansion": {
    "db": "database,sql,entity framework",
    "http": "web,api,rest,endpoint",
    "async": "asynchronous,task,background"
  }
}
```

## Technical Details

### Chunking Strategy

Each C# class is split into separate chunks:

- **Methods** — With signature, body and XML documentation
- **Properties** — Including getter/setter logic
- **Constructors** — Separate initialization logic
- **Fields** — With type and initialization

### Search Quality Enhancements

To improve search quality, the tool implements several techniques:

#### Content Boosting

Each code chunk is enhanced with additional metadata to improve search relevance:

- **Class Name Boosting** — Class names are repeated to increase their weight
- **Member Name Boosting** — Member names are emphasized for better matching
- **Framework Metadata** — Framework-specific terms are added for ASP.NET components

#### Query Expansion

Search queries are automatically expanded with synonyms and related terms:

- `db` → `database`, `sql`, `entity framework`
- `http` → `web`, `api`, `rest`, `endpoint`
- `async` → `asynchronous`, `task`, `background`
- `sensor` → `ultrasonic`, `distance`, `color`, `gyro`
- `file` → `io`, `read`, `write`, `stream`

### Embedding Providers

#### Ollama
- Uses the Ollama HTTP API (`/api/embeddings`)
- Compatible with all Ollama embedding models
- Default: `nomic-embed-text` (768 dimensions)
- Alternatives: `mxbai-embed-large`, `all-minilm`

#### LM Studio
- Uses the OpenAI-compatible HTTP API (`/v1/embeddings`)
- Works with any model loaded in LM Studio
- Default: `text-embedding-nomic-embed-text-v1.5`
- Supports models from HuggingFace, GGUF, etc.

### Vector Search

Cosine similarity implementation:

```csharp
similarity = (A · B) / (||A|| × ||B||)
```

## Troubleshooting

### No embedding provider available

If you see:

```
No embedding provider available.
```

Make sure at least one of these is running:

**LM Studio:**
1. Open LM Studio and go to the **Developer** tab
2. Start the local server (toggle should be green)
3. Load an embedding model (e.g. `nomic-embed-text-v1.5`)
4. Verify: `curl http://localhost:1234/v1/models`

**Ollama:**
```bash
# Pull an embedding model
ollama pull nomic-embed-text

# Ensure Ollama is running
ollama serve

# Verify
curl http://localhost:11434/api/tags
```

The app is set to `auto` by default, so it will pick whichever is available.

### LM Studio has no models loaded

If you see:

```
LM Studio erreichbar, aber kein Modell geladen.
```

Go to the **Developer** tab in LM Studio, load an embedding model, and make sure the server is started.

### Ollama not reachable

```bash
# Check if Ollama is running
curl http://localhost:11434/api/tags

# Start Ollama
ollama serve
```

### LM Studio not reachable

1. Open LM Studio and go to the **Developer** tab
2. Ensure the server is started (toggle should be green)
3. Verify the port in `appsettings.json` matches the displayed port
4. Test with: `curl http://localhost:1234/v1/models`

### No search results

1. Make sure indexing completed successfully
2. Check `codechunks.db` file size (should be > 0 bytes)
3. Use more specific search terms
4. Verify your embedding provider is running and the model is loaded

### Slow indexing

- Embedding generation is CPU-intensive — expect slower performance on Raspberry Pi or low-power devices
- Tune `Embedding.BatchSize` in `appsettings.json` to match your provider and available memory.
- Consider using a machine with GPU support for faster embedding generation

## Contributing

We welcome contributions! Please see [CONTRIBUTING.md](CONTRIBUTING.md) for details.

- Report bugs via [GitHub Issues](https://github.com/YOUR_USERNAME/SemanticSourceCode/issues)
- Request features via [GitHub Discussions](https://github.com/YOUR_USERNAME/SemanticSourceCode/discussions)
- Submit pull requests following our PR template

## License and distribution

The project's own code is distributed under the [MIT license](LICENSE).
Third-party components retain their respective licenses. Product names identify
compatible tools and services. No affiliation or endorsement is implied.

### Prepare a distribution

Use a fresh output directory for each build. From the repository root on Linux
with Python 3.10+ and the .NET SDK, run the following commands together.

```bash
out="$(mktemp -d)"
dotnet restore SemanticSourceCode.Tests/SemanticSourceCode.Tests.csproj
dotnet publish SemanticSourceCode.csproj -c Release --no-restore -o "$out"
python3 -B scripts/check_licenses.py "$out"
```

Only distribute the complete directory after a successful check. Plain
`dotnet publish` includes the project license and native notices. The Python
step adds the NuGet notices and inventories. Start again with a fresh directory
after a failed run. CI runs the same check and archives the review files as
`dependency-notices`.

- `THIRD-PARTY-NOTICES.txt` covers the bundled Linux ARM64 sqlite-vec binary and
  names the SQLite engine that the native `e_sqlite3` builds embed. The check
  compares the published files against the checkout and verifies the reviewed
  binary hash. Replacing the binary requires a fresh review.
- `nuget-notices/` contains application package license and notice files.
  For packages without a license file, the script combines the declared
  copyright with the MIT or Apache 2.0 terms.
- `nuget-inventory.json` lists restored application and test-only packages,
  direct or transitive status in the indicated project, and archive hashes.
- `sbom.cdx.json` is a CycloneDX 1.6 component inventory of the application
  restore (including build dependencies) and sqlite-vec. It excludes test-only
  dependencies, the SDK, host runtime, operating system and external models.
  Hashes refer to NuGet archives and the native extension. Every run stamps its
  own `serialNumber` and `metadata.timestamp`, so archives of two builds differ;
  the notices and the inventory stay identical across runs.

### Review policy

The check accepts exact MIT and Apache-2.0 expressions, plus BSD-3-Clause
for test-only dependencies. Other expressions, file-only licenses and missing
metadata require review. The only legacy exception is test-only
`xunit.abstractions/2.0.3` with its original license URL, classified under
[Apache-2.0](https://github.com/xunit/abstractions.xunit/blob/main/license.txt).
Review changed dependencies, upstream terms, attribution and bundled native
code before extending the policy. Keep original third-party notices intact.

The check reads package metadata and local files. It cannot establish source
authorship, identify copied code or clear trademarks. A package can also bundle
further third-party code without shipping its own notice:
`SQLitePCLRaw.lib.e_sqlite3` carries native SQLite builds and no license file,
so its generated notice repeats only the declared license. Such a package needs
a manual entry — here the public-domain SQLite core is named in
`THIRD-PARTY-NOTICES.txt` and its Apache terms travel in `nuget-notices/`.
Review new names, logos, screenshots and product comparisons separately before
publication.
