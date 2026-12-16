"""Image-only ACA rollout. `check` exercises the same read-only verification against live state."""
import json
import re
import subprocess
import sys
import time

from release import DIGEST, POLICY, TIMEOUTS, env, run


def resources():
    targets = {'web': env['WEB_APP'], 'work': env['WORK_JOB'], 'reconcile': env['RECONCILE_JOB']}
    if env.get('BACKUP_JOB'):
        targets['backup'] = env['BACKUP_JOB']
    if len(set(targets.values())) != len(targets):
        raise ValueError('Each Azure target must have a distinct name')
    for key, name in targets.items():
        if not re.fullmatch(r'[a-z][a-z0-9-]*[a-z0-9]', name) or '--' in name:
            raise ValueError(f'Unexpected resource name for {key}')
    return targets


def get(key, name, revision=None):
    kind = 'containerApps' if key == 'web' else 'jobs'
    path = (f"/subscriptions/{env['AZURE_SUBSCRIPTION_ID']}/resourceGroups/{env['AZURE_RESOURCE_GROUP']}"
            f'/providers/Microsoft.App/{kind}/{name}')
    if revision:
        path += '/revisions/' + revision
    # Do not retrieve secret values, application env values, log streams or user content.
    query = ('{name:name,state:properties.provisioningState,latest:properties.latestRevisionName,'
             'ready:properties.latestReadyRevisionName,active:properties.active,weight:properties.trafficWeight,'
             'health:properties.healthState,running:properties.runningState,images:properties.template.containers[].image,'
             'config:{identity:identity.userAssignedIdentities,environment:properties.environmentId,'
             'mode:properties.configuration.activeRevisionsMode,ingress:properties.configuration.ingress,'
             'scale:properties.template.scale,trigger:properties.configuration.triggerType,'
             'schedule:properties.configuration.scheduleTriggerConfig,event:properties.configuration.eventTriggerConfig,'
             'secretNames:properties.configuration.secrets[].name,containers:properties.template.containers[].'
             '{name:name,command:command,args:args,resources:resources,variables:env[].{name:name,ref:secretRef}}}}')
    return json.loads(run('az', 'rest', '--method', 'get', '--url',
                          path + '?api-version=' + POLICY['azure_api_version'],
                          '--query', query, '--output', 'json', '--only-show-errors'))


def validate(key, state, image):
    target = 'web' if key == 'web' else 'cloud'
    base = env['REGISTRY'] + '/' + env[target.upper() + '_PACKAGE'] + '@'
    for ref in (image, *state['images']):
        if not ref.startswith(base) or not DIGEST.fullmatch(ref[len(base):]):
            raise ValueError(f'{key}: expected a private package reference by digest')
    config = state['config']
    command = POLICY['entrypoints'][target] + ([] if key == 'web' else [key])
    if [(c['name'], c['command']) for c in config['containers']] != [(key, command)]:
        raise ValueError(f'{key}: unexpected container layout')
    if key == 'web':
        ingress = config['ingress']
        if (config['mode'] != 'Single' or ingress['allowInsecure'] or not ingress['external']
                or 'https://' + ingress['fqdn'] != env['PUBLIC_URL']):
            raise ValueError('Unexpected public origin or ingress; review infrastructure first')
    elif config['trigger'] != POLICY['job_triggers'][key]:
        raise ValueError(f'{key}: unexpected job trigger')


def redirects():
    checks = POLICY['redirects']
    if ('/' not in checks or len(set(checks.values())) < 2
            or any(not re.fullmatch(r'/(?:[A-Za-z0-9_-]+/)*[A-Za-z0-9_-]*', path)
                   for path in (*checks, *checks.values()))):
        raise ValueError('Require public and protected same-origin redirect checks')
    return checks


def smoke():
    origin = env['PUBLIC_URL']
    for path, target in redirects().items():
        result = run('curl', '--silent', '--show-error', '--max-time', str(TIMEOUTS['https']), '--proto', '=https',
                     '--output', '/dev/null', '--write-out', '%{http_code} %{redirect_url}', origin + path)
        if result.split('?', 1)[0] != '302 ' + origin + target:
            raise RuntimeError(f'HTTPS {path}: expected same-origin 302 to {target}')
    print('HTTPS: public reader and protected sign-in redirects verified')


def ready(app, revision, image):
    return (app['state'] == 'Succeeded' and app['latest'] == app['ready'] == revision['name']
            and app['images'] == revision['images'] == [image] and revision['active']
            and revision['state'] == 'Provisioned' and revision['health'] == 'Healthy'
            and revision['running'] in ('Running', 'RunningAtMaxScale')
            and revision['weight'] == 100)


def verify(targets, before, images):
    # Warm the app before reading readiness. Azure can return the previous ready name during rollout.
    deadline = time.monotonic() + TIMEOUTS['rollout']
    previous = before['web']
    while time.monotonic() < deadline:
        try:
            smoke()
            app = get('web', targets['web'])
            revision = get('web', targets['web'], app['latest'])
            if previous['images'] != [images['web']] and previous['latest'] == app['latest']:
                raise RuntimeError('Still waiting for a new Web revision')
            if not ready(app, revision, images['web']):
                raise RuntimeError(f"{app['latest']}: waiting for the expected Healthy revision at 100%")
            for key, name in targets.items():
                current = app if key == 'web' else get(key, name)
                if current['images'] != [images[key]] or current['state'] != 'Succeeded':
                    raise RuntimeError(f'{name}: waiting for the expected digest and provisioning')
                if current['config'] != before[key]['config']:
                    raise ValueError(f'{name}: non-image configuration drift; inspect before recovery')
            smoke()
            print(f"{app['latest']} Healthy, 100% traffic; all configured digests verified")
            return
        except (RuntimeError, subprocess.SubprocessError) as error:
            print(f'Retrying: {error}', flush=True)
            time.sleep(TIMEOUTS['poll_interval'])
    raise RuntimeError('Timed out waiting for rollout and HTTPS smoke checks')


def rollout(deploy):
    redirects()
    targets = resources()
    before = {key: get(key, name) for key, name in targets.items()}
    images = {key: env['WEB_IMAGE' if key == 'web' else 'CLOUD_IMAGE'] for key in targets}
    for key, current in before.items():
        validate(key, current, images[key])
    if not deploy:
        return verify(targets, before, images)
    updates = set()
    for key, current in before.items():
        matches = current['images'] == [images[key]]
        if current['state'] not in ('Succeeded', 'Failed', 'Canceled'):
            # Let verification wait for a matching rollout; never overwrite one in progress.
            if not matches:
                raise RuntimeError(f'{targets[key]}: provisioning not complete; retry after it settles')
        elif (not matches or current['state'] != 'Succeeded'
              or (key == 'web' and current['latest'] != current['ready'])):
            updates.add(key)
    # Persist recovery evidence before the first write, including the serving revision on a partial retry.
    serving = get('web', targets['web'], before['web']['ready'])
    with open(env['GITHUB_STEP_SUMMARY'], 'a') as summary:
        print('### Before rollout', file=summary)
        for key, name in targets.items():
            print(f"- {name}: `{before[key]['images'][0]}` → `{images[key]}`", file=summary)
        print(f"- Ready revision: `{serving['name']}` — `{serving['images'][0]}`", file=summary)
    stage = 'preflight'
    try:
        for key, name in targets.items():
            stage = name
            if key not in updates:
                print(f'{name}: already configured, verifying without another update')
                continue
            current = get(key, name)
            if any(current[k] != before[key][k] for k in ('images', 'config', 'latest', 'state')):
                raise RuntimeError(f'{name}: concurrent change, stopping')
            cmd = ['az', 'containerapp']
            if key != 'web':
                cmd.append('job')
            cmd.extend(['update', '--subscription', env['AZURE_SUBSCRIPTION_ID'],
                        '--resource-group', env['AZURE_RESOURCE_GROUP'], '--name', name,
                        '--container-name', key, '--image', images[key], '--no-wait', '--only-show-errors', '-o', 'none'])
            if key == 'web':
                cmd.extend(['--revision-suffix', f"r-{env['GITHUB_RUN_ID']}-{env['GITHUB_RUN_ATTEMPT']}"])
            print(f'Updating {name} to {images[key]}', flush=True)
            run(*cmd)
        stage = 'provisioning, configuration, traffic and HTTPS'
        verify(targets, before, images)
    except Exception:
        print(f'::error::Failed at {stage}. Rollout may be partial. See Before rollout and infra/README.md.')
        for key, name in targets.items():
            try:
                current = get(key, name)
                print(name, current['state'], current['images'], current['ready'])
            except Exception:
                print(name, 'state unknown')
        raise


if __name__ == '__main__':
    rollout({'check': False, 'deploy': True}[sys.argv[1]])
