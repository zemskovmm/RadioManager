"""Trusted release policy. Run from a full checkout of the original main."""
import json
import os
import re
import subprocess
import sys
from pathlib import Path


REPO = 'zemskovmm/RadioManager'
URL = f'https://github.com/{REPO}'
STABLE = re.compile(r'v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)')
DIGEST = re.compile(r'sha256:[0-9a-f]{64}')
env = os.environ


def run(*args):
    return subprocess.check_output(args, text=True, timeout=120).strip()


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
        return 'v0.1.0'
    parts = [*latest[:index], latest[index] + 1] + [0] * (2 - index)
    return 'v' + '.'.join(map(str, parts))


def remote_tags():
    # Prefer the peeled commit of an annotated tag to its tag object.
    refs = {}
    for line in run('git', 'ls-remote', '--tags', URL + '.git', 'v*').splitlines():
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
    pages = json.loads(run('gh', 'api', '--paginate', '--slurp', f'repos/{REPO}/releases?per_page=100'))
    return {r['tag_name']: r for page in pages for r in page
            if STABLE.fullmatch(r['tag_name']) and not r['draft'] and not r['prerelease']}


def create_tag(tag, sha):
    # Git database API: annotated object, then create-only ref (never PATCH/force).
    api = ('gh', 'api', '-X', 'POST')
    oid = run(*api, f'repos/{REPO}/git/tags', '-f', 'tag=' + tag, '-f', 'message=Release ' + tag,
              '-f', 'object=' + sha, '-f', 'type=commit', '--jq', '.sha')
    if tag in remote_tags():
        raise ValueError(f'Tag collision: {tag} already exists')
    try:
        run(*api, f'repos/{REPO}/git/refs', '-f', 'ref=refs/tags/' + tag, '-f', 'sha=' + oid)
    except subprocess.CalledProcessError:
        raise RuntimeError(f'Could not create {tag}; check for a collision or tag restrictions. Never move it.') from None


def prepare():
    if env['GITHUB_REPOSITORY'] != REPO:
        raise ValueError('Original repository required')
    event = json.loads(Path(env['GITHUB_EVENT_PATH']).read_text())
    inputs = event.get('inputs') or {}
    ref, sha = env['GITHUB_REF'], env['GITHUB_SHA']
    tags = remote_tags()
    manual = env['GITHUB_EVENT_NAME'] == 'workflow_dispatch' and ref == 'refs/heads/main'
    retry = manual and 'tag' in inputs
    rollback = retry and inputs.get('rollback') == 'true'
    if retry:
        tag = inputs['tag']
        version(tag)
        sha = tags.get(tag, '')
    elif manual:
        if env['GITHUB_RUN_ATTEMPT'] != '1':
            raise ValueError('Use Deploy Existing Version instead of minting a second tag on rerun')
        tag = next_tag(tags, inputs['bump'])
    elif env['GITHUB_EVENT_NAME'] == 'push' and ref.startswith('refs/tags/') and event['created']:
        tag = ref.removeprefix('refs/tags/')
    else:
        raise ValueError('Expected a new version tag or dispatch on main')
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
    if rollback and tag not in published:
        raise ValueError('Rollback requires a successful GitHub Release')
    if published and not rollback:
        previous = max(published, key=version)
        if version(previous) > version(tag) or previous not in tags:
            raise ValueError('Cannot supersede a newer or unresolvable release')
        run('git', 'merge-base', '--is-ancestor', tags[previous], sha)
    if manual and not retry:
        create_tag(tag, sha)
        tags = remote_tags()
    check_target(tags, tag, sha, rollback)
    print(f'{tag} -> {sha}; release tooling {control}; rollback={rollback}')
    output(tag=tag, sha=sha, control=control, rollback=str(rollback).lower(),
           published=str(tag in published).lower())


def record(tag, sha, web, cloud):
    return f'Version: `{tag}`\n\nCommit: `{sha}`\n\nWeb: `{web}`\n\nCloud: `{cloud}`'


def verify_record(*, deployed=False):
    tag, sha = env['TAG'], env['SOURCE_SHA']
    rollback = env['ROLLBACK'] == 'true'
    # A newer queued tag must not prevent recording an already verified rollout.
    check_target(remote_tags(), tag, sha, allow_older=rollback or deployed)
    known = releases()
    metadata = record(tag, sha, env['WEB_IMAGE'], env['CLOUD_IMAGE'])
    if tag in known:
        if not known[tag]['body'].replace('\r\n', '\n').startswith(metadata + '\n'):
            raise ValueError('Release provenance differs; refusing to replace the published pair')
    elif rollback or env['PUBLISHED'] == 'true':
        raise ValueError('Expected successful Release is missing')
    return known, metadata


def finish():
    tag = env['TAG']
    known, metadata = verify_record(deployed=True)
    if tag not in known:
        notes = (metadata + f"\n\n[Website]({env['PUBLIC_URL']}) · "
                 f"[Actions run]({URL}/actions/runs/{env['GITHUB_RUN_ID']})\n")
        args = ['gh', 'release', 'create', tag, '--repo', REPO, '--verify-tag', '--title', tag,
                '--notes', notes, '--generate-notes']
        if known:
            args.extend(['--notes-start-tag', max(known, key=version)])
        run(*args)
        known, _ = verify_record(deployed=True)
    print(known[tag]['html_url'])


if __name__ == '__main__':
    {'prepare': prepare, 'finish': finish, 'verify': verify_record}[sys.argv[1]]()
