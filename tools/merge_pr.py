"""Merge only trusted same-repository PRs. Runs from the base branch, never from a PR checkout."""
import json
import os
import re
import subprocess
import sys
import time
from pathlib import Path


def api(path, *args):
    body = subprocess.check_output(['gh', 'api', f'repos/{os.environ["GITHUB_REPOSITORY"]}/{path}', *args],
                                   text=True, timeout=30)
    return json.loads(body) if body.strip() else None


def trusted(pr, repo_id):
    return (pr.get('draft') is False and (pr.get('user') or {}).get('type') == 'User'
            and pr['base']['ref'] == 'main' and pr['base']['repo']['id'] == repo_id
            and (pr['head']['repo'] or {}).get('id') == repo_id)


def candidates(repo_id):
    # Keep only GitHub identities, not titles, branch names or other PR text.
    pages = api('pulls?state=open&base=main&per_page=100', '--paginate', '--slurp')
    return [dict(number=pr['number'], head=dict(sha=pr['head']['sha']),
                 user={key: pr['user'][key] for key in ('id', 'login', 'type')})
            for page in pages for pr in page if pr['state'] == 'open' and trusted(pr, repo_id)]


def matches(current, pr, repo_id):
    return (trusted(current, repo_id) and current['number'] == pr['number']
            and current['user']['id'] == pr['user']['id'] and current['head']['sha'] == pr['head']['sha'])


def recovered_sha(current, pr, repo_id):
    # GitHub's built-in Actions identity, not the commit's user-controlled author.
    bot = current.get('merged_by') or {}
    if (current['state'] != 'closed' or current.get('merged') is not True or not matches(current, pr, repo_id)
            or bot.get('type') != 'Bot' or bot.get('login') != 'github-actions[bot]' or bot.get('id') != 41898282):
        return None
    sha = current.get('merge_commit_sha')
    if not isinstance(sha, str) or not re.fullmatch('[0-9a-f]{40}', sha):
        raise RuntimeError('Invalid merge commit; no release requested')
    commit = api('commits/' + sha)
    parents = commit['parents']
    if commit['sha'] != sha or len(parents) != 2 or parents[1]['sha'] != pr['head']['sha']:
        raise RuntimeError('Merge does not bind the expected PR head; no release requested')
    return sha


def dispatch(path, sha):
    print(f'Merged {path} at {sha}; requesting release', flush=True)
    # The built-in token suppresses push runs, but not repository_dispatch.
    api('dispatches', '-X', 'POST', '-f', 'event_type=main-merged', '-f', 'client_payload[sha]=' + sha)


def merge(event, *, list_only=False):
    repo = event['repository']
    if (repo['fork'] is not False
            or str(repo['id']) != os.environ['GITHUB_REPOSITORY_ID']
            or str(repo['id']) != os.environ['RELEASE_REPOSITORY_ID']):
        return
    if os.environ['GITHUB_EVENT_NAME'] == 'schedule':
        if repo['default_branch'] != 'main' or os.environ['GITHUB_REF'] != 'refs/heads/main':
            return
        if list_only:
            pulls = candidates(repo['id'])
            with open(os.environ['GITHUB_OUTPUT'], 'a') as out:
                print('pulls=' + json.dumps(pulls), file=out)
            return
        pr = json.loads(os.environ['SCHEDULED_PR'])
        sender = dict(id=int(os.environ['GITHUB_ACTOR_ID']), login=os.environ['GITHUB_ACTOR'])
    elif os.environ['GITHUB_EVENT_NAME'] == 'pull_request_target' and not list_only:
        pr, sender = event['pull_request'], event['sender']
        if (pr['state'] != 'open' or not trusted(pr, repo['id']) or sender['type'] != 'User'
                or pr['number'] != event['number']):
            return
    else:
        return

    path = f"pulls/{pr['number']}"
    head = pr['head']['sha']
    if pr['user']['type'] != 'User' or not re.fullmatch('[0-9a-f]{40}', head):
        return
    for delay in (0, 1, 2, 4, 8):
        if delay:
            time.sleep(delay)
        # Neither the author nor the event actor can retain a stale grant across a wait.
        for user in {pr['user']['id']: pr['user'], sender['id']: sender}.values():
            access = api(f"collaborators/{user['login']}/permission")
            if (access['user']['id'] != user['id'] or access['user']['type'] != 'User'
                    or access['permission'] not in ('admin', 'write', 'maintain')):
                print('Not a current writer; leaving the PR open')
                return
        current = api(path)
        if current['state'] == 'closed' and int(os.environ['GITHUB_RUN_ATTEMPT']) > 1:
            sha = recovered_sha(current, pr, repo['id'])
            if sha:
                dispatch(path, sha)
            return
        if current['state'] != 'open' or not matches(current, pr, repo['id']):
            print('PR has changed or closed; skipping stale event')
            return
        if current['mergeable'] is not None:
            break
    else:
        raise RuntimeError('GitHub did not finish computing mergeability')
    if current['mergeable'] is not True:
        print('Resolve merge conflicts first')
        return
    if current.get('mergeable_state') == 'blocked':
        print('Waiting for branch requirements; the scheduled check will retry')
        return

    try:
        result = api(path + '/merge', '-X', 'PUT', '-f', 'sha=' + head, '-f', 'merge_method=merge')
    except (subprocess.SubprocessError, json.JSONDecodeError):
        # A lost response can follow a committed merge. Read back; never repeat the PUT.
        sha = recovered_sha(api(path), pr, repo['id'])
        if not sha:
            raise
    else:
        if not result or result.get('merged') is not True or not re.fullmatch('[0-9a-f]{40}', result.get('sha') or ''):
            raise RuntimeError('No confirmed merge; no release requested')
        sha = result['sha']
    dispatch(path, sha)


if __name__ == '__main__':
    merge(json.loads(Path(os.environ['GITHUB_EVENT_PATH']).read_text()), list_only=sys.argv[1:] == ['--list'])
