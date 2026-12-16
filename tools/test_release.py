"""Offline release policy checks; no remote or runtime credentials required."""
import json
import subprocess
import unittest
from unittest.mock import call, mock_open, patch

import merge_pr
import release
import release_azure as azure
import release_images as images
from release_azure import ready


CONTEXT = dict(GITHUB_REPOSITORY='example/service', GITHUB_SERVER_URL='https://git.example.org',
               GITHUB_REPOSITORY_ID='42', RELEASE_REPOSITORY_ID='42', REGISTRY='ghcr.io',
               IMAGE_PLATFORM='linux/amd64')


class ReleaseTests(unittest.TestCase):
    def test_numeric_bumps_ignore_non_stable_or_noncanonical_tags(self):
        tags = ['v1.9.9', 'v1.10.3', 'v2.0.0-beta', 'v3.0.0+build', 'v09.0.0', 'V4.0.0', 'v5.0.٠']
        for bump, expected in [('patch', 'v1.10.4'), ('minor', 'v1.11.0'), ('major', 'v2.0.0')]:
            self.assertEqual(release.next_tag(tags, bump), expected)

    def test_first_version_and_deployment_floor(self):
        with patch.dict(release.POLICY, initial_version='v2.3.4'):
            self.assertEqual(release.next_tag(['v1-rc'], 'major'), 'v2.3.4')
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

    def test_configured_resources_must_be_distinct_and_not_paths(self):
        with patch.object(azure, 'env', dict(WEB_APP='site', WORK_JOB='worker', RECONCILE_JOB='timer')):
            self.assertEqual(azure.resources(), dict(web='site', work='worker', reconcile='timer'))
            for value in ('worker', '../other', ' ', '--help'):
                azure.env['BACKUP_JOB'] = value
                with self.assertRaises(ValueError):
                    azure.resources()

    def test_incomplete_smoke_policy_cannot_pass_without_both_requests(self):
        with patch.object(azure, 'env', {'PUBLIC_URL': 'https://example.org'}), \
                patch.object(azure, 'run', return_value='302 https://example.org/reader'):
            for redirects in ({}, {'/': '/reader'}):
                with patch.dict(azure.POLICY, redirects=redirects), self.assertRaises(ValueError):
                    azure.smoke()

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
        env = dict(WEB_APP='site', WORK_JOB='worker', RECONCILE_JOB='timer',
                   BACKUP_JOB='backup', WEB_IMAGE='web', CLOUD_IMAGE='cloud', GITHUB_STEP_SUMMARY='summary',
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


class TrustedPullTests(unittest.TestCase):
    def setUp(self):
        self.author = dict(login='writer', type='User', id=11)
        self.repo = dict(id=42, fork=False, default_branch='main')
        self.head = dict(sha='a' * 40, repo=self.repo)
        self.pr = dict(number=7, user=self.author, state='open', draft=False, head=self.head,
                       base=dict(ref='main', repo=self.repo), mergeable=True)
        self.event = dict(repository=self.repo, sender=self.author, number=7, pull_request=self.pr)
        self.writer = dict(user=self.author, permission='write')
        self.sha = 'b' * 40
        self.result = dict(merged=True, sha=self.sha)
        self.bot = dict(login='github-actions[bot]', type='Bot', id=41898282)
        self.closed = dict(self.pr, state='closed', merged=True, merged_by=self.bot, merge_commit_sha=self.sha)
        self.parents = [dict(sha='c' * 40), dict(sha=self.head['sha'])]
        self.commit = dict(sha=self.sha, parents=self.parents)
        self.enterContext(patch.dict(merge_pr.os.environ, **CONTEXT, GITHUB_EVENT_NAME='pull_request_target',
                                    GITHUB_RUN_ATTEMPT='1'))
        self.api = self.enterContext(patch.object(merge_pr, 'api'))
        self.enterContext(patch('builtins.print'))

    def test_merge_uses_pinned_head_and_dispatches_only_the_returned_commit(self):
        self.api.side_effect = [self.writer, self.pr, self.result, None]
        merge_pr.merge(self.event)
        self.assertEqual(self.api.call_args_list, [
            call('collaborators/writer/permission'), call('pulls/7'),
            call('pulls/7/merge', '-X', 'PUT', '-f', f"sha={self.head['sha']}", '-f', 'merge_method=merge'),
            call('dispatches', '-X', 'POST', '-f', 'event_type=main-merged', '-f',
                 f"client_payload[sha]={self.result['sha']}")])

    def test_writer_revocation_during_mergeability_wait_blocks_the_put(self):
        actor = dict(login='other', id=12, type='User')
        for revoked in ('writer', 'other'):
            access = {'writer': self.writer.copy(), 'other': dict(user=actor, permission='maintain')}

            def read(path, *args):
                if path.startswith('collaborators/'):
                    return access[path.split('/')[1]].copy()
                if path == 'pulls/7':
                    return dict(self.pr, mergeable=None if access[revoked]['permission'] != 'read' else True)
                self.fail(f'Unexpected write after {revoked} lost access: {path}')

            self.api.side_effect = read
            with self.subTest(revoked=revoked), \
                    patch('time.sleep', side_effect=lambda _: access[revoked].update(permission='read')):
                merge_pr.merge(dict(self.event, sender=actor))

    def test_failed_dispatch_rerun_recovers_only_the_verified_merge_without_another_put(self):
        self.api.side_effect = [self.writer, self.pr, self.result, subprocess.TimeoutExpired('gh', 30),
                                self.writer, self.closed, self.commit, None]
        with self.assertRaises(subprocess.TimeoutExpired):
            merge_pr.merge(self.event)
        with patch.dict(merge_pr.os.environ, GITHUB_RUN_ATTEMPT='2'):
            merge_pr.merge(self.event)
        self.assertEqual(self.api.call_args_list[4:], [
            call('collaborators/writer/permission'), call('pulls/7'), call('commits/' + self.sha),
            call('dispatches', '-X', 'POST', '-f', 'event_type=main-merged', '-f',
                 'client_payload[sha]=' + self.sha)])

    def test_ambiguous_merge_reads_back_the_bound_commit_instead_of_repeating_the_put(self):
        self.api.side_effect = [self.writer, self.pr, subprocess.TimeoutExpired('gh', 30), self.closed,
                                self.commit, None]
        merge_pr.merge(self.event)
        self.assertEqual([c.args[0] for c in self.api.call_args_list],
                         ['collaborators/writer/permission', 'pulls/7', 'pulls/7/merge', 'pulls/7',
                          'commits/' + self.sha, 'dispatches'])
        self.assertEqual(self.api.call_args.args[-1], 'client_payload[sha]=' + self.sha)

    def test_rerun_refuses_unrelated_or_unverified_merges(self):
        merge_pr.os.environ['GITHUB_RUN_ATTEMPT'] = '2'
        for change in [dict(merged=False), dict(merged_by=self.author), dict(merged_by=dict(self.bot, id=1)),
                       dict(merged_by=dict(self.bot, login='other[bot]')), dict(merged_by=dict(self.bot, type='User')),
                       dict(head=dict(self.head, sha='c' * 40)), dict(head=dict(self.head, repo=dict(id=19))),
                       dict(base=dict(ref='other', repo=self.repo)), dict(base=dict(ref='main', repo=dict(id=19))),
                       dict(user=dict(self.author, id=12)), dict(draft=True)]:
            self.api.side_effect = [self.writer, dict(self.closed, **change)]
            merge_pr.merge(self.event)
        for sha, commit in [('../head', None), (self.sha, dict(self.commit, sha='d' * 40)),
                            (self.sha, dict(self.commit, parents=self.parents[::-1])),
                            (self.sha, dict(self.commit, parents=[]))]:
            self.api.side_effect = [self.writer, dict(self.closed, merge_commit_sha=sha), commit]
            with self.assertRaises(RuntimeError):
                merge_pr.merge(self.event)
        self.assertFalse(any('POST' in c.args or 'PUT' in c.args for c in self.api.call_args_list))

    def test_schedule_rechecks_each_candidate_and_recovers_its_own_handoff(self):
        merge_pr.os.environ.update(GITHUB_EVENT_NAME='schedule', GITHUB_REF='refs/heads/main',
                                   GITHUB_ACTOR='writer', GITHUB_ACTOR_ID='11')
        blocked = dict(self.pr, number=6, mergeable_state='blocked')
        pages = [[dict(self.pr, draft=True), dict(self.pr, user=self.bot),
                  dict(self.pr, head=dict(self.head, repo=dict(id=19))), blocked],
                 [dict(self.pr, number=8), dict(self.pr, title='untrusted')]]
        self.api.side_effect = [pages, self.writer, blocked, dict(self.writer, permission='read'),
                                self.writer, self.pr, self.result, subprocess.TimeoutExpired('gh', 30),
                                self.writer, self.closed, self.commit, None]
        candidates = merge_pr.candidates(42)
        self.api.assert_called_once_with('pulls?state=open&base=main&per_page=100', '--paginate', '--slurp')
        self.assertEqual([pr['number'] for pr in candidates], [6, 8, 7])
        self.assertNotIn('untrusted', json.dumps(candidates))
        event = dict(repository=self.repo)
        for candidate in candidates[:2]:
            merge_pr.os.environ['SCHEDULED_PR'] = json.dumps(candidate)
            merge_pr.merge(event)
        merge_pr.os.environ['SCHEDULED_PR'] = json.dumps(candidates[-1])
        with self.assertRaises(subprocess.TimeoutExpired):
            merge_pr.merge(event)
        merge_pr.os.environ['GITHUB_RUN_ATTEMPT'] = '2'
        merge_pr.merge(event)
        self.assertEqual([c.args[0] for c in self.api.call_args_list if 'PUT' in c.args], ['pulls/7/merge'])
        self.assertEqual([c.args[-1] for c in self.api.call_args_list if 'POST' in c.args],
                         ['client_payload[sha]=' + self.sha] * 2)

    def test_schedule_requires_original_default_branch_and_protects_the_snapshot(self):
        merge_pr.os.environ.update(GITHUB_EVENT_NAME='schedule', GITHUB_REF='refs/heads/main',
                                   GITHUB_ACTOR='writer', GITHUB_ACTOR_ID='11', SCHEDULED_PR=json.dumps(self.pr))
        for repo in [dict(self.repo, fork=True), dict(self.repo, id=1), dict(self.repo, default_branch='other')]:
            merge_pr.merge(dict(self.event, repository=repo))
        with patch.dict(merge_pr.os.environ, GITHUB_REF='refs/heads/other'):
            merge_pr.merge(self.event)
        self.api.assert_not_called()
        for change in [dict(user=self.bot), dict(draft=True), dict(head=dict(self.head, repo=dict(id=19))),
                       dict(head=dict(self.head, sha='e' * 40)), dict(user=dict(self.author, id=31))]:
            self.api.side_effect = [self.writer, dict(self.pr, **change)]
            merge_pr.merge(dict(repository=self.repo))
        self.assertFalse(any('PUT' in c.args or 'POST' in c.args for c in self.api.call_args_list))

    def test_forks_bots_drafts_and_non_writers_cannot_merge(self):
        for change in [dict(user=dict(self.author, type='Bot')), dict(draft=True),
                       dict(head=dict(self.head, repo=dict(id=19))), dict(base=dict(ref='other', repo=self.repo))]:
            merge_pr.merge(dict(self.event, pull_request=dict(self.pr, **change)))
        merge_pr.merge(dict(self.event, sender=dict(self.author, type='Bot')))
        with patch.dict(merge_pr.os.environ, RELEASE_REPOSITORY_ID='99'):
            merge_pr.merge(self.event)
        self.api.assert_not_called()
        self.api.side_effect = [self.writer, dict(self.writer, permission='read')]
        merge_pr.merge(dict(self.event, sender=dict(login='other', id=12, type='User')))
        self.assertEqual(self.api.call_args_list, [call('collaborators/writer/permission'),
                                                   call('collaborators/other/permission')])

    def test_stale_head_conflict_and_failed_merge_never_dispatch(self):
        for change in [dict(head=dict(self.head, sha='c' * 40)), dict(draft=True), dict(mergeable=False),
                       dict(state='closed'), dict(base=dict(ref='other', repo=self.repo))]:
            self.api.side_effect = [self.writer, dict(self.pr, **change)]
            merge_pr.merge(self.event)
        self.api.side_effect = [self.writer, self.pr, dict(merged=False)]
        with self.assertRaises(RuntimeError):
            merge_pr.merge(self.event)
        self.assertEqual(sum(c.args[0].endswith('/merge') for c in self.api.call_args_list), 1)
        self.assertNotIn('dispatches', [c.args[0] for c in self.api.call_args_list])


class MergeReleaseTests(unittest.TestCase):
    sha, control = 'a' * 40, 'b' * 40

    def setUp(self):
        self.event = {'action': 'main-merged', 'client_payload': {'sha': self.sha}}
        self.merged = dict(merge_commit_sha=self.sha, merged_at='now', base=dict(ref='main', repo=dict(id=42)))
        self.tags = {'v1.2.3': 'c' * 40}
        self.enterContext(patch.dict(release.env, **CONTEXT, GITHUB_EVENT_NAME='repository_dispatch',
                                    GITHUB_REF='refs/heads/main', GITHUB_SHA=self.control, GITHUB_RUN_ATTEMPT='1',
                                    GITHUB_EVENT_PATH='event', INFRA_BASE='d' * 40))
        self.enterContext(patch.object(release.Path, 'read_text', side_effect=lambda: json.dumps(self.event)))
        self.enterContext(patch.object(release, 'remote_tags', side_effect=self.tags.copy))
        self.enterContext(patch.object(release, 'releases', return_value={}))
        self.create = self.enterContext(patch.object(release, 'create_tag', side_effect=self.tags.__setitem__))
        self.output = self.enterContext(patch.object(release, 'output'))
        self.commands = self.enterContext(patch.object(release, 'run', side_effect=self.command))
        self.enterContext(patch('builtins.print'))

    def command(self, *args):
        if args[:2] == ('gh', 'api'):
            self.assertEqual(args[2], f'repos/example/service/commits/{self.sha}/pulls')
            return json.dumps([self.merged])
        if args[:2] == ('git', 'rev-parse'):
            return self.control
        self.assertIn(args[:2], [('git', 'merge-base'), ('git', 'diff')])
        return ''

    def test_automatic_merge_pins_the_merged_sha_even_if_main_moved_and_refuses_replay(self):
        release.prepare()
        self.create.assert_called_once_with('v1.2.4', self.sha)
        self.commands.assert_any_call('git', 'merge-base', '--is-ancestor', self.sha, self.control)
        self.assertEqual(self.output.call_args.kwargs['sha'], self.sha)
        with self.assertRaises(ValueError):
            release.prepare()
        self.create.assert_called_once()

    def test_out_of_order_dispatch_cannot_downgrade_a_reservation_without_a_receipt(self):
        self.tags.update({'v1.10.0': self.control, 'v1.9.9': 'e' * 40})

        def ancestry(*args):
            if args == ('git', 'merge-base', '--is-ancestor', self.control, self.sha):
                raise subprocess.CalledProcessError(1, args)
            return self.command(*args)

        self.commands.side_effect = ancestry
        with self.assertRaises(subprocess.CalledProcessError):
            release.prepare()
        self.create.assert_not_called()
        self.output.assert_not_called()

    def test_existing_version_retry_and_explicit_rollback_do_not_reserve_tags(self):
        self.tags['v1.2.4'] = self.control
        release.env.update(GITHUB_EVENT_NAME='workflow_dispatch')
        for tag, rollback in [('v1.2.4', 'false'), ('v1.2.3', 'true')]:
            self.event = {'inputs': {'tag': tag, 'rollback': rollback}}
            with patch.object(release, 'release_by_tag', return_value={'tag_name': tag}):
                release.prepare()
            self.assertEqual(self.output.call_args.kwargs['sha'], self.tags[tag])
            self.assertEqual(self.output.call_args.kwargs['rollback'], rollback)
        self.assertNotIn(call('git', 'merge-base', '--is-ancestor', self.control, self.tags['v1.2.3']),
                         self.commands.call_args_list)
        self.create.assert_not_called()

    def test_main_push_requires_a_matching_merged_pr_before_creating_a_tag(self):
        self.event = {'created': False, 'deleted': False, 'after': self.sha}
        release.env.update(GITHUB_EVENT_NAME='push', GITHUB_SHA=self.sha)
        match = self.merged
        for bad in [dict(match, merged_at=None), dict(match, merge_commit_sha=self.control),
                    dict(match, base=dict(ref='other', repo=dict(id=42))),
                    dict(match, base=dict(ref='main', repo=dict(id=99)))]:
            self.merged = bad
            with self.assertRaises(ValueError):
                release.prepare()
        self.create.assert_not_called()
        self.merged = match
        release.prepare()
        self.create.assert_called_once_with('v1.2.4', self.sha)

    def test_spoofed_dispatch_and_wrong_branch_cannot_reserve_a_version(self):
        for key, value in [('GITHUB_REF', 'refs/heads/other'), ('GITHUB_EVENT_NAME', 'pull_request_target'),
                           ('GITHUB_RUN_ATTEMPT', '2'), ('GITHUB_REPOSITORY_ID', '99')]:
            with patch.dict(release.env, {key: value}), self.assertRaises(ValueError):
                release.prepare()
        for change in [dict(action='other'), dict(client_payload=dict(sha='../refs'))]:
            with patch.dict(self.event, change), self.assertRaises(ValueError):
                release.prepare()
        self.create.assert_not_called()

    def test_manual_bump_still_uses_dispatch_commit_and_increment(self):
        self.event = {'inputs': {'bump': 'minor'}}
        release.env.update(GITHUB_EVENT_NAME='workflow_dispatch')
        release.prepare()
        self.create.assert_called_once_with('v1.3.0', self.control)


class RecordTests(unittest.TestCase):
    tag, sha = 'v2.3.4', 'a' * 40

    def setUp(self):
        self.tags = {self.tag: self.sha}
        self.body = release.record(self.tag, self.sha, 'web', 'cloud') + '\r\n\r\nNotes'
        self.record = dict(tag_name=self.tag, draft=False, prerelease=False, html_url='release-url', body=self.body)
        self.enterContext(patch.dict(release.env, **CONTEXT, TAG=self.tag, SOURCE_SHA=self.sha,
                                    ROLLBACK='false', PUBLISHED='false', WEB_IMAGE='web', CLOUD_IMAGE='cloud',
                                    PUBLIC_URL='https://example.org', GITHUB_RUN_ID='123'))
        self.enterContext(patch.object(release, 'remote_tags', side_effect=self.tags.copy))
        self.history = self.enterContext(patch.object(release, 'releases', return_value={}))
        self.create = self.enterContext(patch.object(release, 'run'))
        self.api = self.enterContext(patch.object(subprocess, 'run'))
        self.sleep = self.enterContext(patch('time.sleep'))
        self.report = self.enterContext(patch('builtins.print'))

    def response(self, status, **changes):
        body = json.dumps(self.record | changes) if status == 200 else '{}'
        return subprocess.CompletedProcess([], int(status != 200), f'HTTP/2.0 {status} Status\n\n{body}', '')

    def test_delayed_visibility_does_not_repeat_creation_or_depend_on_a_fresh_list(self):
        self.history.return_value = {'v2.3.3': {}}
        self.api.side_effect = [self.response(code) for code in (404, 404, 503, 200, 200)]
        release.finish()
        release.finish()
        self.create.assert_called_once()
        args = self.create.call_args.args
        self.assertEqual(args[:6], ('gh', 'release', 'create', self.tag, '--repo', 'example/service'))
        self.assertEqual(args[-2:], ('--notes-start-tag', 'v2.3.3'))
        self.assertIn('https://git.example.org/example/service/actions/runs/123', args[args.index('--notes') + 1])
        self.assertEqual(self.sleep.call_args_list, [call(t) for t in release.POLICY['readback_delays'][:2]])
        for request in self.api.call_args_list:
            self.assertIn('repos/example/service/releases/tags/' + self.tag, request.args[0])
        self.report.assert_called_with('release-url')

    def test_permanent_absence_is_bounded_even_when_create_timed_out(self):
        self.api.return_value = self.response(404)
        self.create.side_effect = subprocess.TimeoutExpired('gh', 1)
        with self.assertRaisesRegex(RuntimeError, self.tag):
            release.finish()
        self.create.assert_called_once()
        self.assertEqual(self.sleep.call_count, len(release.POLICY['readback_delays']))

    def test_conflict_accepts_only_the_verified_pair_and_does_not_repeat_the_write(self):
        self.api.side_effect = [self.response(404), self.response(200)]
        self.create.side_effect = subprocess.CalledProcessError(1, 'gh')
        release.finish()
        self.create.assert_called_once()
        self.report.assert_called_with('release-url')

    def test_known_release_and_permission_failure_never_create(self):
        self.api.return_value = self.response(403)
        with self.assertRaisesRegex(RuntimeError, '403'):
            release.finish()
        self.sleep.assert_not_called()
        self.history.return_value = {self.tag: self.record}
        self.api.return_value = self.response(404)
        with self.assertRaisesRegex(RuntimeError, self.tag):
            release.finish()
        self.create.assert_not_called()

    def test_provenance_mismatch_is_fatal_without_retry_or_replacement(self):
        for field in (self.sha, 'web', 'cloud'):
            self.api.return_value = self.response(200, body=self.body.replace(field, 'wrong'))
            with self.assertRaisesRegex(ValueError, 'provenance'):
                release.finish()
        for change in (dict(tag_name='v2.3.3'), dict(draft=True), dict(prerelease=True)):
            self.api.return_value = self.response(200, **change)
            with self.assertRaises(ValueError):
                release.finish()
        self.sleep.assert_not_called()
        self.create.assert_not_called()

    def test_newer_tag_blocks_rollout_but_not_recording_a_verified_deployment(self):
        self.api.side_effect = [self.response(code) for code in (404, 404, 200)]
        release.verify_record()
        self.tags['v2.3.5'] = 'b' * 40
        with self.assertRaisesRegex(ValueError, 'Newer stable tag'):
            release.verify_record()
        release.finish()
        self.report.assert_called_with('release-url')
        self.create.assert_called_once()
        self.tags[self.tag] = 'c' * 40
        with self.assertRaisesRegex(ValueError, 'changed release tag'):
            release.finish()

    def test_newer_tag_during_lookup_retry_blocks_rollout_but_not_recording_or_rollback(self):
        self.api.side_effect = [self.response(code) for code in (503, 200, 200, 200)]
        self.sleep.side_effect = lambda _: self.tags.update({'v2.3.5': 'b' * 40})
        with self.assertRaisesRegex(ValueError, 'Newer stable tag'):
            release.verify_record()
        release.finish()
        self.report.assert_called_with('release-url')
        self.create.assert_not_called()
        release.env['ROLLBACK'] = 'true'
        self.assertEqual(release.verify_record()[0], self.record)

    def test_wrong_repository_id_blocks_api_access(self):
        release.env['GITHUB_REPOSITORY_ID'] = '43'
        with self.assertRaisesRegex(ValueError, 'repository'):
            release.finish()
        self.api.assert_not_called()
        self.create.assert_not_called()


class ImageTests(unittest.TestCase):
    tag, sha = 'v0.1.0', 'a' * 40
    package = 'ghcr.io/example/site'
    version = f'{package}:{tag}'
    alias = f'{package}:git-{sha}-{tag}'
    config = 'sha256:' + 'b' * 64
    staging = f'{package}:build-' + 'b' * 64
    digest = 'sha256:' + 'c' * 64

    def setUp(self):
        self.registry = {}
        self.remote_config = self.config
        self.entrypoint = release.POLICY['entrypoints']['web']
        self.enterContext(patch.dict(images.env, **CONTEXT, WEB_PACKAGE='example/site', CLOUD_PACKAGE='example/job',
                                    WEB_PACKAGE_ID='1', CLOUD_PACKAGE_ID='2', TAG=self.tag, SOURCE_SHA=self.sha,
                                    PUBLISHED='false'))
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
                  'org.opencontainers.image.source': 'https://git.example.org/example/service'}
        return dict(os='linux', architecture='amd64', config=dict(Labels=labels, Entrypoint=self.entrypoint))

    def push(self, args, **kwargs):
        self.assertEqual(args[:2], ['docker', 'push'])
        self.assertNotIn(args[2], self.registry)
        self.registry[args[2]] = self.digest

    def run_command(self, *args):
        if args[:2] == ('gh', 'api'):
            return json.dumps(dict(id=1 if args[2].endswith('/site') else 2, visibility='private',
                                   repository=dict(full_name=CONTEXT['GITHUB_REPOSITORY'])))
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

    def test_wrong_owner_or_swapped_package_fails_before_upload(self):
        for wrong in ('other/site', 'example/job', 'example/../site', 'example/unrelated'):
            images.env['WEB_PACKAGE'] = wrong
            with self.assertRaises(ValueError):
                images.process('web', True)
        self.assertEqual(self.registry, {})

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
        self.entrypoint = release.POLICY['entrypoints']['cloud']
        self.registry = dict.fromkeys((self.staging, self.alias), self.digest)
        with self.assertRaisesRegex(ValueError, 'provenance'):
            images.process('web', True)
        self.assertNotIn(self.version, self.registry)
        self.package = 'ghcr.io/example/job'
        images.process('cloud', True)
        self.output.assert_called_with(cloud=f'{self.package}@{self.digest}')


if __name__ == '__main__':
    unittest.main()
