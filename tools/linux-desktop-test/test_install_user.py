"""Exercise the per-user menu installer only in isolated temporary directories."""
from pathlib import Path
import os
import shutil
import subprocess
import tempfile
import time
import unittest


TOOL = Path(__file__).resolve().parent


class InstallUserTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='pitcrew-menu-')
        self.root = Path(self.temp.name)
        self.home = self.root / 'home'
        self.home.mkdir()
        self.data = self.root / 'xdg data'
        self.env = dict(os.environ, HOME=str(self.home), XDG_DATA_HOME=str(self.data))
        self.target = self.data / 'applications' / 'pitcrew.desktop'

    def tearDown(self):
        self.temp.cleanup()

    def app(self, name='PitCrew app'):
        path = self.root / name
        path.mkdir()
        shutil.copyfile(TOOL / 'install-user.sh', path / 'install-user.sh')
        shutil.copyfile(TOOL / 'pitcrew.desktop', path / 'pitcrew.desktop')
        (path / 'pitcrew').write_text('#!/bin/sh\nexit 0\n', encoding='utf-8')
        return path

    def run_installer(self, app, env=None):
        return subprocess.run(['/bin/sh', str(app / 'install-user.sh')], env=env or self.env,
                              capture_output=True, text=True, timeout=15)

    def test_install_and_idempotent_retry_keep_literal_metacharacters(self):
        app = self.app('PitCrew $test % name')
        first = self.run_installer(app)
        self.assertEqual(first.returncode, 0, first.stderr)
        original = self.target.read_bytes()
        self.assertIn(b'PitCrew \\\\$test %% name', original)
        before = self.target.stat().st_mtime_ns
        second = self.run_installer(app)
        self.assertEqual(second.returncode, 0, second.stderr)
        self.assertEqual(self.target.read_bytes(), original)
        self.assertEqual(self.target.stat().st_mtime_ns, before)

    def test_newline_and_carriage_return_in_app_path_are_rejected(self):
        for index, name in enumerate(('app\nmalicious', 'trailing\n', 'app\rmalicious')):
            with self.subTest(name=repr(name)):
                app = self.app(name)
                data = self.root / f'data-{index}'
                result = self.run_installer(app, dict(self.env, XDG_DATA_HOME=str(data)))
                self.assertNotEqual(result.returncode, 0)
                self.assertFalse(data.exists(), 'reject before creating any menu files')

    @unittest.skipUnless(shutil.which('gio') and shutil.which('dbus-run-session'), 'GIO and D-Bus required')
    def test_real_gio_launcher_uses_literal_path(self):
        app = self.app('PitCrew $test % "quotes" \\ `backticks`')
        marker = self.root / 'launched'
        (app / 'pitcrew').write_text('#!/bin/sh\nprintf launched > "$PITCREW_LAUNCH_MARKER"\n', encoding='utf-8')
        env = dict(self.env, PITCREW_LAUNCH_MARKER=str(marker))
        result = self.run_installer(app, env)
        self.assertEqual(result.returncode, 0, result.stderr)
        result = subprocess.run(['dbus-run-session', '--', 'gio', 'launch', str(self.target)],
                                env=env, capture_output=True, text=True, timeout=15)
        self.assertEqual(result.returncode, 0, result.stderr)
        for _ in range(100):
            if marker.exists():
                break
            time.sleep(.02)
        self.assertEqual(marker.read_text(encoding='utf-8'), 'launched')

    def test_existing_foreign_entry_and_edited_entry_are_never_overwritten(self):
        app = self.app()
        self.target.parent.mkdir(parents=True)
        original = b'[Desktop Entry]\nName=Another application\nExec=other\n'
        self.target.write_bytes(original)
        result = self.run_installer(app)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.target.read_bytes(), original)
        self.assertEqual(list(self.target.parent.iterdir()), [self.target])

    def test_existing_symlink_is_not_followed(self):
        app = self.app()
        self.target.parent.mkdir(parents=True)
        other = self.root / 'unrelated.desktop'
        other.write_bytes(b'do not change\n')
        self.target.symlink_to(other)
        result = self.run_installer(app)
        self.assertNotEqual(result.returncode, 0)
        self.assertTrue(self.target.is_symlink())
        self.assertEqual(other.read_bytes(), b'do not change\n')

    def test_new_entry_created_during_install_is_not_replaced(self):
        app = self.app()
        wrappers = self.root / 'bin'
        wrappers.mkdir()
        intercept = wrappers / 'ln'
        intercept.write_text('#!/bin/sh\nprintf "another app\\n" > "$3"\nexec /usr/bin/ln "$@"\n', encoding='utf-8')
        intercept.chmod(0o755)
        result = self.run_installer(app, dict(self.env, PATH=str(wrappers) + os.pathsep + self.env['PATH']))
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.target.read_bytes(), b'another app\n')
        self.assertEqual(list(self.target.parent.iterdir()), [self.target])


if __name__ == '__main__':
    unittest.main()
