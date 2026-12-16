"""Resolve existing manifests first; never replace a version to retry a deployment."""
import json
import re
import subprocess
import sys

from release import DIGEST, POLICY, TIMEOUTS, env, output, repository, run, source_url, version


def inspect(ref, field, optional=False):
    result = subprocess.run(['docker', 'buildx', 'imagetools', 'inspect', ref, '--format',
                             '{{json .' + field + '}}'], capture_output=True, text=True, timeout=TIMEOUTS['inspect'])
    if result.returncode:
        # Authentication, rate limit, DNS and other errors are NOT proof of absence.
        if optional and result.stderr.strip() == f'ERROR: {ref}: not found':
            return None
        raise RuntimeError(f'Cannot inspect {ref}: {result.stderr.strip()}')
    return json.loads(result.stdout)


def build_tag(config):
    if not DIGEST.fullmatch(config):
        raise ValueError('Invalid image config digest')
    return 'build-' + config.removeprefix('sha256:')


def resolve(package, tag, target, *, local_config=None):
    ref = f'{package}:{tag}'
    manifest = inspect(ref, 'Manifest', optional=True)
    if manifest is None:
        return None
    digest = manifest['digest']
    if not DIGEST.fullmatch(digest):
        raise ValueError(f'Invalid registry digest for {ref}')
    pinned = f'{package}@{digest}'
    image = inspect(pinned, 'Image')
    labels = image['config'].get('Labels') or {}
    if (image['os'] + '/' + image['architecture'] != env['IMAGE_PLATFORM']
            or image['config'].get('Entrypoint') != POLICY['entrypoints'][target]
            or labels.get('org.opencontainers.image.revision') != env['SOURCE_SHA']
            or labels.get('org.opencontainers.image.version') != env['TAG']
            or labels.get('org.opencontainers.image.source') != source_url()):
        raise ValueError(f'Unexpected image provenance: {ref}')
    manifest = json.loads(run('docker', 'buildx', 'imagetools', 'inspect', pinned, '--raw'))
    config = manifest['config']['digest']
    if local_config is not None:
        if config != local_config:
            raise ValueError('Registry config differs from the built image')
    else:
        # A release alias alone cannot prove that the upload matched the local build.
        staged = inspect(f'{package}:{build_tag(config)}', 'Manifest', optional=True)
        if not staged or staged['digest'] != digest:
            raise ValueError(f'Missing or conflicting build evidence for {ref}')
    return digest


def process(target, publish):
    path, tag, sha = env[target.upper() + '_PACKAGE'], env['TAG'], env['SOURCE_SHA']
    version(tag)
    repo = repository()
    owner = repo.split('/')[0].lower()
    if (not re.fullmatch(re.escape(owner) + r'/[a-z0-9]+(?:[._-][a-z0-9]+)*', path)
            or env['WEB_PACKAGE'] == env['CLOUD_PACKAGE'] or not re.fullmatch('[0-9a-f]{40}', sha)):
        raise ValueError('Unexpected package or source')
    name = path.split('/')[1]
    data = json.loads(run('gh', 'api', f'users/{owner}/packages/container/{name}'))
    if (data['visibility'] != 'private' or data['repository']['full_name'] != repo
            or str(data['id']) != env[target.upper() + '_PACKAGE_ID']):
        raise ValueError('Expected existing private package linked to the original repository')
    package = env['REGISTRY'] + '/' + path
    # One commit can legitimately have more than one release with different OCI version labels.
    alias = f'git-{sha}-{tag}'
    stable = resolve(package, tag, target)
    source = resolve(package, alias, target)
    if stable and source and stable != source:
        raise ValueError(f'Conflicting {target} manifests')
    if env['PUBLISHED'] == 'true' and not (stable and source):
        raise ValueError('Missing published artifact; never rebuild a successful release')
    if not publish:
        output(**{target: 'reuse' if stable or source else 'build'})
        return
    digest = stable or source
    if not digest:
        # Quarantine the upload until its manifest matches this run's local image ID.
        local = path + ':candidate'
        config = run('docker', 'image', 'inspect', local, '--format', '{{.Id}}')
        staging = build_tag(config)
        digest = resolve(package, staging, target, local_config=config)
        if not digest:
            ref = f'{package}:{staging}'
            run('docker', 'tag', local, ref)
            subprocess.run(['docker', 'push', ref], check=True, timeout=TIMEOUTS['push'])
            digest = resolve(package, staging, target, local_config=config)
            if not digest:
                raise RuntimeError(f'Cannot verify pushed {target} image')
    for missing, existing in ((alias, source), (tag, stable)):
        if existing:
            continue
        if resolve(package, missing, target) is not None:
            raise ValueError(f'Concurrent image publication: {package}:{missing}')
        run('docker', 'buildx', 'imagetools', 'create', '--prefer-index=false',
            '--tag', f'{package}:{missing}', f'{package}@{digest}')
        if resolve(package, missing, target) != digest:
            raise ValueError(f'Incorrect digest for {package}:{missing}')
    print(f'{tag}: {package}@{digest}')
    output(**{target: f'{package}@{digest}'})


if __name__ == '__main__':
    for component in ('web', 'cloud'):
        process(component, {'plan': False, 'publish': True}[sys.argv[1]])
