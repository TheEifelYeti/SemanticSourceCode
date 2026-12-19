import unittest

from benchmark_search import CASES, metrics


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

    def test_unique_queries(self):
        queries = [q for _, name, text in CASES for q in (name, text)]
        self.assertEqual(len(set(queries)), len(queries))


if __name__ == "__main__":
    unittest.main()
