#!/usr/bin/env python3
"""Offline MySQL + managed-file recovery. No application/service startup."""
import hashlib
import json
import os
from pathlib import Path
import re
import signal
import stat
import subprocess
import sys

class RecoveryError(Exception):
    pass

def require(condition):
    if not condition:
        raise RecoveryError()

def regular_path(path, directory=False):
    # Inspect every component; resolving first would hide symbolic links.
    require(path.is_absolute() and path == Path(os.path.abspath(path)))
    for part in [*reversed(path.parents), path]:
        require(not part.is_symlink())
    mode = path.stat().st_mode
    require(stat.S_ISDIR(mode) if directory else stat.S_ISREG(mode))

def private_directory(path):
    regular_path(path.parent, True)
    path.mkdir(mode=0o700)  # Never reuse or overwrite any existing path.

def digest(path):
    regular_path(path)
    h = hashlib.sha256()
    size = 0
    with path.open('rb') as f:
        while block := f.read(1024 * 1024):
            h.update(block)
            size += len(block)
    return {'Length': size, 'Sha256': h.hexdigest()}

def write_private(path, data):
    with path.open('xb') as f:
        f.write(data)
        f.flush()
        os.fsync(f.fileno())

def check_file(path, expected):
    require(isinstance(expected, dict) and set(expected) == {'Length', 'Sha256'})
    require(type(expected['Length']) is int and expected['Length'] >= 0)
    require(isinstance(expected['Sha256'], str) and re.fullmatch('[0-9a-f]{64}', expected['Sha256']))
    require(digest(path) == expected)

class Recovery:
    def __init__(self):
        require(os.name == 'posix')
        require(os.environ.get('RM_RECOVERY_OFFLINE') == 'all-writers-stopped')
        self.database = os.environ['RM_RECOVERY_DATABASE']
        require(re.fullmatch('[A-Za-z][A-Za-z0-9_]{0,63}', self.database))
        require(self.database.lower() not in {'mysql', 'sys', 'performance_schema', 'information_schema'})
        self.config = Path(os.environ['RM_RECOVERY_CLIENT_CONFIG'])
        regular_path(self.config)
        require(self.config.stat().st_uid == os.getuid() and self.config.stat().st_mode & 0o077 == 0)
        # Only connection settings are accepted: export filters or init-command in
        # an option file could silently omit records or mutate the source.
        allowed = {'user', 'password', 'host', 'port', 'socket', 'protocol', 'ssl-mode',
                   'ssl-ca', 'ssl-capath', 'ssl-cert', 'ssl-key', 'ssl-crl', 'ssl-crlpath',
                   'tls-version', 'ssl-cipher', 'tls-ciphersuites', 'get-server-public-key',
                   'server-public-key-path'}
        section_seen = False
        keys = set()
        for line in self.config.read_text().splitlines():
            line = line.strip()
            if not line or line.startswith(('#', ';')):
                continue
            if line == '[client]':
                require(not section_seen)
                section_seen = True
                continue
            # No continuation lines or includes: MySQL and a generic INI parser
            # can interpret their section/option boundaries differently.
            match = re.fullmatch(r'([a-z][a-z0-9-]*)\s*=.*', line)
            require(section_seen and match is not None)
            key = match.group(1)
            require(key in allowed and key not in keys)
            keys.add(key)
        require(section_seen and 'user' in keys)
        self.bin = Path(os.environ['RM_RECOVERY_MYSQL_BIN'])
        regular_path(self.bin, True)
        for name in ['mysql', 'mysqldump']:
            regular_path(self.bin / name)
        self.artifact = Path(os.environ['RM_RECOVERY_ARTIFACT'])
        self.attachments = Path(os.environ['RM_RECOVERY_ATTACHMENTS'])
        require(all(p.is_absolute() and p == Path(os.path.abspath(p)) for p in [self.artifact, self.attachments]))
        # Prevent either output from being nested in the other or the source store.
        require(self.artifact != self.attachments and self.artifact not in self.attachments.parents and self.attachments not in self.artifact.parents)
        self.env = {k: v for k, v in os.environ.items() if not k.startswith(('MYSQL', 'RM_RECOVERY_'))}
        self.env['MYSQL_TEST_LOGIN_FILE'] = '/dev/null'

    def client(self, name, options, input=None, output=None):
        # First option suppresses implicit config; login-path loading is explicitly disabled.
        command = [str(self.bin / name), '--defaults-file=' + str(self.config), '--no-login-paths', *options, self.database]
        with subprocess.Popen(command, stdin=subprocess.PIPE if input is not None else subprocess.DEVNULL,
                              stdout=output or subprocess.PIPE, stderr=subprocess.DEVNULL, env=self.env) as p:
            try:
                if hasattr(input, 'read'):
                    import shutil
                    shutil.copyfileobj(input, p.stdin, 1024 * 1024)
                    p.stdin.close()
                    p.stdin = None
                    result, _ = p.communicate()
                else:
                    result, _ = p.communicate(input)
                require(p.returncode == 0)
                return result
            except BaseException:
                p.kill()
                p.wait()
                raise

    def query(self, sql):
        return self.client('mysql', ['--batch', '--raw', '--skip-column-names', '--binary-mode'], sql.encode()).decode().strip()

    def quiet(self):
        # All sessions, including non-application writers, must be quiescent. This check
        # is a point-in-time diagnostic, not a lock or a replacement for shutdown.
        require(self.query('SELECT COUNT(*) FROM information_schema.innodb_trx;') == '0')
        require(self.query("SELECT @@GLOBAL.event_scheduler;") != 'ON')

    def references(self):
        rows = self.query('SELECT REPLACE(LOWER(Id),\'-\',\'\'),ByteLength,LOWER(Sha256) FROM TopicAttachments ORDER BY Id;')
        files = {}
        for row in rows.splitlines():
            identifier, length, sha = row.split('\t')
            require(re.fullmatch('[0-9a-f]{32}', identifier) and re.fullmatch('[0-9a-f]{64}', sha))
            name = identifier + '.blob'
            require(name not in files and int(length) >= 0)
            files[name] = {'Length': int(length), 'Sha256': sha}
        return files

    def backup(self):
        regular_path(self.attachments, True)
        self.quiet()
        references = self.references()
        private_directory(self.artifact)
        private_directory(self.artifact / 'files')
        with (self.artifact / 'database.sql').open('xb') as output:
            self.client('mysqldump', ['--single-transaction', '--quick', '--routines', '--events', '--triggers',
                        '--hex-blob', '--no-tablespaces', '--set-gtid-purged=OFF', '--skip-add-locks',
                        '--skip-comments', '--skip-dump-date', '--default-character-set=utf8mb4'], output=output)
            output.flush()
            os.fsync(output.fileno())
        for name, expected in references.items():
            source = self.attachments / name
            check_file(source, expected)
            with source.open('rb') as src, (self.artifact / 'files' / name).open('xb') as dst:
                import shutil
                shutil.copyfileobj(src, dst, 1024 * 1024)
                dst.flush()
                os.fsync(dst.fileno())
            check_file(self.artifact / 'files' / name, expected)
            check_file(source, expected)
        self.quiet()
        require(self.references() == references)
        manifest = {'Format': 1, 'SchemaDefaults': self.query('SELECT DEFAULT_CHARACTER_SET_NAME,DEFAULT_COLLATION_NAME FROM information_schema.schemata WHERE schema_name=DATABASE();'), 'Database': digest(self.artifact / 'database.sql'), 'Files': references}
        write_private(self.artifact / 'manifest.json', json.dumps(manifest, sort_keys=True).encode())
        # Last publication step: interrupted/failed directories have no completion marker.
        write_private(self.artifact / 'COMPLETE', digest(self.artifact / 'manifest.json')['Sha256'].encode())

    def verify(self):
        regular_path(self.artifact, True)
        require(set(p.name for p in self.artifact.iterdir()) == {'database.sql', 'files', 'manifest.json', 'COMPLETE'})
        regular_path(self.artifact / 'files', True)
        regular_path(self.artifact / 'COMPLETE')
        require((self.artifact / 'COMPLETE').read_bytes() == digest(self.artifact / 'manifest.json')['Sha256'].encode())
        def unique_pairs(pairs):
            result = {}
            for key, value in pairs:
                require(key not in result)
                result[key] = value
            return result
        manifest = json.loads((self.artifact / 'manifest.json').read_bytes(), object_pairs_hook=unique_pairs)
        require(set(manifest) == {'Format', 'SchemaDefaults', 'Database', 'Files'} and type(manifest['Format']) is int and manifest['Format'] == 1)
        require(isinstance(manifest['SchemaDefaults'], str) and re.fullmatch(r'[A-Za-z0-9_]+\t[A-Za-z0-9_]+', manifest['SchemaDefaults']))
        require(isinstance(manifest['Files'], dict))
        check_file(self.artifact / 'database.sql', manifest['Database'])
        require(set(p.name for p in (self.artifact / 'files').iterdir()) == set(manifest['Files']))
        for name, expected in manifest['Files'].items():
            require(re.fullmatch(r'[0-9a-f]{32}\.blob', name))
            check_file(self.artifact / 'files' / name, expected)
        return manifest

    def restore(self):
        require(os.environ.get('RM_RECOVERY_RESTORE') == 'empty-disposable-target')
        manifest = self.verify()  # Validate everything before touching any target.
        self.quiet()
        counts = self.query('SELECT (SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE()) + '
                            '(SELECT COUNT(*) FROM information_schema.routines WHERE routine_schema=DATABASE()) + '
                            '(SELECT COUNT(*) FROM information_schema.events WHERE event_schema=DATABASE());')
        require(counts == '0')
        require(self.query('SELECT DEFAULT_CHARACTER_SET_NAME,DEFAULT_COLLATION_NAME FROM information_schema.schemata WHERE schema_name=DATABASE();') == manifest['SchemaDefaults'])
        private_directory(self.attachments)
        # Failed imports leave this explicitly selected disposable DB for operator inspection.
        # We deliberately never DROP, clean, or overwrite an existing target.
        for name, expected in manifest['Files'].items():
            import shutil
            with (self.artifact / 'files' / name).open('rb') as src, (self.attachments / name).open('xb') as dst:
                shutil.copyfileobj(src, dst, 1024 * 1024)
                dst.flush()
                os.fsync(dst.fileno())
            check_file(self.attachments / name, expected)
        with (self.artifact / 'database.sql').open('rb') as sql:
            self.client('mysql', ['--binary-mode', '--local-infile=0', '--default-character-set=utf8mb4'], input=sql)
        require(self.references() == manifest['Files'])
        for name, expected in manifest['Files'].items():
            check_file(self.attachments / name, expected)

def main():
    os.umask(0o077)
    signal.signal(signal.SIGTERM, lambda *_: (_ for _ in ()).throw(KeyboardInterrupt()))
    try:
        require(len(sys.argv) == 2 and sys.argv[1] in {'backup', 'verify', 'restore'})
        recovery = Recovery()
        getattr(recovery, sys.argv[1])()
        print('Recovery operation completed. Keep application hosts stopped until operator review.')
        return 0
    except (Exception, KeyboardInterrupt):
        # Provider errors, SQL, file contents and private settings must not escape.
        print('Recovery operation failed or was interrupted; targets may be incomplete. Keep hosts stopped. Check private configuration, prerequisites and artifact integrity.', file=sys.stderr)
        return 1

if __name__ == '__main__':
    sys.exit(main())
