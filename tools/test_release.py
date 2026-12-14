"""Offline release policy checks; no remote or runtime credentials required."""
import json
import unittest
from unittest.mock import mock_open, patch

import release
import release_azure as azure
import release_images as images
from release_azure import ready


class ReleaseTests(unittest.TestCase):
    def test_numeric_bumps_ignore_non_stable_or_noncanonical_tags(self):
        tags = ['v1.9.9', 'v1.10.3', 'v2.0.0-beta', 'v3.0.0+build', 'v09.0.0', 'V4.0.0', 'v5.0.٠']
        for bump, expected in [('patch', 'v1.10.4'), ('minor', 'v1.11.0'), ('major', 'v2.0.0')]:
            self.assertEqual(release.next_tag(tags, bump), expected)

    def test_first_version_and_deployment_floor(self):
        self.assertEqual(release.next_tag(['v1-rc'], 'major'), 'v0.1.0')
        for bad in ['v1.02.3', 'v1.0', 'v1.2.3\n', 'v1.2.3-beta', 'v1.2.3+x', 'v1.2.3/evil']:
            with self.assertRaises(ValueError):
                release.version(bad)
        tags = {'v1.9.0': 'a' * 40, 'v1.10.0': 'b' * 40}
        release.check_target(tags, 'v1.10.0', 'b' * 40, False)
        release.check_target(tags, 'v1.9.0', 'a' * 40, True)
        for tag, sha, rollback in [('v1.9.0', 'a' * 40, False), ('v1.10.0', 'a' * 40, True),
                                   ('v2.0.0', 'c' * 40, False)]:
            with self.assertRaises(ValueError):
                release.check_target(tags, tag, sha, rollback)

    def test_newer_tag_blocks_rollout_but_not_recording_a_verified_deployment(self):
        tag, sha = 'v0.1.0', 'a' * 40
        env = dict(TAG=tag, SOURCE_SHA=sha, ROLLBACK='false', PUBLISHED='false',
                   WEB_IMAGE='web', CLOUD_IMAGE='cloud', PUBLIC_URL='https://example.org', GITHUB_RUN_ID='1')
        tags = {tag: sha}
        record = dict(body=release.record(tag, sha, 'web', 'cloud') + '\n', html_url='release-url')
        with patch.object(release, 'env', env), patch.object(release, 'remote_tags', return_value=tags), \
                patch.object(release, 'releases', side_effect=[{}, {}, {tag: record}, {tag: record}]), \
                patch.object(release, 'run') as run, patch('builtins.print') as report:
            release.verify_record()
            tags['v0.1.1'] = 'b' * 40
            with self.assertRaisesRegex(ValueError, 'Newer stable tag'):
                release.verify_record()
            release.finish()
            report.assert_called_once_with('release-url')
            run.assert_called_once()
            self.assertEqual(run.call_args.args[:4], ('gh', 'release', 'create', tag))
            record['body'] = 'wrong pair'
            with self.assertRaisesRegex(ValueError, 'provenance'):
                release.finish()
            tags[tag] = 'c' * 40
            with self.assertRaisesRegex(ValueError, 'changed release tag'):
                release.finish()

    def test_only_the_expected_healthy_serving_revision_counts(self):
        app = dict(state='Succeeded', latest='new', ready='new', images=['desired'])
        revision = dict(state='Provisioned', name='new', health='Healthy', active=True, running='Running',
                        weight=100, images=['desired'])
        self.assertTrue(ready(app, revision, 'desired'))
        self.assertFalse(ready(dict(app, ready='old'), revision, 'desired'))
        for change in [dict(weight=0), dict(active=False), dict(images=['other']), dict(health='Unhealthy')]:
            self.assertFalse(ready(app, revision | change, 'desired'))
        self.assertFalse(ready(app, dict(revision, running='Failed'), 'desired'))

    def test_rollout_retries_only_the_failed_job_and_rechecks_state_before_writing(self):
        env = dict(WEB_APP='radiomanager-web', WORK_JOB='radiomanager-work', RECONCILE_JOB='radiomanager-reconcile',
                   BACKUP_JOB='radiomanager-backup', WEB_IMAGE='web', CLOUD_IMAGE='cloud', GITHUB_STEP_SUMMARY='summary',
                   AZURE_SUBSCRIPTION_ID='subscription', AZURE_RESOURCE_GROUP='group')
        job = dict(state='Succeeded', images=['cloud'], latest=None, ready=None, config={})
        resources = dict(web=dict(job, images=['web'], latest='r1', ready='r1'), work=dict(job, state='Failed'),
                         reconcile=job, backup=dict(job, state='Updating'))
        serving = dict(name='r1', images=['web'])

        def get(key, name, revision=None):
            return serving if revision else resources[key]

        with patch.object(azure, 'env', env), patch.object(azure, 'get', side_effect=get) as read, \
                patch.object(azure, 'validate'), patch.object(azure, 'verify') as verify, \
                patch.object(azure, 'run') as run, patch('builtins.open', mock_open()), patch('builtins.print'):
            azure.rollout(True)
            run.assert_called_once()
            cmd = run.call_args.args
            self.assertEqual(cmd[:4], ('az', 'containerapp', 'job', 'update'))
            self.assertEqual(cmd[cmd.index('--name') + 1], env['WORK_JOB'])
            self.assertEqual(cmd[cmd.index('--image') + 1], 'cloud')
            verify.assert_called_once()
            run.reset_mock()
            resources['backup'] = dict(job, state='Updating', images=['other'])
            with self.assertRaisesRegex(RuntimeError, 'backup'):
                azure.rollout(True)
            run.assert_not_called()
            resources['backup'] = job
            read.side_effect = [*resources.values(), serving, dict(job, state='Updating')]
            with self.assertRaisesRegex(RuntimeError, 'concurrent change'):
                azure.rollout(True)
            run.assert_not_called()


class ImageTests(unittest.TestCase):
    tag, sha = 'v0.1.0', 'a' * 40
    package = 'ghcr.io/zemskovmm/radiomanager-web'
    version = f'{package}:{tag}'
    alias = f'{package}:git-{sha}-{tag}'
    config = 'sha256:' + 'b' * 64
    staging = f'{package}:build-' + 'b' * 64
    digest = 'sha256:' + 'c' * 64

    def setUp(self):
        self.registry = {}
        self.remote_config = self.config
        self.entrypoint = ['dotnet', 'RadioManager.Web.dll']
        env = dict(WEB_PACKAGE=self.package.split('/', 1)[1], TAG=self.tag, SOURCE_SHA=self.sha, PUBLISHED='false')
        self.enterContext(patch.object(images, 'env', env))
        self.enterContext(patch.object(images, 'inspect', self.inspect))
        self.enterContext(patch.object(images, 'run', self.run_command))
        self.enterContext(patch.object(images.subprocess, 'run', self.push))
        self.output = self.enterContext(patch.object(images, 'output'))
        self.enterContext(patch('builtins.print'))

    def inspect(self, ref, field, optional=False):
        if field == 'Manifest':
            return {'digest': self.registry[ref]} if ref in self.registry else None
        self.assertEqual((ref, field), (f'{self.package}@{self.digest}', 'Image'))
        labels = {'org.opencontainers.image.revision': self.sha, 'org.opencontainers.image.version': self.tag,
                  'org.opencontainers.image.source': release.URL}
        return dict(os='linux', architecture='amd64', config=dict(Labels=labels, Entrypoint=self.entrypoint))

    def push(self, args, **kwargs):
        self.assertEqual(args[:2], ['docker', 'push'])
        self.assertNotIn(args[2], self.registry)
        self.registry[args[2]] = self.digest

    def run_command(self, *args):
        if args[:2] == ('gh', 'api'):
            return json.dumps(dict(visibility='private', repository=dict(full_name=release.REPO)))
        if args[:3] == ('docker', 'image', 'inspect'):
            return self.config
        if args[:2] == ('docker', 'tag'):
            return
        if args[-1] == '--raw':
            return json.dumps({'config': {'digest': self.remote_config}})
        self.assertEqual(args[:6], ('docker', 'buildx', 'imagetools', 'create', '--prefer-index=false', '--tag'))
        self.assertEqual(args[7], f'{self.package}@{self.digest}')
        self.assertNotIn(args[6], self.registry)
        self.registry[args[6]] = self.digest

    def test_bad_upload_never_becomes_a_release_alias_even_on_retry(self):
        self.remote_config = 'sha256:' + 'd' * 64
        for _ in range(2):
            with self.assertRaisesRegex(ValueError, 'Registry config'):
                images.process('web', True)
            self.assertEqual(self.registry, {self.staging: self.digest})
            images.process('web', False)
            self.output.assert_called_with(web='build')

    def test_verified_upload_completes_partial_aliases_but_reuse_requires_matching_evidence(self):
        images.process('web', True)
        for missing in (self.alias, self.version):
            del self.registry[missing]
            images.process('web', False)
            self.output.assert_called_with(web='reuse')
            images.process('web', True)
            self.assertEqual(self.registry, dict.fromkeys((self.staging, self.alias, self.version), self.digest))
            self.output.assert_called_with(web=f'{self.package}@{self.digest}')
        self.registry[self.staging] = 'sha256:' + 'd' * 64
        with self.assertRaises(ValueError):
            images.process('web', False)

    def test_same_labels_do_not_make_a_cloud_image_a_web_image(self):
        self.entrypoint = ['dotnet', 'RadioManager.Cloud.dll']
        self.registry = dict.fromkeys((self.staging, self.alias), self.digest)
        with self.assertRaisesRegex(ValueError, 'provenance'):
            images.process('web', True)
        self.assertNotIn(self.version, self.registry)
        self.package = 'ghcr.io/zemskovmm/radiomanager-cloud'
        images.env['CLOUD_PACKAGE'] = self.package.split('/', 1)[1]
        images.process('cloud', True)
        self.output.assert_called_with(cloud=f'{self.package}@{self.digest}')


if __name__ == '__main__':
    unittest.main()
