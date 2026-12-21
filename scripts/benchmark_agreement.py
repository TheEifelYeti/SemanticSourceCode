"""Compare agreement factors on one temporary Services index."""
import argparse
import json
import statistics
from contextlib import ExitStack
from pathlib import Path

from agreement_cases import queries
from benchmark_search import Client, prepare_index

FACTORS = (0, .05, .10, .15, .20)


def summarize(rows):
    if not rows:
        raise ValueError("No samples")
    if rows[0]["expected"] is None:
        return dict(total=len(rows), nonempty=sum(r["count"] > 0 for r in rows),
                    returned=sum(r["count"] for r in rows))
    ranks = [r["rank"] for r in rows]
    return dict(total=len(rows), top1=ranks.count(1), top5=sum(r is not None for r in ranks),
                mrr5=statistics.mean(1/r if r else 0 for r in ranks))


def evaluate(command, root, settings, labels):
    cases = list(queries())
    for _, _, target in cases:
        if target and target not in labels:
            raise ValueError(f"Missing target {target}")
    runs = []
    for mode in ("weighted", "rrf"):
        for factor in FACTORS:
            folder = root / f"{mode}-{factor}"
            folder.mkdir()
            settings["Search"]["Hybrid"].update(UseRrf=mode == "rrf", AgreementFactor=factor)
            (folder / "appsettings.json").write_text(json.dumps(settings))
            samples = []
            with ExitStack() as stack:
                client = Client(stack, command, folder)
                for kind, query, target in cases:
                    hits = client.search(query)
                    rank = next((i for i, hit in enumerate(hits, 1)
                                 if (hit["className"], hit["memberName"]) == target), None)
                    samples.append(dict(kind=kind, query=query, expected=".".join(target) if target else None,
                                        rank=rank, count=len(hits)))
            summary = {k: summarize([s for s in samples if s["kind"] == k])
                       for k in sorted({s["kind"] for s in samples})}
            runs.append(dict(mode=mode, factor=factor, summary=summary, samples=samples))
    return runs


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path)
    parser.add_argument("--url", default="http://127.0.0.1:11434")
    parser.add_argument("--model", default="nomic-embed-text")
    args = parser.parse_args()
    with prepare_index(args.dll, args.url, args.model, False) as data:
        command, root, settings, labels, report = data
        report["search"] = json.loads(json.dumps(settings["Search"]))
        report["runs"] = evaluate(command, root, settings, labels)
        print(json.dumps(report, ensure_ascii=False, indent=2))
