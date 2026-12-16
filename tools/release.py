"""Trusted release policy. Run from a full checkout of the original main."""
import json
import os
import re
import subprocess
import sys
import time
from pathlib import Path


POLICY = json.loads((Path(__file__).resolve().parents[1] / '.github/release-policy.json').read_text())
TIMEOUTS = POLICY['timeouts']
STABLE = re.compile(r'v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)')
DIGEST = re.compile(r'sha256:[0-9a-f]{64}')
env = os.environ


def repository():
    expected = env['RELEASE_REPOSITORY_ID']
    if not expected.isdecimal() or env['GITHUB_REPOSITORY_ID'] != expected:
        raise ValueError('Original repository required')
    return env['GITHUB_REPOSITORY']


def source_url():
    return env['GITHUB_SERVER_URL'] + '/' + repository()


def run(*args):
    return subprocess.check_output(args, text=True, timeout=TIMEOUTS['command']).strip()


def output(**values):
    with open(env['GITHUB_OUTPUT'], 'a') as out:
        for key, value in values.items():
            if '\n' in value or '\r' in value:
                raise ValueError('Unsafe output')
            print(f'{key}={value}', file=out)


def version(tag):
    match = STABLE.fullmatch(tag)
    if not match:
        raise ValueError('Expected vMAJOR.MINOR.PATCH with canonical numeric components')
    return tuple(map(int, match.groups()))


def next_tag(tags, bump):
    index = ('major', 'minor', 'patch').index(bump)
    latest = max((version(t) for t in tags if STABLE.fullmatch(t)), default=None)
    if latest is None:
        initial = POLICY['initial_version']
        version(initial)
        return initial
    parts = [*latest[:index], latest[index] + 1] + [0] * (2 - index)
    return 'v' + '.'.join(map(str, parts))


def remote_tags():
    # Prefer the peeled commit of an annotated tag to its tag object.
    refs = {}
    for line in run('git', 'ls-remote', '--tags', source_url() + '.git', 'v*').splitlines():
        oid, name = line.split('\t')
        refs[name.removeprefix('refs/tags/')] = oid
    return {t: refs.get(t + '^{}', oid) for t, oid in refs.items() if STABLE.fullmatch(t)}


def check_target(tags, tag, sha, allow_older):
    number = version(tag)
    if tags.get(tag) != sha or not re.fullmatch('[0-9a-f]{40}', sha):
        raise ValueError('Missing or changed release tag')
    if not allow_older and number < max(map(version, tags)):
        raise ValueError('Newer stable tag exists. Use explicit rollback for a successful older release.')


def releases():
    pages = json.loads(run('gh', 'api', '--paginate', '--slurp', f'repos/{repository()}/releases?per_page=100'))
    return {r['tag_name']: r for page in pages for r in page
            if STABLE.fullmatch(r['tag_name']) and not r['draft'] and not r['prerelease']}


def release_by_tag(tag, *, required):
    version(tag)
    endpoint = f'repos/{repository()}/releases/tags/{tag}'
    for delay in [0, *POLICY['readback_delays']]:
        if delay:
            print(f'Retrying GitHub Release lookup for {tag} in {delay}s', flush=True)
            time.sleep(delay)
        try:
            response = subprocess.run(['gh', 'api', '--include', endpoint], text=True,
                                      capture_output=True, timeout=TIMEOUTS['readback'])
        except subprocess.TimeoutExpired:
            reason = 'request timeout'
            continue
        headers, _, body = response.stdout.partition('\n\n')
        status = re.match(r'HTTP/\S+ (\d{3})\b', headers)
        if not status:
            raise RuntimeError(f'No valid GitHub response for Release {tag}')
        code = int(status[1])
        if code == 200 and not response.returncode:
            item = json.loads(body)
            if item['tag_name'] != tag or item['draft'] or item['prerelease'] or not item['html_url']:
                raise ValueError(f'Expected a published stable Release for {tag}')
            return item
        if code == 404 and not required:
            return None
        reason = f'HTTP {code}'
        if code != 404 and not 500 <= code < 600:
            raise RuntimeError(f'GitHub Release lookup failed for {tag}: {reason}')
    raise RuntimeError(f'Could not verify GitHub Release {tag} after bounded retries ({reason}). '
                       'Inspect this tag and retry the same version; do not bump.')


def create_tag(tag, sha):
    # Git database API: annotated object, then create-only ref (never PATCH/force).
    api = ('gh', 'api', '-X', 'POST')
    oid = run(*api, f'repos/{repository()}/git/tags', '-f', 'tag=' + tag, '-f', 'message=Release ' + tag,
              '-f', 'object=' + sha, '-f', 'type=commit', '--jq', '.sha')
    if tag in remote_tags():
        raise ValueError(f'Tag collision: {tag} already exists')
    try:
        run(*api, f'repos/{repository()}/git/refs', '-f', 'ref=refs/tags/' + tag, '-f', 'sha=' + oid)
    except subprocess.CalledProcessError:
        raise RuntimeError(f'Could not create {tag}; check for a collision or tag restrictions. Never move it.') from None


def merged_commit(event, sha):
    # GITHUB_TOKEN merges do not trigger a push workflow. The handoff names
    # the actual merge, which can differ from main by the time it is handled.
    if env['GITHUB_EVENT_NAME'] == 'repository_dispatch' and event.get('action') == 'main-merged':
        sha = event['client_payload']['sha']
    elif not (env['GITHUB_EVENT_NAME'] == 'push' and event.get('after') == sha
              and not event.get('created') and not event.get('deleted')):
        raise ValueError('Expected a main merge')
    if not re.fullmatch('[0-9a-f]{40}', sha):
        raise ValueError('Invalid merge commit')
    pulls = json.loads(run('gh', 'api', f'repos/{repository()}/commits/{sha}/pulls'))
    if not any(pr['merged_at'] and pr['merge_commit_sha'] == sha and pr['base']['ref'] == 'main'
               and str(pr['base']['repo']['id']) == env['GITHUB_REPOSITORY_ID'] for pr in pulls):
        raise ValueError('No matching merged pull request into main')
    return sha


def prepare():
    event = json.loads(Path(env['GITHUB_EVENT_PATH']).read_text())
    inputs = event.get('inputs') or {}
    ref, sha = env['GITHUB_REF'], env['GITHUB_SHA']
    tags = remote_tags()
    main = ref == 'refs/heads/main'
    manual = env['GITHUB_EVENT_NAME'] == 'workflow_dispatch' and main
    retry = manual and 'tag' in inputs
    rollback = retry and inputs.get('rollback') == 'true'
    if retry:
        tag = inputs['tag']
        version(tag)
        sha = tags.get(tag, '')
    elif main:
        if env['GITHUB_RUN_ATTEMPT'] != '1':
            raise ValueError('Use Deploy Existing Version instead of minting a second tag on rerun')
        if not manual:
            sha = merged_commit(event, sha)
            if sha in tags.values():
                raise ValueError('Merge already tagged; use Deploy Existing Version')
        tag = next_tag(tags, inputs['bump'] if manual else 'patch')
    elif env['GITHUB_EVENT_NAME'] == 'push' and ref.startswith('refs/tags/') and event['created']:
        tag = ref.removeprefix('refs/tags/')
    else:
        raise ValueError('Expected a new version tag, dispatch or merged PR on main')
    version(tag)
    control = run('git', 'rev-parse', 'HEAD')
    if not re.fullmatch('[0-9a-f]{40}', sha):
        raise ValueError('Expected an existing commit for this tag')
    run('git', 'merge-base', '--is-ancestor', sha, control)
    baseline = env['INFRA_BASE']
    if not re.fullmatch('[0-9a-f]{40}', baseline):
        raise ValueError('Set INFRA_BASE after administrative infrastructure review')
    run('git', 'merge-base', '--is-ancestor', baseline, control)
    if run('git', 'diff', '--name-only', baseline, sha, '--', 'infra', ':(exclude)infra/README.md'):
        raise ValueError('Infrastructure changed: review and apply separately before updating INFRA_BASE')
    published = releases()
    if retry or not main:
        existing = release_by_tag(tag, required=rollback or tag in published)
        if existing:
            published[tag] = existing
    if published and not rollback:
        previous = max(published, key=version)
        if version(previous) > version(tag) or previous not in tags:
            raise ValueError('Cannot supersede a newer or unresolvable release')
        run('git', 'merge-base', '--is-ancestor', tags[previous], sha)
    if main and not retry:
        # A newer merge may already be live even if recording its Release failed.
        if tags:
            run('git', 'merge-base', '--is-ancestor', tags[max(tags, key=version)], sha)
        create_tag(tag, sha)
        tags = remote_tags()
    check_target(tags, tag, sha, rollback)
    print(f'{tag} -> {sha}; release tooling {control}; rollback={rollback}')
    output(tag=tag, sha=sha, control=control, rollback=str(rollback).lower(),
           published=str(tag in published).lower())


def record(tag, sha, web, cloud):
    return f'Version: `{tag}`\n\nCommit: `{sha}`\n\nWeb: `{web}`\n\nCloud: `{cloud}`'


def verify_record(*, deployed=False, required=False):
    tag, sha = env['TAG'], env['SOURCE_SHA']
    rollback = env['ROLLBACK'] == 'true'
    # A newer queued tag must not prevent recording an already verified rollout.
    allow_older = rollback or deployed
    check_target(remote_tags(), tag, sha, allow_older)
    item = release_by_tag(tag, required=required or rollback or env['PUBLISHED'] == 'true')
    # The tag binding or deployment floor can change during lookup retries.
    check_target(remote_tags(), tag, sha, allow_older)
    metadata = record(tag, sha, env['WEB_IMAGE'], env['CLOUD_IMAGE'])
    if item and not (item['body'] or '').replace('\r\n', '\n').startswith(metadata + '\n'):
        raise ValueError('Release provenance differs; refusing to replace the published pair')
    return item, metadata


def finish():
    tag = env['TAG']
    item, metadata = verify_record(deployed=True)
    if item:
        print(item['html_url'])
        return
    # History supplies the notes baseline, never proof that a write succeeded.
    known = releases()
    if tag not in known:
        notes = (metadata + f"\n\n[Website]({env['PUBLIC_URL']}) · "
                 f"[Actions run]({source_url()}/actions/runs/{env['GITHUB_RUN_ID']})\n")
        args = ['gh', 'release', 'create', tag, '--repo', repository(), '--verify-tag', '--title', tag,
                '--notes', notes, '--generate-notes']
        previous = max((t for t in known if version(t) < version(tag)), key=version, default=None)
        if previous:
            args.extend(['--notes-start-tag', previous])
        try:
            run(*args)
        except subprocess.SubprocessError:
            # A timeout or conflict may follow a committed write. Never replay it here.
            print(f'Create did not confirm {tag}; checking GitHub directly', flush=True)
    item, _ = verify_record(deployed=True, required=True)
    print(item['html_url'])


if __name__ == '__main__':
    {'prepare': prepare, 'finish': finish, 'verify': verify_record}[sys.argv[1]]()
