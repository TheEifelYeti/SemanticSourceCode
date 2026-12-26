"""Run against a published CLI. Uses real SQLite and a loopback Ollama protocol fixture."""
import json
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

dll = Path(sys.argv[1]).resolve()
batches = []
fail = False


class Provider(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def send(self, value):
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps(value).encode())

    def do_GET(self):
        self.send({"models": [{"name": "nomic-embed-text"}, {"name": "other-embed"}]})

    def do_POST(self):
        if self.headers.get("Transfer-Encoding") == "chunked":
            data = bytearray()
            while size := int(self.rfile.readline(), 16):
                data.extend(self.rfile.read(size))
                self.rfile.readline()
            self.rfile.readline()
            body = json.loads(data)
        else:
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        vector = [1., 0., 0., 0.]
        if self.path == "/api/embed":
            batches.append(body["input"])
            if fail:
                self.send_error(503)
                return
            self.send({"embeddings": [vector for _ in body["input"]]})
        elif self.path == "/api/embeddings":
            self.send({"embedding": vector})
        else:
            self.send_error(404)


def run(mode, *args, ok=True, stdin=""):
    result = subprocess.run(["dotnet", str(dll), "--mode", mode, *args],
                            cwd=root, input=stdin, text=True, capture_output=True, timeout=45)
    assert result.returncode == (0 if ok else 1), result.stdout + result.stderr
    return result.stdout + (result.stderr if mode != "mcp" else "")


def index(ok=True):
    return run("index", "--path", "src", ok=ok)


def members():
    return dict(db.execute("SELECT MemberName, Id FROM CodeChunks"))


def configure(model):
    config = {"Database": {"Path": "test.db"}, "Embedding": {"Provider": "ollama"},
              "Ollama": {"BaseUrl": f"http://127.0.0.1:{server.server_port}", "EmbeddingModel": model}}
    (root / "appsettings.json").write_text(json.dumps(config))


with tempfile.TemporaryDirectory() as tmp, HTTPServer(("127.0.0.1", 0), Provider) as server:
    threading.Thread(target=server.serve_forever, daemon=True).start()
    root = Path(tmp)
    configure("nomic-embed-text")
    src = root / "src"
    src.mkdir()
    file = src / "A.cs"
    file.write_text("namespace Demo; public class A { public int Alpha() => 1; public int Beta() => 2; }")
    index()
    db = sqlite3.connect(root / "test.db", isolation_level=None)
    original = members()
    assert set(original) == {"Alpha", "Beta"}, original
    if "--native" in sys.argv:
        assert db.execute("SELECT 1 FROM sqlite_master WHERE name='vec_embeddings'").fetchone()
    # Simulate the published v1 database before the first upgrade.
    db.execute("DROP TABLE RestSites")
    db.execute("DROP TABLE ReflectionSites")
    db.execute("DROP TABLE ArchitectureTypes")
    db.execute("DROP TABLE TypeEdges")
    db.execute("DROP TABLE SymbolReferences")
    db.execute("DROP TABLE EmbeddingCache")
    db.execute("DROP TABLE IndexModel")
    db.execute("ALTER TABLE CodeChunks DROP COLUMN ParentChunkId")
    db.execute("DELETE FROM __SchemaVersion WHERE Version>=2")
    batches.clear()
    index()
    assert sum(map(len, batches)) == 2 and members() == original
    batches.clear()
    index()
    assert not batches
    file.write_text("\n" + file.read_text())
    index()
    assert not batches and db.execute("SELECT min(StartLine) FROM CodeChunks").fetchone()[0] == 2
    db.execute("INSERT INTO CallEdges VALUES(NULL,?,?, 'call',1)", (original["Alpha"], original["Beta"]))
    file.write_text("namespace Demo; public class A { public int Alpha() => 3; public int Gamma() => 4; }")
    fail = True
    assert "503" in index(False)
    fail = False
    assert members() == original
    db.execute("""CREATE TRIGGER broken BEFORE INSERT ON KeywordIndex
                  BEGIN SELECT RAISE(ABORT,'forced rollback'); END""")
    assert "forced rollback" in index(False)
    assert db.execute("SELECT count(*) FROM EmbeddingCache").fetchone()[0] == 0
    assert members() == original
    assert db.execute("SELECT count(*) FROM CallEdges").fetchone()[0] == 1
    db.execute("DROP TRIGGER broken")
    index()
    assert set(members()) == {"Alpha", "Gamma"}
    assert "=> 3" in db.execute("SELECT Content FROM CodeChunks WHERE MemberName='Alpha'").fetchone()[0]
    assert not db.execute("SELECT 1 FROM CallEdges").fetchone()
    run("doctor")
    batches.clear()
    file = file.rename(src / "Moved.cs")
    index()
    assert not batches, "A rename should reuse active vectors"
    saved_source = file.read_text()
    saved_vectors = dict(db.execute("SELECT Id,Embedding FROM CodeChunks"))
    file.write_text("namespace Demo; class A { void Temporary() {} }")
    index()
    assert len(batches) == 1
    batches.clear()
    file.write_text(saved_source)
    index()
    assert not batches, "Returning to the previous revision must hit history"
    assert dict(db.execute("SELECT Id,Embedding FROM CodeChunks")) == saved_vectors
    # A bad historical vector must never enter the active index.
    db.execute("UPDATE EmbeddingCache SET Embedding=x'00'")
    assert "invalid" in run("doctor", ok=False)
    file.write_text("namespace Demo; class A { void Temporary() {} }")
    index()
    assert len(batches) == 1
    db.execute("DELETE FROM EmbeddingCache WHERE length(Embedding)=1")
    file.write_text(saved_source)
    index()
    run("doctor")
    assert all(p.endswith("Moved.cs") for p, in db.execute("SELECT FilePath FROM CodeChunks"))
    duplicate = src / "Copy.cs"
    duplicate.write_text(file.read_text())
    batches.clear()
    configure("other-embed")
    assert "Run --mode index" in run("search", "--query", "Alpha", ok=False)
    index()
    assert sum(map(len, batches)) == 2, batches
    assert db.execute("SELECT count(*) FROM CodeChunks").fetchone()[0] == 4
    duplicate.unlink()
    index()
    assert db.execute("SELECT count(*) FROM CodeChunks").fetchone()[0] == 2
    result = run("search", "--query", "Alpha", "--format", "json")
    assert "Alpha" in result and "vec0 search failed" not in result, result
    calls = [("initialize", {}), ("tools/call", {"name": "search_code", "arguments": {"query": "Alpha"}}),
             ("tools/call", {"name": "get_chunk_by_id", "arguments": {"id": members()["Alpha"]}})]
    lines = "".join(json.dumps(dict(jsonrpc="2.0", id=i, method=m, params=p)) + "\n"
                    for i, (m, p) in enumerate(calls, 1))
    replies = [json.loads(line) for line in run("mcp", stdin=lines).splitlines()]
    assert len(replies) == 3 and "result" in replies[0], replies
    for reply in replies[1:]:
        assert "Alpha" in reply["result"]["content"][0]["text"], reply
    db.execute("INSERT INTO KeywordIndex VALUES(NULL,'ghost','term',1,'now')")
    assert "Orphan keywords: 1" in run("doctor", ok=False)
    file.write_text("namespace Demo; public class A {}")
    index()
    assert not members()
    run("doctor")
    # Bind across files and rebind an unchanged caller when a better overload appears.
    target = src / "Target.cs"
    target.write_text("namespace Demo; static class Target { public static void Save(object v) {} }")
    file.write_text('namespace Demo; class A { void Entry() => Caller(); void Caller() {\n Target.Save("x"); } }')
    index()
    caller = members()["Caller"]

    def graph(key):
        return json.loads(run("graph", "--id", key))

    before = graph(caller)["callees"]
    assert len(before) == 1 and before[0]["callLine"] == 2, before
    assert graph(before[0]["id"])["callers"][0]["id"] == caller
    # Graph-only clients need SQLite but no reachable embedding service.
    saved = (root / "appsettings.json").read_text()
    offline = json.loads(saved)
    offline["Ollama"]["BaseUrl"] = "http://127.0.0.1:1"
    (root / "appsettings.json").write_text(json.dumps(offline))
    key = before[0]["id"]
    impact = json.loads(run("impact", "--id", key, "--depth", "2"))
    assert [r["depth"] for r in impact["results"]] == [1, 2], impact
    assert impact["results"][1]["path"] == [members()["Entry"], caller, key]
    assert "depth" in run("impact", "--id", key, "--depth", "11", ok=False)
    requests = [("initialize", {}), ("tools/list", {})]
    for name, args in [
        ("find_symbol", {"name": "Save", "className": "Target"}),
        ("find_callers", {"id": key}),
        ("find_callees", {"id": caller}),
        ("analyze_impact", {"id": key, "depth": 2}),
        ("analyze_impact", {"id": key, "depth": 0}),
        ("find_callers", {"id": "missing"}),
        ("find_callees", {"id": key, "limit": "10"}),
        ("analyze_impact", {"id": key, "limit": 1}),
        ("get_symbol_context", {"id": caller, "maxBytes": 2048}),
        ("get_symbol_context", {"id": "missing"}),
        ("get_symbol_context", {"id": caller, "maxBytes": 0}),
        ("get_symbol_context", {"id": caller, "limit": 0}),
        ("get_symbol_context", {"id": caller, "maxBytes": "2048"}),
    ]:
        requests.append(("tools/call", {"name": name, "arguments": args}))
    wire = "".join(json.dumps(dict(jsonrpc="2.0", id=i, method=m, params=p)) + "\n"
                   for i, (m, p) in enumerate(requests, 1))
    responses = [json.loads(line)["result"] for line in run("mcp", stdin=wire).splitlines()]
    assert len(responses[1]["tools"]) == 15

    def report(i):
        return json.loads(responses[i]["content"][0]["text"])

    assert report(2)["results"][0]["symbol"]["id"] == key
    assert report(3)["results"][0]["symbol"]["id"] == caller
    assert report(4)["results"][0]["symbol"]["id"] == key
    assert report(5) == impact
    assert all(r["isError"] for r in responses[6:9])
    context = report(10)
    assert context["root"]["id"] == caller
    assert context["callers"][0]["symbol"]["id"] == members()["Entry"]
    assert context["callees"][0]["symbol"]["id"] == key
    assert context["callees"][0]["callLine"] == 2
    assert not context["callersTruncated"] and not context["calleesTruncated"]
    assert not responses[10].get("isError")
    assert len(responses[10]["content"][0]["text"].encode()) <= 2048
    assert all(r["isError"] for r in responses[11:15])
    assert report(9)["truncated"] and len(report(9)["results"]) == 1
    (root / "appsettings.json").write_text(saved)
    target.write_text("namespace Demo; static class Target { public static void Save(object v) {} "
                      "public static void Save(string v) {} }")
    db.execute("""CREATE TRIGGER broken_edge BEFORE INSERT ON CallEdges
                  BEGIN SELECT RAISE(ABORT,'edge rollback'); END""")
    assert "edge rollback" in index(False)
    assert graph(caller)["callees"] == before
    db.execute("DROP TRIGGER broken_edge")
    index()
    index()
    after = graph(caller)["callees"]
    assert len(after) == 1 and "string v" in after[0]["signature"], after
    assert not graph(before[0]["id"])["callers"]
    assert "Unknown chunk ID" in run("graph", "--id", "missing", ok=False)
    target.unlink()
    index()
    assert not graph(caller)["callees"]
    # A search can return a continuation rather than the declaration.
    body = "\n".join(f"        int value{i} = {i};" for i in range(160))
    file.write_text("namespace Demo; class A { void Entry() => Long(); void Target() {}\n"
                    "    void Long()\n    {\n" + body + "\n        Target();\n    }\n}")
    index()
    parts = db.execute("SELECT Id, ParentChunkId FROM CodeChunks WHERE MemberName='Long' ORDER BY StartLine").fetchall()
    primary = parts[0][0]
    assert len(parts) >= 3 and parts[0][1] is None
    assert all(parent == primary for _, parent in parts[1:])
    expected = graph(primary)
    assert expected["callers"][0]["id"] == members()["Entry"]
    assert expected["callees"][0]["id"] == members()["Target"]

    def verify_parts():
        requests = [("initialize", {})]
        for chunk, _ in parts:
            assert graph(chunk) == expected
            for tool in ("find_callers", "find_callees", "analyze_impact", "get_chunk_by_id", "get_symbol_context"):
                requests.append(("tools/call", {"name": tool, "arguments": {"id": chunk}}))
        wire = "".join(json.dumps(dict(jsonrpc="2.0", id=i, method=m, params=p)) + "\n"
                       for i, (m, p) in enumerate(requests, 1))
        replies = [json.loads(line)["result"] for line in run("mcp", stdin=wire).splitlines()][1:]
        for i, (chunk, _) in enumerate(parts):
            up, down, impact, code, context = [json.loads(r["content"][0]["text"]) for r in replies[5*i:5*i+5]]
            assert up["results"][0]["symbol"]["id"] == members()["Entry"]
            assert down["results"][0]["symbol"]["id"] == members()["Target"]
            assert impact["results"][0]["path"] == [members()["Entry"], primary]
            assert context["root"] == impact["root"]
            assert context["callers"][0]["symbol"] == up["results"][0]["symbol"]
            assert context["callees"][0]["symbol"] == down["results"][0]["symbol"]
            assert code["id"] == chunk
            assert json.loads(run("impact", "--id", chunk)) == impact

    # Read a v2 index before migration. Only graph tools should open it here.
    db.execute("ALTER TABLE CodeChunks DROP COLUMN ParentChunkId")
    db.execute("DROP TABLE RestSites")
    db.execute("DROP TABLE ReflectionSites")
    db.execute("DROP TABLE ArchitectureTypes")
    db.execute("DROP TABLE TypeEdges")
    db.execute("DROP TABLE SymbolReferences")
    db.execute("DROP TABLE EmbeddingCache")
    db.execute("DELETE FROM __SchemaVersion WHERE Version>=3")
    assert graph(parts[-1][0]) == expected
    assert db.execute("SELECT max(Version) FROM __SchemaVersion").fetchone()[0] == 2
    batches.clear()
    index()
    assert not batches
    assert db.execute("SELECT Id, ParentChunkId FROM CodeChunks WHERE MemberName='Long' ORDER BY StartLine").fetchall() == parts
    verify_parts()
    run("doctor")
    # Exercise the actual watcher, including rename and deletion of the last file.
    watcher = subprocess.Popen(["dotnet", str(dll), "--mode", "watch", "--path", "src"],
                               cwd=root, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    def wait_for(predicate):
        deadline = time.monotonic() + 20
        while not predicate():
            assert watcher.poll() is None and time.monotonic() < deadline, members()
            time.sleep(.1)

    try:
        # Either the initial scan or a subsequent notification must see the write.
        file.write_text("namespace Demo; class A { public int Added() => 5; }")
        wait_for(lambda: "Added" in members())
        old = members()["Added"]
        file = file.rename(src / "Renamed.cs")
        wait_for(lambda: members().get("Added") not in (None, old))
        file.unlink()
        wait_for(lambda: not members())
        run("doctor")
    finally:
        watcher.terminate()
        watcher.wait(timeout=10)
    config = json.loads((root / "appsettings.json").read_text())
    for capacity in (1, 0):
        config["Embedding"]["CacheMaxEntries"] = capacity
        (root / "appsettings.json").write_text(json.dumps(config))
        index()
        assert db.execute("SELECT count(*) FROM EmbeddingCache").fetchone()[0] == capacity
    # E2E: one-call symbol context against a real wide, recursive graph.
    wide = src / "Wide.cs"
    wide.write_text("namespace Demo; class Wide {\n"
                    + "\n".join(f"    void Caller{i}() {{ Hub(); }}" for i in range(12)) + "\n"
                    + "    void Hub() { Hub(); }\n}\n")
    index()
    hub = members()["Hub"]
    # 12 callers plus direct recursion.
    assert db.execute("SELECT count(DISTINCT SourceChunkId) FROM CallEdges "
                      "WHERE TargetChunkId=? AND CallType='roslyn-call'", (hub,)).fetchone()[0] == 13
    scenarios = [{"limit": 2, "maxBytes": 65536}, {"limit": 2, "maxBytes": 65536},
                 {"limit": 200, "maxBytes": 2048}]
    requests = [("initialize", {})] + [("tools/call", {"name": "get_symbol_context",
                                                      "arguments": {"id": hub, **args}})
                                       for args in scenarios]
    wire = "".join(json.dumps(dict(jsonrpc="2.0", id=i, method=m, params=p)) + "\n"
                   for i, (m, p) in enumerate(requests, 1))
    lines = run("mcp", stdin=wire).splitlines()[1:]
    texts = [json.loads(line)["result"]["content"][0]["text"] for line in lines]
    assert len(texts) == 3
    assert texts[0] == texts[1], "the same request must return the same text"
    capped = json.loads(texts[0])
    assert capped["root"]["id"] == hub
    # The limit is applied per direction: two of the twelve callers, yet the one callee survives.
    assert len(capped["callers"]) == 2 and capped["callersTruncated"]
    assert len(capped["callees"]) == 1 and not capped["calleesTruncated"]
    assert capped["callees"][0]["symbol"]["id"] == hub, "direct recursion missing"
    assert len({c["symbol"]["id"] for c in capped["callers"]}) == 2
    assert all(c["symbol"]["id"] != hub for c in capped["callers"])
    # A tight byte budget truncates below the limit and still keeps the declaration.
    assert len(texts[2].encode()) <= 2048
    budgeted = json.loads(texts[2])
    assert budgeted["root"]["id"] == hub
    assert 1 <= len(budgeted["callers"]) < 12 and budgeted["callersTruncated"]
    # Alternation starts with callers, so that direction is never the smaller one.
    assert len(budgeted["callers"]) >= len(budgeted["callees"])
    # Changing only a base list must refresh edges even if method bodies are unchanged.
    saved = (root / "appsettings.json").read_text()
    contract = src / "Contract.cs"
    contract.write_text("namespace Demo; interface IStore { void Save(int n); }\n"
                        "interface IStore<T> { void Save(T value); }")
    file.write_text("namespace Demo; class Store : IStore {\n public void Save(int n) {}\n}")
    index()
    ids = dict(db.execute("SELECT ClassName, Id FROM CodeChunks WHERE MemberName='Save'"))
    # Generic types keep their arity in the name, so same-named types never share an ID.
    assert set(ids) == {"IStore", "IStore`1", "Store"}, ids
    assert len(set(ids.values())) == 3, ids
    def raw(tool, key=None, **options):
        if key is not None:
            options["id"] = key
        request = [("initialize", {}), ("tools/call", {"name": tool, "arguments": options})]
        payload = "".join(json.dumps(dict(jsonrpc="2.0", id=i, method=m, params=p)) + "\n"
                          for i, (m, p) in enumerate(request, 1))
        return json.loads(run("mcp", stdin=payload).splitlines()[-1])["result"]

    def mapping(tool, key=None, **options):
        reply = raw(tool, key, **options)
        assert not reply.get("isError"), (tool, key, reply["content"][0]["text"])
        return json.loads(reply["content"][0]["text"])
    (root / "appsettings.json").write_text(json.dumps(offline))
    assert mapping("find_implementations", ids["IStore"])["results"][0]["symbol"]["id"] == ids["Store"]
    assert mapping("find_contracts", ids["Store"])["results"][0]["symbol"]["id"] == ids["IStore"]
    # The generic interface is a separate declaration, so it has no implementation here.
    assert not mapping("find_implementations", ids["IStore`1"])["results"]
    assert not mapping("get_symbol_context", ids["IStore`1"])["implementations"]
    info = mapping("get_symbol_context", ids["IStore"])
    assert info["implementations"][0]["symbol"]["id"] == ids["Store"] and not info["callers"]
    reverse = mapping("get_symbol_context", ids["Store"])
    assert reverse["contracts"][0]["symbol"]["id"] == ids["IStore"] and not reverse["callees"]
    assert not mapping("analyze_impact", ids["IStore"])["results"]
    (root / "appsettings.json").write_text(saved)
    file.write_text("namespace Demo; class Store {\n public void Save(int n) {}\n}")
    batches.clear()
    index()
    assert not batches, batches
    assert not mapping("find_implementations", ids["IStore"])["results"]
    contract.unlink()
    file.unlink()
    index()
    file.write_text("namespace Demo; class Box { public int Price { get; set; } public int Total; public void Apply() { Total = Price + Price; } }")
    contract.write_text("namespace Demo; class Use { void Run(Box b) => b.Apply(); }")
    index()
    ids = members()
    (root / "appsettings.json").write_text(json.dumps(offline))
    deps = mapping("find_dependencies", "T:Demo.Use")
    assert deps["results"] == [{"id": "T:Demo.Box", "reasons": ["member", "type"]}], deps
    users = mapping("find_dependents", "T:Demo.Box", scope=deps["scope"])
    assert users["results"] == [{"id": "T:Demo.Use", "reasons": ["member", "type"]}], users
    # A scope is normalised: a trailing separator still resolves to the same root.
    assert mapping("find_dependents", "T:Demo.Box", scope=deps["scope"] + "/")["results"] == users["results"]
    wrong = raw("find_dependents", "T:Demo.Box", scope="/nope")
    assert wrong["isError"] and "scope" in wrong["content"][0]["text"], wrong
    relative = raw("find_dependents", "T:Demo.Box", scope="src")
    assert relative["isError"] and "absolute" in relative["content"][0]["text"], relative
    assert not mapping("find_dependencies", "T:Demo.Box")["results"]
    prices = mapping("find_references", ids["Price"])
    assert prices["target"] == "P:Demo.Box.Price" and not prices["truncated"], prices
    assert [r["column"] for r in prices["results"]] == [file.read_text().index("Price +") + 1, file.read_text().rindex("Price") + 1]
    assert mapping("find_references", ids["Price"], limit=1)["truncated"]
    for key, kind in [(ids["Total"], "field"), (ids["Apply"], "method"), ("T:Demo.Box", "type")]:
        hits = mapping("find_references", key)["results"]
        assert len(hits) == 1 and hits[0]["kind"] == kind, hits
    (root / "appsettings.json").write_text(saved)
    contract.unlink()
    index()
    assert not mapping("find_references", ids["Apply"])["results"]
    assert not mapping("find_dependents", "T:Demo.Box")["results"]
    # Both parts of a partial method are reachable by their own chunk ID.
    partial_file = src / "Partial.cs"
    partial_file.write_text("namespace Demo; partial class Helper { partial void Touch(); "
                            "partial void Touch() { } void Run() => Touch(); }")
    index()
    touch = db.execute("SELECT Id FROM CodeChunks WHERE MemberName='Touch' ORDER BY StartLine").fetchall()
    assert len(touch) == 2, touch
    for (touch_id,) in touch:
        hit = mapping("find_references", touch_id)
        assert hit["target"] == "M:Demo.Helper.Touch" and hit["results"], (touch_id, hit)
    # Reference collection is optional; switching it off must not wipe the stored rows.
    switch = json.loads((root / "appsettings.json").read_text())
    switch["Index"] = {"References": False}
    (root / "appsettings.json").write_text(json.dumps(switch))
    stored = db.execute("SELECT count(*) FROM SymbolReferences").fetchone()[0]
    frozen = mapping("get_architecture")["totals"]["types"]
    extra = src / "Extra.cs"
    extra.write_text("namespace Demo; class Extra { void Go() => new Helper(); }")
    index()
    assert db.execute("SELECT count(*) FROM SymbolReferences").fetchone()[0] == stored
    # Architecture rows freeze with the same switch.
    assert mapping("get_architecture")["totals"]["types"] == frozen
    extra.unlink()
    (root / "appsettings.json").write_text(saved)
    partial_file.unlink()
    file.unlink()
    index()
    assert {row[0] for row in db.execute("SELECT DISTINCT File FROM SymbolReferences")} == {str(wide.resolve())}
    assert len(mapping("find_references", hub)["results"]) == 13
    extra.write_text("namespace Demo; interface IStore {} class Order {} "
                     "class Worker : IStore { public Worker(Order order) {} }\n"
                     "class TagAttribute : System.Attribute { } [Tag] class Tagged { }")
    index()
    worker = mapping("find_dependencies", "T:Demo.Worker", limit=1)
    assert worker["truncated"] and worker["results"] == [{"id":"T:Demo.IStore", "reasons":["baseList"]}], worker
    assert mapping("find_dependents", "T:Demo.Order")["results"][0]["reasons"] == ["constructorParameter"]
    # An attribute with an implicit constructor is still a type dependency.
    assert mapping("find_dependents", "T:Demo.TagAttribute")["results"] == \
        [{"id": "T:Demo.Tagged", "reasons": ["type"]}]
    # Upgrade a v6 snapshot and populate metadata even for unchanged files.
    db.execute("DROP TABLE RestSites")
    db.execute("DROP TABLE ReflectionSites")
    db.execute("DROP TABLE ArchitectureTypes")
    for column in ("Line", "Col", "SiteKind"):
        db.execute(f"ALTER TABLE TypeEdges DROP COLUMN {column}")
    db.execute("DELETE FROM __SchemaVersion WHERE Version>=7")
    file.write_text("namespace App.Core; partial class Service { public void Run(Demo.Order x) {} }")
    contract.write_text("namespace App.Core { partial class Service { class Inner {} void Use(Demo.Order x) {} } "
                        "interface IApi { void Call(); } } namespace App2 { class Other {} }")
    index()
    (root / "appsettings.json").write_text(json.dumps(offline))
    overview = mapping("get_architecture", namespace="App", limit=1)
    assert overview["totals"] == dict(types=3, classes=2, interfaces=1, structs=0, enums=0,
                                      delegates=0, methods=3), overview
    assert overview["namespaces"][0]["name"] == "App.Core"
    assert overview["dependencies"] == [dict(source="App.Core", target="Demo", pairs=1)]
    assert overview["topTypes"] == [dict(id="T:App.Core.Service", incoming=0, outgoing=1)]
    assert overview["truncated"] == dict(namespaces=False, dependencies=False, topTypes=True, reflection=False)
    assert mapping("get_architecture", scope=overview["scope"] + "/")["totals"]["types"] == 10
    # No arguments picks the only root; "" selects the global namespace only.
    assert mapping("get_architecture")["scope"] == overview["scope"]
    assert mapping("get_architecture", namespace="")["totals"]["types"] == 0
    assert raw("get_architecture", limit=0)["isError"]
    assert raw("get_architecture", scope="relative")["isError"]
    assert raw("get_architecture", unknown=True)["isError"]
    (root / "appsettings.json").write_text(saved)
    file.unlink()
    contract.unlink()
    index()
    assert mapping("get_architecture", namespace="App")["totals"]["types"] == 0
    file.write_text('namespace App; class Loader { void Load(string name) { '
                    'System.Type.GetType("Demo.Order"); System.Type.GetType(name); } }')
    index()
    (root / "appsettings.json").write_text(json.dumps(offline))
    graph = mapping("get_dependency_graph")
    lookups = [e for e in graph["edges"] if e["source"] == "T:App.Loader"]
    assert {e["confidence"] for e in lookups} == {"candidate", "unresolved"}, lookups
    assert all(e["line"] == 1 and e["column"] > 0 for e in lookups)
    args = dict(source="T:App.Loader", target="T:Demo.Order")
    assert not mapping("get_dependency_path", **args)["found"]
    assert mapping("get_dependency_path", **args, includeCandidates=True)["hops"] == 1
    assert raw("get_dependency_path", **args, includeCandidates="false")["isError"]
    assert raw("get_dependency_graph", offset=-1)["isError"]
    report = mapping("get_architecture", namespace="App")
    assert not report["dependencies"] and report["topTypes"][0]["outgoing"] == 0, report
    evidence = report["reflection"]
    assert evidence["candidates"] == evidence["unresolved"] == 1, evidence
    assert [r["target"] for r in evidence["sites"]] == ["T:Demo.Order", None]
    assert mapping("get_architecture", namespace="Demo")["reflection"]["unresolved"] == 0
    assert mapping("get_architecture", limit=1)["truncated"]["reflection"]
    (root / "appsettings.json").write_text(saved)
    file.unlink()
    index()
    assert not mapping("get_architecture")["reflection"]["sites"]
    assert not any(e["kind"] == "reflection" for e in mapping("get_dependency_graph")["edges"])
    file.write_text("namespace PathTest; class A { void Run(B b) => b.Go(); } "
                    "class B { public void Go() => C.End(); } class C { public static void End() {} }")
    index()
    (root / "appsettings.json").write_text(json.dumps(offline))
    args = dict(source="T:PathTest.A", target="T:PathTest.C")
    path = mapping("get_dependency_path", **args)
    assert path["found"] and path["hops"] == 2 and not path["truncated"], path
    assert all(e["confidence"] == "resolved" and e["column"] > 0 for e in path["edges"])
    assert path["edges"][-1]["siteKind"] == "call", path
    assert mapping("get_dependency_path", **args, limit=1)["truncated"]
    assert not mapping("get_dependency_path", source=args["target"], target=args["source"])["found"]
    assert raw("get_dependency_path", source="T:Missing", target=args["source"])["isError"]
    graph = mapping("get_dependency_graph")
    ids, edges, offset = set(), [], 0
    while offset is not None:
        page = mapping("get_dependency_graph", offset=offset, limit=3, scope=graph["scope"] + "/")
        ids.update(n["id"] for n in page["nodes"])
        edges.extend(page["edges"])
        offset = page["nextOffset"]
    assert ids == {n["id"] for n in graph["nodes"]} and edges == graph["edges"]
    # REST links are local route candidates. Never expose config values in graph output.
    (root / "appsettings.json").write_text(saved)
    db.execute("DROP TABLE RestSites")
    db.execute("DELETE FROM __SchemaVersion WHERE Version=9")
    file.write_text('namespace Web; class Client { void Run(System.Net.Http.HttpClient c) { '
                    'c.GetAsync(_config["Orders"]); c.GetAsync("api/orders/bounded/7"); } }')
    # A controller may call its own route; that self edge stays out of the graph.
    contract.write_text('namespace Web; [Route("api/[controller]")] class OrdersController { '
                        '[HttpGet("{id:int}")] public void Get(int id) {} '
                        '[HttpGet("bounded/{id:int:min(1)}")] public void Bounded(int id) {} '
                        '[HttpPost("poke")] public void Poke(System.Net.Http.HttpClient c) { '
                        'c.PostAsync("/api/orders/poke", null); } }')
    settings = src / "appsettings.json"
    settings.write_text(json.dumps({"Orders":"https://example.invalid/api/orders/9?key=hidden-value"}))
    index()
    (root / "appsettings.json").write_text(json.dumps(offline))
    graph = mapping("get_dependency_graph", limit=200)
    rest = [e for e in graph["edges"] if e["kind"] == "rest"]
    assert sorted(e["actionId"] or "" for e in rest) == [
        "M:Web.OrdersController.Bounded(System.Int32)", "M:Web.OrdersController.Get(System.Int32)"], rest
    assert all(e["confidence"] == "candidate" and e["siteKind"] == "GET" for e in rest)
    assert all(e["source"] != e["target"] for e in rest), rest
    assert "hidden-value" not in json.dumps(graph) and "example.invalid" not in json.dumps(graph)
    args = dict(source="T:Web.Client", target="T:Web.OrdersController")
    assert not mapping("get_dependency_path", **args)["found"]
    assert mapping("get_dependency_path", **args, includeCandidates=True)["hops"] == 1
    (root / "appsettings.json").write_text(saved)
    settings.write_text("{}")
    batches.clear()
    index()
    assert not batches
    rest = [e for e in mapping("get_dependency_graph", limit=200)["edges"] if e["kind"] == "rest"]
    unresolved = [e for e in rest if e["target"] is None]
    assert len(rest) == 2 and len(unresolved) == 1 and unresolved[0]["confidence"] == "unresolved", rest
    assert [e["actionId"] for e in rest if e["target"]] == ["M:Web.OrdersController.Bounded(System.Int32)"], rest
    file.unlink()
    index()
    assert not db.execute("SELECT 1 FROM RestSites WHERE File=?", (str(file),)).fetchone()
    # The controller's own call is stored but stays out of the graph as a self edge.
    assert not [e for e in mapping("get_dependency_graph", limit=200)["edges"] if e["kind"] == "rest"]
    # A partial controller keeps one row per call, in the file that contains it.
    part1, part2 = src / "Part1.cs", src / "Part2.cs"
    part1.write_text('namespace Web; [Route("api/[controller]")] partial class ShopController { '
                     '[HttpPost("one")] public void One(System.Net.Http.HttpClient c) { '
                     'c.PostAsync("/api/shop/one", null); } }')
    part2.write_text('namespace Web; partial class ShopController { '
                     '[HttpPost("two")] public void Two(System.Net.Http.HttpClient c) { '
                     'c.PostAsync("/api/shop/two", null); } }')
    index()
    rows = [(Path(f).name, verb, target) for f, verb, target in
            db.execute("SELECT File,Verb,Target FROM RestSites WHERE Source='T:Web.ShopController' ORDER BY File")]
    assert rows == [("Part1.cs", "POST", "T:Web.ShopController"), ("Part2.cs", "POST", "T:Web.ShopController")], rows
    part1.unlink()
    part2.unlink()
    index()
    assert not db.execute("SELECT 1 FROM RestSites WHERE Source='T:Web.ShopController'").fetchone()
    fixture = Path(__file__).resolve().parents[1] / "SemanticSourceCode.Tests/Fixtures/LegacyWebApi"
    for path in fixture.glob("*.cs"):
        (src / path.name).write_bytes(path.read_bytes())
    index()
    (root / "appsettings.json").write_text(json.dumps(offline))
    def legacy_edges():
        return [e for e in mapping("get_dependency_graph", limit=200)["edges"]
                if e["source"] == "T:Legacy.Program" and e["kind"] == "rest"]
    calls = legacy_edges()
    assert len(calls) == 2 and all(e["confidence"] == "candidate" for e in calls), calls
    assert {e["siteKind"]: e["actionId"] for e in calls} == {
        "GET": "M:Legacy.CustomerController.Get(System.Int32)",
        "DELETE": "M:Legacy.CustomerController.Delete(System.Int32)"}
    args = dict(source="T:Legacy.Program", target="T:Legacy.CustomerController")
    assert not mapping("get_dependency_path", **args)["found"]
    assert mapping("get_dependency_path", **args, includeCandidates=True)["hops"] == 1
    (root / "appsettings.json").write_text(saved)
    (src / "WebApiConfig.cs").unlink()
    index()
    calls = legacy_edges()
    assert len(calls) == 2 and all(e["confidence"] == "unresolved" for e in calls), calls
    db.close()
    if "--benchmark" in sys.argv:
        # Fixed vectors verify the protocol and report shape only.
        output = subprocess.check_output(
            [sys.executable, "-B", str(Path(__file__).with_name("benchmark_search.py")),
             str(dll), "--url", f"http://127.0.0.1:{server.server_port}", "--rounds", "1", "--diagnostics"],
            text=True, timeout=300)
        report = json.loads(output)
        assert len(report["samples"]) == 48
        assert all(s["rank"] == s["stages"]["final"]["rank"] for s in report["samples"])
        for mode in ("weighted", "rrf"):
            assert report["summary"][mode + "/all"]["samples"] == 24
        sweep = subprocess.check_output(
            [sys.executable, "-B", str(Path(__file__).with_name("benchmark_agreement.py")),
             str(dll), "--url", f"http://127.0.0.1:{server.server_port}"], text=True, timeout=300)
        runs = json.loads(sweep)["runs"]
        assert len(runs) == 10 and all(len(run["samples"]) == 120 for run in runs)
        print("Benchmark smoke test passed")
    server.shutdown()
    print("Index lifecycle, rollback, CLI and MCP passed")
