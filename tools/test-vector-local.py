#!/usr/bin/env python3
"""Disposable real Qdrant + existing disposable-MySQL integration harness. No downloads."""
import os
import pathlib
import socket
import subprocess
import sys
import tempfile
import time
import urllib.request

root = pathlib.Path(__file__).resolve().parents[1]
binary = pathlib.Path(os.environ['QDRANT_BINARY']).resolve(strict=True)
for port in (16343, 16344):
    with socket.socket() as s:
        # Match server reuse semantics: completed fixture connections can remain in TIME_WAIT.
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        try:
            s.bind(('127.0.0.1', port))
        except OSError:
            sys.exit(f'Loopback port {port} unavailable; no services started.')
with tempfile.TemporaryDirectory(prefix='rm-vector-qdrant-') as directory:
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith('QDRANT__')}
    env.update(QDRANT__SERVICE__HOST='127.0.0.1', QDRANT__SERVICE__HTTP_PORT='16343',
               QDRANT__SERVICE__GRPC_PORT='16344', QDRANT__CLUSTER__ENABLED='false',
               QDRANT__TELEMETRY_DISABLED='true')
    process = subprocess.Popen([str(binary)], cwd=directory, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        for _ in range(100):
            if process.poll() is not None:
                raise RuntimeError('Qdrant exited before readiness')
            try:
                with urllib.request.urlopen('http://127.0.0.1:16343/readyz', timeout=1) as response:
                    if response.status == 200:
                        break
            except OSError:
                time.sleep(.1)
        else:
            raise RuntimeError('Qdrant readiness deadline exceeded')
        env.update(RADIOMANAGER_TEST_QDRANT='http://127.0.0.1:16343')
        if os.environ.get('RADIOMANAGER_TEST_CONSOLE') != '1':
            env['RADIOMANAGER_VECTOR_ONLY'] = '1'
        subprocess.run(['bash', str(root / 'tools/test-backend-mysql.sh')], cwd=root, env=env, check=True, timeout=600)
    finally:
        process.terminate()
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()
