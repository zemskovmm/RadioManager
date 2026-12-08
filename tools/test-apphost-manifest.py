#!/usr/bin/env python3
"""Check the actual Aspire web-only manifest and private environment scrub without starting services."""
import json
import os
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
DOTNET = ROOT / '.local/dotnet/dotnet'
APP = ROOT / 'src/RadioManager.AppHost/bin/Debug/net10.0/RadioManager.AppHost.dll'
PREFIXES = ('RM_HOST_', 'RADIOMANAGER_', 'RadioManager__', 'ASPNETCORE_', 'Google__')
HOOK = '''using System;
using System.Collections;
using System.IO;
public class StartupHook {
    public static void Initialize() {
        Inspect("before"); AppDomain.CurrentDomain.ProcessExit += (_, _) => Inspect("after");
    }
    static void Inspect(string phase) {
        using var output = File.CreateText(Environment.GetEnvironmentVariable("SCRUB_REPORT") + "." + phase);
        foreach (DictionaryEntry item in Environment.GetEnvironmentVariables())
            foreach (var prefix in new[] {"RM_HOST_", "RADIOMANAGER_", "RadioManager__", "ASPNETCORE_", "Google__"})
                if (((string)item.Key).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                    output.WriteLine((string)item.Key); break;
                }
    }
}'''


def main():
    base = ROOT / '.AI' / 'artifacts' / 'apphost'
    subprocess.run(['git', 'check-ignore', '--quiet', str(base)], cwd=ROOT, check=True)
    base.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=base) as tmp:
        work = Path(tmp)
        home = work / ('isolated-' + 'x' * 160)  # Prevent Aspire's auxiliary Unix socket from binding.
        home.mkdir()
        env = {'HOME': str(home), 'PATH': str(DOTNET.parent) + ':' + os.defpath,
               'DOTNET_ROOT': str(DOTNET.parent), 'TMPDIR': tmp, 'DOTNET_CLI_TELEMETRY_OPTOUT': '1',
               'DOTNET_NOLOGO': '1', 'DOTNET_ENVIRONMENT': 'Production',
               'ASPIRE_VERSION_CHECK_DISABLED': 'true', 'ASPIRE_ALLOW_UNSECURED_TRANSPORT': 'true'}
        def run(args):
            return subprocess.run([str(DOTNET), *map(str, args)], cwd=work, env=env, check=True,
                                  timeout=60, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True).stdout
        sdk = json.loads((ROOT / 'global.json').read_text())['sdk']['version']
        refs = max((DOTNET.parent / 'packs/Microsoft.NETCore.App.Ref').glob('*/ref/net10.0'),
                   key=lambda p: tuple(map(int, p.parents[1].name.split('.'))))
        source = work / 'StartupHook.cs'
        source.write_text(HOOK)
        hook = work / 'ScrubHook.dll'
        run([DOTNET.parent / f'sdk/{sdk}/Roslyn/bincore/csc.dll', '-nologo', '-target:library',
             f'-out:{hook}', *[f'-r:{p}' for p in sorted(refs.glob('*.dll'))], source])
        sentinels = {k + 'UNMAPPED': 'must-not-leak' for k in PREFIXES}
        settings = {'STORAGE_ACCOUNT': 'syntheticstorage', 'WORKSPACE': 'synthetic', 'TELEGRAM_BOT_ID': '12345',
                    'TELEGRAM_USERNAME': 'synthetic_bot', 'TELEGRAM_WEBHOOK_SECRET': 'synthetic-hook',
                    'TELEGRAM_USERS': '{"42":"operator"}', 'GOOGLE_CLIENT_ID': 'synthetic-client',
                    'GOOGLE_CLIENT_SECRET': 'synthetic-secret', 'GOOGLE_APPROVED_EMAILS': 'test@example.invalid',
                    'PUBLIC_ORIGIN': 'https://localhost:7443', 'WEB_URL': 'https://localhost:7443',
                    'TLS_CERTIFICATE_PATH': str(work / 'not-a-certificate.pfx'), 'WORKER_ENABLED': 'true',
                    'MODEL_KEY': 'must-not-leak', 'TELEGRAM_TOKEN': 'must-not-leak'}
        env.update({'RM_HOST_' + k: v for k, v in settings.items()})
        env.update(sentinels, DOTNET_STARTUP_HOOKS=str(hook), SCRUB_REPORT=str(work / 'scrub'))
        output = run([APP, '--publisher', 'manifest', '--output-path', work / 'manifest.json'])
        resources = json.loads((work / 'manifest.json').read_text())['resources']
        assert set(resources) == {'web'} and resources['web']['type'] == 'project.v0'
        assert 'Resource ' not in output
        assert set(sentinels) <= set((work / 'scrub.before').read_text().splitlines())
        assert not (work / 'scrub.after').read_text().strip()
        mapped = resources['web']['env']
        assert mapped['RadioManager__StorageMode'] == 'Azure' and mapped['RadioManager__HostingMode'] == 'DirectTls'
        assert mapped['RadioManager__PublicOrigin'] == settings['PUBLIC_ORIGIN']
        for k in ('STORAGE_ACCOUNT', 'WORKSPACE', 'TELEGRAM_BOT_ID', 'TELEGRAM_USERNAME', 'TELEGRAM_USERS', 'TELEGRAM_WEBHOOK_SECRET'):
            assert mapped['RADIOMANAGER_' + k] == settings[k], k
        assert 'must-not-leak' not in mapped.values() and not any(k.startswith('RM_HOST_') for k in mapped)
    print('PASS: web-only Azure Storage manifest, direct TLS, webhook settings and actual process environment scrub.')


if __name__ == '__main__':
    main()
