"""Check the Japanese coach pack against its English source."""
import json
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[2]
HOLE = re.compile(r'\{\d+(?::[^{}]*)?\}')


class JapaneseCoachingTests(unittest.TestCase):
    def test_every_trigger_has_the_values_of_the_source(self):
        data = json.loads((ROOT / 'PitCrew.Services/Resources/coaching_responses.json').read_text(encoding='utf-8'))
        self.assertEqual(data['en'].keys(), data['ja'].keys())
        for coach, source in data['en'].items():
            translation = data['ja'][coach]
            self.assertEqual(source.keys(), translation.keys(), coach)
            self.assertGreaterEqual(sum(len(v) > 1 for v in translation.values()), 100, coach)
            for trigger, variants in translation.items():
                with self.subTest(coach=coach, trigger=trigger):
                    self.assertTrue(variants)
                    self.assertEqual(len(variants), len(set(variants)), (coach, trigger))
                    for index, variant in enumerate(variants):
                        self.assertTrue(variant.strip())
                        reference = source[trigger][index if len(variants) == len(source[trigger]) else 0]
                        expected, actual = HOLE.findall(reference), HOLE.findall(variant)
                        if len(variants) == len(source[trigger]):
                            self.assertEqual(sorted(expected), sorted(actual))
                        else:
                            self.assertEqual(set(expected), set(actual))


if __name__ == '__main__':
    unittest.main()
