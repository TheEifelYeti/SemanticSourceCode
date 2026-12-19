import unittest

from benchmark_search import CASES, diagnose, metrics


class BenchmarkTests(unittest.TestCase):
    def test_quality_includes_misses_and_cutoff(self):
        result = metrics([1, 2, 5, None, 6], [1, 2, 3, 4, 5])
        self.assertAlmostEqual(result["hit1"], .2)
        self.assertAlmostEqual(result["hit5"], .6)
        self.assertAlmostEqual(result["mrr5"], .34)

    def test_nearest_rank_p95_and_median(self):
        result = metrics([None] * 20, list(range(20, 0, -1)))
        self.assertEqual(result["p50_ms"], 10.5)
        self.assertEqual(result["p95_ms"], 19)
        self.assertEqual(result["mrr5"], 0)

    def test_reject_incomplete_runs(self):
        with self.assertRaises(ValueError):
            metrics([], [])
        with self.assertRaises(ValueError):
            metrics([1, 2], [1])

    def test_loss_attribution(self):
        hit = {"Id": "part", "Score": .42}
        keys = ["fusion", "reranked", "topK", "threshold", "grouped", "final"]
        for stop, expected in enumerate(["retrieval", "filter", "topK", "threshold", "grouping", "displayLimit", None]):
            with self.subTest(expected=expected):
                trace = {key: [hit] if i < stop else [] for i, key in enumerate(keys)}
                trace.update(vector=[hit] if stop else [], keyword=[])
                result = diagnose(dict(diagnostics=trace, effectiveThreshold=.4,
                                       results=[{"id": "part"}] if stop == 6 else []), {"parent", "part"})
                self.assertEqual(result["lostAt"], expected)
                self.assertIsNone(result["stages"]["keyword"]["rank"])

    def test_refuse_missing_trace(self):
        with self.assertRaises(RuntimeError):
            diagnose({}, {"id"})

    def test_unique_queries(self):
        queries = [q for _, name, text in CASES for q in (name, text)]
        self.assertEqual(len(set(queries)), len(queries))


if __name__ == "__main__":
    unittest.main()
