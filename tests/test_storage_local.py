"""Exercise the local fixture's safety decisions without touching a Docker daemon."""
import importlib.util
import io
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import unittest
from contextlib import redirect_stdout
from unittest.mock import MagicMock, patch

SPEC = importlib.util.spec_from_file_location('storage_local', Path(__file__).resolve().parents[1] / 'tools/test-storage-local.py')
assert SPEC is not None and SPEC.loader is not None
fixture = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(fixture)


class Docker:
    """Record mutations at the CLI boundary, including creation with a lost reply."""
    ident = 'c' * 64
    volume = 'd' * 64

    def __init__(self):
        self.info = None
        self.mutations = []
        self.runner_env = None
        self.calls = []
        self.endpoint = 'unix:///test/docker.sock'
        self.lose_reply = False
        self.signal_create = False
        self.create_finished = False
        self.volume_after_rm = 'absent'
        self.kept_container = False
        self.alter = lambda info: None

    def __call__(self, argv, **kwargs):
        def result(stdout='', stderr='', status=0):
            return subprocess.CompletedProcess(argv, status, stdout, stderr)

        tool, *args = argv
        self.calls.append((tool, args, kwargs.get('env', {})))
        if tool == 'git':
            return result()
        if tool != 'docker':
            self.runner_env = kwargs['env']
            return result()
        if args[:2] == ['context', 'inspect']:
            return result(self.endpoint)
        if args[0] == '--host':
            args = args[2:]
        if args[0] in ('create', 'run'):
            name = args[args.index('--name') + 1]
            label, value = args[args.index('--label') + 1].split('=')
            self.info = {'Id': self.ident, 'Name': '/' + name, 'Config': {'Labels': {label: value}, 'Image': fixture.IMAGE},
                         'State': {'Running': True}, 'HostConfig': {'Binds': None, 'Mounts': [], 'VolumesFrom': None},
                         'Mounts': [{'Type': 'volume', 'Name': self.volume, 'Driver': 'local', 'Destination': '/data', 'RW': True}],
                         'NetworkSettings': {'Ports': {f'{port}/tcp': [{'HostIp': '127.0.0.1', 'HostPort': str(port)}]
                                                       for port in (10000, 10001, 10002)}}}
            self.alter(self.info)
            if self.signal_create:
                os.kill(os.getpid(), signal.SIGTERM)
                self.create_finished = True
            if self.lose_reply:
                raise KeyboardInterrupt()
            return result(self.ident)
        if args[0] == 'inspect' or args[:2] == ['container', 'inspect']:
            if self.info:
                return result(json.dumps([self.info]))
            return result('[]', 'Error response from daemon: No such container: ' + args[-1], 1)
        if args[0] == 'stop' or args[:2] == ['container', 'rm']:
            self.mutations.append(args)
            if not self.kept_container:
                self.info = None
            return result()
        if args[0] == 'start':
            self.mutations.append(args)
            return result()
        if args[:2] == ['volume', 'inspect']:
            if self.volume_after_rm == 'unknown':
                return result('', 'Docker daemon unavailable', 1)
            if self.volume_after_rm == 'present':
                return result('[{}]')
            return result('[]', f'Error response from daemon: get {args[-1]}: no such volume', 1)
        if args[:2] == ['container', 'ls']:
            return result()
        raise AssertionError('unexpected command ' + repr(args))


class FixtureTest(unittest.TestCase):
    def run_daemon(self, daemon, wrong_service=None, lane='foundation'):
        seen = []

        def client(host, port, **kwargs):
            self.assertEqual(host, '127.0.0.1')
            seen.append(port)
            service = {10000: 'Blob', 10001: 'Queue', 10002: 'Table'}[port]
            response = MagicMock()
            response.getresponse.return_value.__enter__.return_value.getheader.return_value = (
                'other-server' if service == wrong_service else f'Azurite-{service}/3')
            return response

        with redirect_stdout(io.StringIO()), patch.object(subprocess, 'run', side_effect=daemon), \
             patch.object(sys, 'argv', ['fixture', lane] if lane else ['fixture']), \
             patch.dict(os.environ, {'DOCKER_HOST': '', 'DOCKER_CONTEXT': ''}), \
             patch('http.client.HTTPConnection', side_effect=client), \
             patch('time.monotonic', side_effect=range(0, 100000, 1)), patch('time.sleep'):
            fixture.main()
        return seen

    def test_pins_local_daemon_and_separates_credentials(self):
        daemon = Docker()
        poisoned = {'AZURE_CLIENT_SECRET': 'ambient-marker', 'HTTP_PROXY': 'ambient-marker',
                    'Google__ClientSecret': 'ambient-marker', 'RADIOMANAGER_TEST_STORAGE': 'ambient-marker'}
        with patch.dict(os.environ, poisoned):
            seen = self.run_daemon(daemon)
        self.assertEqual(seen, [10000, 10001, 10002])
        for tool, args, env in daemon.calls:
            if tool == 'docker' and args[0] != 'context':
                self.assertEqual(args[:2], ['--host', daemon.endpoint])
                self.assertNotIn('RADIOMANAGER_TEST_STORAGE', env)
                self.assertEqual('AZURITE_ACCOUNTS' in env, args[2] == 'create')
                if args[2] == 'create':
                    self.assertIn('--pull=missing', args)
                    self.assertIn(fixture.IMAGE, args)
            self.assertNotIn('ambient-marker', env.values())
        assert daemon.runner_env is not None
        self.assertNotIn('AZURITE_ACCOUNTS', daemon.runner_env)
        self.assertNotEqual(daemon.runner_env['HOME'], os.environ['HOME'])
        self.assertNotEqual(daemon.runner_env['TMPDIR'], os.environ.get('TMPDIR'))
        self.assertFalse(Path(daemon.runner_env['HOME']).exists())
        self.assertIn('TableEndpoint=http://127.0.0.1:10002/radiotest', daemon.runner_env['RADIOMANAGER_TEST_STORAGE'])

    def test_build_uses_locked_restore_without_the_fixture_key(self):
        daemon = Docker()
        self.run_daemon(daemon)
        commands = [(args, env) for tool, args, env in daemon.calls if tool == str(fixture.DOTNET)]
        self.assertEqual([args[0] for args, _ in commands], ['restore', 'build', 'run'])
        self.assertIn('--locked-mode', commands[0][0])
        self.assertIn('--no-restore', commands[1][0])
        for args, env in commands[:2]:
            self.assertNotIn('RADIOMANAGER_TEST_STORAGE', env)
            self.assertNotIn('-p:NuGetAudit=false', args)

    def test_rejects_remote_daemon_before_mutation(self):
        daemon = Docker()
        daemon.endpoint = 'ssh://other-machine'
        with self.assertRaises(RuntimeError):
            self.run_daemon(daemon)
        self.assertIsNone(daemon.info)
        self.assertEqual(daemon.mutations, [])
        self.assertIsNone(daemon.runner_env)

    def test_no_runner_until_each_service_identifies_itself(self):
        for service in ('Blob', 'Queue', 'Table'):
            daemon = Docker()
            with self.subTest(service=service), self.assertRaises(RuntimeError):
                self.run_daemon(daemon, wrong_service=service)
            self.assertIsNone(daemon.runner_env)
            self.assertIsNone(daemon.info)

    def test_foreign_name_never_reaches_runner_or_deletion(self):
        daemon = Docker()
        daemon.alter = lambda info: info.update(Name='/some-other-container')
        with self.assertRaises(RuntimeError):
            self.run_daemon(daemon)
        self.assertIsNone(daemon.runner_env)
        self.assertEqual(daemon.mutations, [])

    def test_refuses_foreign_container_or_mount_without_removal(self):
        for what, alter in [
            ('id', lambda i: i.update(Id='e' * 64)),
            ('label', lambda i: i['Config'].update(Labels={})),
            ('image', lambda i: i['Config'].update(Image='some-other-image')),
            ('bind', lambda i: i['Mounts'][0].update(Type='bind')),
            ('extra mount', lambda i: i['Mounts'].append(dict(i['Mounts'][0]))),
            ('destination', lambda i: i['Mounts'][0].update(Destination='/elsewhere')),
            ('named volume', lambda i: i['Mounts'][0].update(Name='shared-data')),
            ('explicit volume', lambda i: i['HostConfig'].update(Binds=['d' * 64 + ':/data'])),
        ]:
            with self.subTest(what=what):
                daemon = Docker()
                daemon.alter = alter
                with self.assertRaises(RuntimeError):
                    self.run_daemon(daemon)
                self.assertIsNone(daemon.runner_env)
                self.assertEqual(daemon.mutations, [])

    def test_only_exact_three_single_loopback_bindings_reach_runner(self):
        for what, alter in [
            ('public', lambda p: p['10000/tcp'][0].update(HostIp='0.0.0.0')),
            ('extra binding', lambda p: p['10001/tcp'].append({'HostIp': '::', 'HostPort': '10001'})),
            ('missing', lambda p: p.pop('10002/tcp')),
            ('extra port', lambda p: p.update({'2222/tcp': p['10000/tcp']})),
            ('invalid port', lambda p: p['10002/tcp'][0].update(HostPort='65536')),
        ]:
            with self.subTest(what=what):
                daemon = Docker()
                daemon.alter = lambda i: alter(i['NetworkSettings']['Ports'])
                with self.assertRaises(RuntimeError):
                    self.run_daemon(daemon)
                self.assertIsNone(daemon.runner_env)


    def test_interrupted_create_recovers_exact_resource_not_a_foreign_one(self):
        for owned in (True, False):
            with self.subTest(owned=owned):
                daemon = Docker()
                daemon.lose_reply = True
                if not owned:
                    daemon.alter = lambda info: info['Config'].update(Labels={})
                with self.assertRaises(KeyboardInterrupt if owned else RuntimeError):
                    self.run_daemon(daemon)
                self.assertEqual(daemon.mutations, [['container', 'rm', '--force', '--volumes', daemon.ident]] if owned else [])
                self.assertIsNone(daemon.runner_env)

    def test_sigterm_during_create_waits_for_reply_before_cleanup(self):
        daemon = Docker()
        daemon.signal_create = True
        with self.assertRaises(SystemExit) as exited:
            self.run_daemon(daemon)
        self.assertEqual(exited.exception.code, 128 + signal.SIGTERM)
        self.assertTrue(daemon.create_finished)
        self.assertEqual(daemon.mutations, [['container', 'rm', '--force', '--volumes', daemon.ident]])
        self.assertIsNone(daemon.runner_env)

    def test_supported_suite_dispatch(self):
        for lane in (None, 'foundation', 'queue', 'editorial', 'processing', 'search', 'telegram', 'review',
                     'runtime', 'backup', 'team-access', 'maintenance', 'web', 'web-console', 'preparation'):
            with self.subTest(lane=lane):
                daemon = Docker()
                self.run_daemon(daemon, lane=lane)
                args, = [a for tool, a, _ in daemon.calls if tool == str(fixture.DOTNET) and a[0] == 'run']
                project, test_args = {'web': ('Web.Tests', ['--cloud']), 'web-console': ('Web.Tests', ['--cloud-console']),
                                      'preparation': ('Backend.IntegrationTests', ['--storage'])}.get(
                                          lane, ('Storage.Tests', [lane] if lane else []))
                self.assertEqual(args[args.index('--project') + 1], 'tests/RadioManager.' + project)
                self.assertEqual(args[args.index('--') + 1:], test_args)

    def test_unverified_container_or_volume_removal_fails_closed(self):
        for what in ('container', 'volume', 'daemon failure'):
            daemon = Docker()
            daemon.kept_container = what == 'container'
            daemon.volume_after_rm = {'container': 'absent', 'volume': 'present', 'daemon failure': 'unknown'}[what]
            with self.subTest(what=what), self.assertRaises(RuntimeError):
                self.run_daemon(daemon)


if __name__ == '__main__':
    unittest.main()
