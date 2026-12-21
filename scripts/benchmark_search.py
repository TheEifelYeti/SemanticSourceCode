"""Measure two ranking modes against the same temporary Services index using MCP."""
import argparse
import json
import math
import platform
import sqlite3
import statistics
import subprocess
import tempfile
import time
from contextlib import ExitStack, contextmanager
from pathlib import Path
from queue import Empty, Queue
from threading import Thread
from urllib.parse import urlparse

ROOT = Path(__file__).resolve().parents[1]
# Each query has one expected class/member pair. Freeze labels before running.
CASES = [
    ("SqliteVssDatabase", "ReconcileAsync", "update the index after a source file changes"),
    ("SqliteVssDatabase", "CheckModelAsync", "reject a query when the embedding model has changed"),
    ("SqliteVssDatabase", "GetCallersAsync", "which functions invoke this method"),
    ("SqliteVssDatabase", "CosineSimilarity", "compare the angle between two float vectors"),
    ("SqliteVssDatabase", "Doctor", "check the database for missing vectors and orphaned edges"),
    ("CodeAnalyzer", "ComputeSemanticId", "create stable identifiers for overloaded methods"),
    ("CodeAnalyzer", "ComputeContentHash", "detect changes by hashing the text of a code chunk"),
    ("CodeAnalyzer", "AnalyzeDirectoryAsync", "scan all C sharp files recursively"),
    ("MethodChunker", "SplitMethodBodyByStatements", "break long methods at statement boundaries"),
    ("EmbeddingCache", "Restore", "reuse saved embeddings before contacting the provider"),
    ("SemanticCallGraph", "Resolve", "resolve method calls using Roslyn symbols"),
    ("OllamaEmbeddingService", "SendBatchEmbeddingRequestAsync", "send multiple texts to Ollama in one request"),
]


def metrics(ranks, times):
    if not ranks or len(times) != len(ranks):
        raise ValueError("Missing or incomplete samples")
    return dict(samples=len(ranks),
                hit1=statistics.mean(r == 1 for r in ranks),
                hit5=statistics.mean(r is not None and r <= 5 for r in ranks),
                mrr5=statistics.mean(1 / r if r and r <= 5 else 0 for r in ranks),
                p50_ms=statistics.median(times),
                p95_ms=sorted(times)[math.ceil(.95 * len(times)) - 1])


class Client:
    def __init__(self, stack, command, folder):
        self.proc = stack.enter_context(subprocess.Popen(
            command + ["mcp"], cwd=folder, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            text=True, encoding="utf-8"))
        stack.callback(self.proc.kill)
        self.lines = Queue()
        self.seq = 0
        Thread(target=self.read, daemon=True).start()
        self.rpc("initialize", {"protocolVersion": "2024-11-05", "capabilities": {},
                                "clientInfo": {"name": "benchmark", "version": "1"}})
        self.send({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def read(self):
        for line in self.proc.stdout:
            self.lines.put(line)
        self.lines.put(None)

    def send(self, msg):
        self.proc.stdin.write(json.dumps(msg) + "\n")
        self.proc.stdin.flush()

    def rpc(self, method, params):
        self.seq += 1
        self.send(dict(jsonrpc="2.0", id=self.seq, method=method, params=params))
        try:
            line = self.lines.get(timeout=120)
        except Empty as exc:
            raise TimeoutError(method) from exc
        if not line:
            raise RuntimeError("MCP server stopped")
        response = json.loads(line)
        if response.get("id") != self.seq or "error" in response or response["result"].get("isError"):
            raise RuntimeError(response)
        return response["result"]

    def response(self, query):
        reply = self.rpc("tools/call", {"name": "search_code", "arguments": {"query": query, "limit": 5}})
        return json.loads(reply["content"][0]["text"])

    def search(self, query):
        return self.response(query)["results"]


def diagnose(response, targets):
    trace = response.get("diagnostics")
    if not trace or "fusion" not in trace:
        raise RuntimeError("Hybrid diagnostics unavailable. Check the CLI version and keyword index.")
    if [h["Id"] for h in trace["final"]] != [h["id"] for h in response["results"]]:
        raise ValueError("Trace does not match the returned results")
    stages = {}
    for key in ("vector", "keyword", "fusion", "reranked", "topK", "threshold", "grouped", "final"):
        hits = trace[key]
        match = next(((i, h) for i, h in enumerate(hits, 1) if h["Id"] in targets), None)
        stages[key] = dict(count=len(hits), rank=match[0] if match else None,
                           score=match[1]["Score"] if match else None)
    loss = next((reason for key, reason in (
        ("fusion", "retrieval"), ("reranked", "filter"), ("topK", "topK"),
        ("threshold", "threshold"), ("grouped", "grouping"), ("final", "displayLimit"))
        if stages[key]["rank"] is None), None)
    return dict(stages=stages, lostAt=loss, effectiveThreshold=response["effectiveThreshold"])


@contextmanager
def prepare_index(dll, url, model, diagnostics):
    if urlparse(url).hostname not in ("localhost", "127.0.0.1", "::1"):
        raise ValueError("Use a loopback Ollama URL")
    command = ["dotnet", str(dll.resolve()), "--mode"]
    config = json.loads((ROOT / "appsettings.json").read_text())
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        database = root / "benchmark.db"
        settings = {"Database": {"Path": str(database)}, "Search": config["Search"],
                    "Embedding": {"Provider": "ollama", "BatchSize": 8},
                    "Ollama": {"BaseUrl": url, "EmbeddingModel": model}}
        settings["Search"]["Diagnostics"] = diagnostics
        (root / "appsettings.json").write_text(json.dumps(settings))
        report = {"platform": platform.platform(), "search": config["Search"]}
        for stage in ("initial", "unchanged"):
            start = time.perf_counter()
            result = subprocess.run(command + ["index", "--path", str(ROOT / "Services")], cwd=root,
                                    text=True, capture_output=True, timeout=3600)
            if result.returncode:
                raise RuntimeError(result.stdout + result.stderr)
            report[stage + "_seconds"] = time.perf_counter() - start
        db = sqlite3.connect(database)
        try:
            report["model"] = db.execute("SELECT Name FROM IndexModel").fetchone()[0]
            if not report["model"].startswith("OllamaEmbeddingService/"):
                raise RuntimeError("Unexpected fallback provider")
            report["chunks"] = db.execute("SELECT count(*) FROM CodeChunks").fetchone()[0]
            report["vec_table"] = bool(db.execute("SELECT 1 FROM sqlite_master WHERE name='vec_embeddings'").fetchone())
            labels = {}
            for chunk, cls, member in db.execute("SELECT Id,ClassName,MemberName FROM CodeChunks"):
                labels.setdefault((cls, member), set()).add(chunk)
            for cls, name, _ in CASES:
                if (cls, name) not in labels:
                    raise ValueError(f"Missing target {cls}.{name}")
        finally:
            db.close()
        yield command, root, settings, labels, report


def measure(dll, url, model, rounds, diagnostics=False):
    with prepare_index(dll, url, model, diagnostics) as data, ExitStack() as stack:
        command, root, settings, labels, report = data
        report["rounds"] = rounds
        config = settings
        clients = {}
        for mode in ("weighted", "rrf"):
            folder = root / mode
            folder.mkdir()
            settings["Search"]["Hybrid"]["UseRrf"] = mode == "rrf"
            (folder / "appsettings.json").write_text(json.dumps(settings))
            clients[mode] = Client(stack, command, folder)
            clients[mode].search("warm up")
        report["search"] = {k: v for k, v in report["search"].items() if k != "Hybrid"}
        report["weights"] = {k: v for k, v in config["Search"]["Hybrid"].items() if k != "UseRrf"}
        samples = []
        for iteration in range(rounds):
            for i, (cls, name, description) in enumerate(CASES):
                for kind, query in (("identifier", name), ("description", description)):
                    for mode in (list(clients) if (iteration + i) % 2 == 0 else list(reversed(clients))):
                        start = time.perf_counter()
                        response = clients[mode].response(query)
                        hits = response["results"]
                        elapsed = (time.perf_counter() - start) * 1000
                        rank = next((j for j, hit in enumerate(hits, 1)
                                     if (hit["className"], hit["memberName"]) == (cls, name)), None)
                        samples.append(dict(mode=mode, round=iteration + 1, kind=kind, query=query,
                                            expected=cls + "." + name, rank=rank, ms=elapsed))
                        if diagnostics:
                            samples[-1].update(diagnose(response, labels[cls, name]))
        report["summary"] = {}
        for mode in clients:
            for kind in ("identifier", "description", "all"):
                subset = [s for s in samples if s["mode"] == mode and kind in ("all", s["kind"])]
                report["summary"][mode + "/" + kind] = metrics(
                    [s["rank"] for s in subset], [s["ms"] for s in subset])
        report["samples"] = samples
        return report


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path)
    parser.add_argument("--url", default="http://127.0.0.1:11434")
    parser.add_argument("--model", default="nomic-embed-text")
    parser.add_argument("--rounds", default=3, type=int)
    parser.add_argument("--diagnostics", action="store_true", help="Report per-stage target ranks and scores")
    args = parser.parse_args()
    if args.rounds < 1:
        parser.error("--rounds must be positive")
    print(json.dumps(measure(args.dll, args.url, args.model, args.rounds, args.diagnostics), indent=2))
