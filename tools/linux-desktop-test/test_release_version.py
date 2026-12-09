"""The packaging script and the existing Linux client use the same version contract."""
import subprocess
import unittest
from pathlib import Path


class ReleaseVersionTest(unittest.TestCase):
    def test_package_version_boundary(self):
        script = Path(__file__).with_name('release-version.sh')
        cases = {
            '0.8.6': True, '0.0.0': True, '999999999.999999999.999999999': True,
            '1.2.3-rc1': False, '1.2.3+build': False, '1.2.3.4': False,
            '01.2.3': False, '1.02.3': False, '1.2.03': False,
            '1000000000.2.3': False, '1.-2.3': False, '1.2': False,
            '1.2.3\n': False, ' 1.2.3': False, '': False,
        }
        for value, expected in cases.items():
            with self.subTest(value=value):
                result = subprocess.run(['bash', str(script), value], check=False,
                                        capture_output=True, text=True)
                self.assertEqual(result.returncode == 0, expected)


if __name__ == '__main__':
    unittest.main()
