"""Exercise the one-step Unix setup with synthetic release, phone, and agent."""
import hashlib
import os
from pathlib import Path
import shlex
import subprocess
import sys
import tempfile
import unittest
from zipfile import ZipFile

SETUP = Path(__file__).resolve().parents[1] / 'setup.sh'


@unittest.skip('PhoneDeck: setup.sh está desativado neste fork')
class SetupPhoneTests(unittest.TestCase):
    def install(self, mode, root, expected_code=0, options=(), port='', up='8765', save='', other=''):
        """port: the agent's --write-port answer as space-separated key=value ('' for an agent from before the port
        setting); up: the ports something answers /api/info on, the PhoneBox agent unless the port is also in other,
        another program's; save: 'fail' to make --save-port refuse."""
        bin_dir = root / 'bin'
        bin_dir.mkdir()
        agent = root / 'PhoneBox/app'
        archive = root / 'PhoneBoxAgent-0.0.1-linux-x64.zip'
        apk = root / 'PhoneBox-0.0.1.apk'
        apk.write_bytes(b'fixture APK')
        with ZipFile(archive, 'w') as bundle:
            bundle.writestr('PhoneBoxAgent', '''#!/bin/sh
if [ "$2" = --write-ignored-usb ]; then
    case "$PHONEBOX_TEST_MODE" in
      unreadable) exit 1 ;;
      ignored|two-devices) printf '%s\n' fixture-phone > "$3" ;;
    esac
fi
if [ "$2" = --write-port ] && [ "$PHONEBOX_TEST_PORT" = fail ]; then
    echo "Could not write $3" >&2
    exit 1
elif [ "$2" = --write-port ] && [ -n "$PHONEBOX_TEST_PORT" ]; then
    printf '%s\n' $PHONEBOX_TEST_PORT > "$3"
    if [ "$4" = --wanted-port ]; then printf '%s' "$5" > "$PHONEBOX_TEST_ROOT/wanted-port"; fi
fi
if [ "$2" = --save-port ]; then
    if [ "$PHONEBOX_TEST_SAVE" = fail ]; then echo "Port $3 is the Wi-Fi port" >&2; exit 1; fi
    printf '%s' "$3" > "$PHONEBOX_TEST_ROOT/saved-port"
fi
printf '%s\n' "$PHONEBOX_TEST_AGENT"
''')
        (root / 'SHA256SUMS-0.0.1.txt').write_text(
            ''.join(f'{hashlib.sha256(p.read_bytes()).hexdigest()}  {p.name}\n'
                    for p in (archive, apk)),
            encoding='utf-8',
        )

        def stub(name, command):
            executable = bin_dir / name
            executable.write_text('#!/bin/sh\n' + command + '\n', encoding='utf-8')
            executable.chmod(0o755)

        downloader = root / 'curl.py'
        downloader.write_text("""
import os, pathlib, shutil, sys
args = sys.argv[1:]
url = args[-1]
if url.startswith('http://127.0.0.1:') and url.endswith('/api/info'):
    port = url[len('http://127.0.0.1:'):].split('/', 1)[0]
    sys.exit(0 if port in os.environ['PHONEBOX_TEST_UP'].split() else 7)
root = pathlib.Path(os.environ['PHONEBOX_TEST_ROOT'])
source = root / url.rsplit('/', 1)[-1]
dest = pathlib.Path(args[args.index('-o') + 1])
if source.suffix == '.apk' and os.environ['PHONEBOX_TEST_MODE'] == 'missing':
    sys.exit(22)
mode = os.environ['PHONEBOX_TEST_MODE']
if (source.suffix, mode) in (('.apk', 'corrupt'), ('.zip', 'corrupt-agent')):
    dest.write_bytes(b'damaged download')
else:
    shutil.copyfile(source, dest)
""", encoding='utf-8')
        stub('curl', f'exec {shlex.quote(sys.executable)} {shlex.quote(str(downloader))} "$@"')
        stub('uname', 'case "$1" in -s) echo Linux;; -m) echo x86_64;; -r) echo fixture;; esac')
        stub('id', 'echo 1000')
        stub('adb', '''case "$1" in
  devices) printf 'List of devices attached\nfixture-phone\tdevice\n'
           if [ "$PHONEBOX_TEST_MODE" = two-devices ]; then printf 'other-phone\tdevice\n'; fi ;;
  -s) case "$3:$4" in
        shell:getprop) echo 34 ;;
        install:-r) printf '%s' "$2" > "$PHONEBOX_TEST_ROOT/phone-installed"; echo Success ;;
      esac ;;
esac''')
        # lsof -nP +c 0 -iTCP:<port> -sTCP:LISTEN -Fc: the program listening on the port, as setup names it
        stub('lsof', '''for a in "$@"; do case "$a" in -iTCP:*) p="${a#-iTCP:}" ;; esac; done
case " $PHONEBOX_TEST_OTHER " in *" $p "*) printf 'p1\ncnginx\n'; exit 0 ;; esac
case " $PHONEBOX_TEST_UP " in *" $p "*) printf 'p1\ncPhoneBoxAgent\n'; exit 0 ;; esac
exit 1''')
        stub('nohup', 'touch "$PHONEBOX_TEST_ROOT/agent-started"')
        for name in ('gh', 'systemctl', 'pgrep', 'ldd'):
            stub(name, 'exit 1')
        for name in ('pkill', 'sleep'):
            stub(name, 'exit 0')
        env = dict(os.environ, PATH=str(bin_dir) + os.pathsep + os.environ['PATH'],
                   HOME=str(root), XDG_CONFIG_HOME=str(root / '.config'), TMPDIR=str(root), PHONEBOX_TEST_ROOT=str(root),
                   PHONEBOX_TEST_AGENT=str(agent), PHONEBOX_TEST_MODE=mode,
                   PHONEBOX_TEST_PORT=port, PHONEBOX_TEST_UP=up, PHONEBOX_TEST_SAVE=save, PHONEBOX_TEST_OTHER=other,
                   DISPLAY='', WAYLAND_DISPLAY='')
        result = subprocess.run(
            ['/bin/bash', str(SETUP), '--yes', '--no-autostart', '--no-extras', '--version', '0.0.1', *options],
            env=env, capture_output=True, text=True, timeout=20,
        )
        self.assertEqual(result.returncode, expected_code, result.stdout + result.stderr)
        self.assertEqual((agent / 'PhoneBoxAgent').exists(), expected_code == 0)
        self.assertEqual((root / 'agent-started').exists(), expected_code == 0,
                         result.stdout + result.stderr)
        return result

    def test_download_and_verification_failures_keep_desktop_running(self):
        for mode in ('missing', 'corrupt'):
            with self.subTest(mode=mode), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                result = self.install(mode, root)
                self.assertIn('Phone app skipped', result.stdout)
                self.assertIn('PhoneBox is running', result.stdout)
                self.assertFalse((root / 'phone-installed').exists())

    def test_unverified_agent_still_blocks_installation(self):
        with tempfile.TemporaryDirectory() as directory:
            result = self.install('corrupt-agent', Path(directory), expected_code=1)
            self.assertIn('the agent download could not be verified', result.stderr)

    def test_verified_apk_still_reaches_the_phone(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.install('valid', root)
            self.assertTrue((root / 'phone-installed').exists())

    def test_ignored_device_is_never_installed_even_with_an_explicit_serial(self):
        for options in ((), ('--serial', 'fixture-phone')):
            with self.subTest(options=options), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                result = self.install('ignored', root, options=options)
                self.assertIn('Skipping the phone app', result.stderr)
                self.assertFalse((root / 'phone-installed').exists())

    def test_other_device_can_still_be_installed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            self.install('two-devices', root)
            self.assertEqual((root / 'phone-installed').read_text(), 'other-phone')

    def test_failed_policy_keeps_desktop_setup_working(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            result = self.install('unreadable', root)
            self.assertIn('could not read the USB ignore settings', result.stdout)
            self.assertFalse((root / 'phone-installed').exists())

    def test_old_agent_cannot_validate_an_existing_configuration(self):
        for policy in ('{"ignoredDeviceSerials":["fixture-phone"]}',
                       r'{"ignoredDevice\u0053erials":["fixture-phone"]}', '{'):
            with self.subTest(policy=policy), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                config = root / '.config/PhoneBox/config.json'
                config.parent.mkdir(parents=True)
                config.write_text(policy, encoding='utf-8')
                result = self.install('valid', root)
                self.assertIn('could not read the USB ignore settings', result.stdout)
                self.assertFalse((root / 'phone-installed').exists())

    # The local port (#682): the agent answers --write-port, setup saves with --save-port once the new agent is installed.

    def test_taken_port_is_replaced_by_the_free_one_offered(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            result = self.install('valid', root, port='saved=8765 port=8765 problem=in-use free=8767', up='8767')
            self.assertIn('Port 8765 is used by another program', result.stdout)
            self.assertIn('Use port 8767 for PhoneBox instead?', result.stdout)
            self.assertEqual((root / 'saved-port').read_text(), '8767')
            self.assertIn('PhoneBox is running: settings at http://127.0.0.1:8767', result.stdout)

    def test_the_running_agent_on_the_saved_port_is_kept(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            result = self.install('valid', root, port='saved=8770 port=8770 problem=in-use free=8767', up='8770')
            self.assertNotIn('Use port', result.stdout)
            self.assertFalse((root / 'saved-port').exists())
            self.assertIn('PhoneBox is running: settings at http://127.0.0.1:8770', result.stdout)

    def test_another_program_that_answers_on_the_saved_port_keeps_the_conflict(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            # it answers /api/info too, but it is not PhoneBox: setup stopping PhoneBox would not free the port
            result = self.install('valid', root, port='saved=8770 port=8770 problem=in-use free=8767', up='8770 8767',
                                  other='8770')
            self.assertIn('Port 8770 is used by another program', result.stdout)
            self.assertIn('Use port 8767 for PhoneBox instead?', result.stdout)
            self.assertEqual((root / 'saved-port').read_text(), '8767')
            self.assertIn('PhoneBox is running: settings at http://127.0.0.1:8767', result.stdout)

    def test_another_program_on_the_port_is_not_taken_for_the_started_agent(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            result = self.install('valid', root, options=('--port', '8770'),
                                  port='saved=8770 port=8770 problem=in-use free=8767', up='8770', other='8770')
            self.assertIn('PhoneBox will not start until it is free (--port 8770)', result.stdout)
            self.assertNotIn('PhoneBox is running', result.stdout)
            self.assertIn('The agent did not answer', result.stdout)

    def test_port_option_is_asked_about_and_saved(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            result = self.install('valid', root, options=('--port', '8770'), port='saved=8765 port=8770', up='8770')
            self.assertEqual((root / 'wanted-port').read_text(), '8770')
            self.assertEqual((root / 'saved-port').read_text(), '8770')
            self.assertIn('Port 8770 saved', result.stdout)
            self.assertIn('settings at http://127.0.0.1:8770', result.stdout)

    def test_a_port_that_cannot_be_used_stops_setup_before_it_changes_anything(self):
        cases = (
            (('--port', '80'), '', '--port needs a port between 1024 and 65535'),
            (('--port', 'x'), '', '--port needs a port between 1024 and 65535'),
            (('--port', '6000'), '', 'a port browsers refuse to open'),
            (('--port', '8766'), 'saved=8765 port=8766 problem=wifi free=8767', 'is the Wi-Fi port'),
            # an agent from before the port setting starts on 8765 whatever it is told
            (('--port', '8770'), '', '--port needs a newer release'),
        )
        for options, port, error in cases:
            with self.subTest(options=options), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                result = self.install('valid', root, expected_code=1, options=options, port=port)
                self.assertIn(error, result.stderr)
                self.assertFalse((root / 'saved-port').exists())
                # refused before anything is installed: adb and the optional helpers come after the port
                self.assertNotIn('Checking adb', result.stdout)

    def test_an_agent_that_does_not_answer_about_its_port_does_not_stop_setup(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            result = self.install('valid', root, options=('--port', '8770'), port='fail')
            self.assertIn('The new agent did not say which port it uses (Could not write', result.stdout)
            self.assertIn('--port 8770 is not saved', result.stdout)
            self.assertFalse((root / 'saved-port').exists())
            self.assertIn('PhoneBox is running: settings at http://127.0.0.1:8765', result.stdout)

    def test_a_port_that_was_not_saved_keeps_the_saved_one(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            result = self.install('valid', root, port='saved=8765 port=8765 problem=in-use free=8767', up='', save='fail')
            self.assertIn('Port 8767 was not saved: Port 8767 is the Wi-Fi port. PhoneBox stays on port 8765.', result.stdout)
            self.assertIn('Its log:', result.stdout)


if __name__ == '__main__':
    unittest.main()
