#!/usr/bin/env python3
"""Read-only Foundry discovery. Prints selected model metadata, never credentials/hosts."""
import argparse
import json
from pathlib import Path
import urllib.error
import urllib.parse
import urllib.request

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--config', required=True, help='Private JSON with endpoint and key')
args = parser.parse_args()
try:
    config = json.loads(Path(args.config).read_text())
    endpoint = config['endpoint'].rstrip('/')
    parsed = urllib.parse.urlsplit(endpoint)
    if parsed.scheme != 'https' or not parsed.hostname.endswith('.services.ai.azure.com') or parsed.query or parsed.fragment:
        raise ValueError('Expected an HTTPS Foundry project endpoint')
    origin = f'{parsed.scheme}://{parsed.netloc}'
    routes = [('project deployments', endpoint + '/deployments?api-version=v1'),
              ('resource model catalog', origin + '/openai/v1/models')]
    for label, url in routes:
        request = urllib.request.Request(url, headers={'api-key': config['key']})
        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                data = json.load(response)
            items = data.get('value', data.get('data', []))
            print(f'{label}: HTTP 200; {len(items)} entries')
            if label == 'project deployments':
                for item in items:
                    # Explicit allowlist; do not print raw provider responses.
                    print(json.dumps({k: item[k] for k in ('name', 'modelName', 'modelVersion', 'capabilities') if k in item}))
                if data.get('nextLink'):
                    print('WARNING: pagination present; only first page inspected')
        except urllib.error.HTTPError as error:
            print(f'{label}: HTTP {error.code}; details suppressed')
except Exception as error:
    print(f'Discovery failed: {type(error).__name__}; details suppressed')
    raise SystemExit(1)
