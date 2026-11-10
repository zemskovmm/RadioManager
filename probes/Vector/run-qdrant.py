#!/usr/bin/env python3
"""Run only a supplied official Qdrant binary, with disposable loopback state."""
import os, pathlib, socket, subprocess, sys, tempfile, time, urllib.request

if len(sys.argv) != 3:
    sys.exit('Usage: python3 probes/Vector/run-qdrant.py /absolute/path/to/qdrant /absolute/path/to/dotnet')
binary, dotnet = (str(pathlib.Path(p).resolve(strict=True)) for p in sys.argv[1:])
root = pathlib.Path(__file__).resolve().parents[2]
probe = root / 'probes/Vector/bin/Debug/net10.0/Vector.dll'
for port in (16333, 16334):
    with socket.socket() as s:
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        try: s.bind(('127.0.0.1', port))
        except OSError: sys.exit(f'Loopback port {port} is unavailable; no service started.')
with tempfile.TemporaryDirectory(prefix='radio-qdrant-') as directory:
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith('QDRANT__')}
    env.update(QDRANT__SERVICE__HOST='127.0.0.1', QDRANT__SERVICE__HTTP_PORT='16333',
               QDRANT__SERVICE__GRPC_PORT='16334', QDRANT__CLUSTER__ENABLED='false',
               QDRANT__TELEMETRY_DISABLED='true')
    def start():
        p = subprocess.Popen([binary], cwd=directory, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(100):
            if p.poll() is not None: raise RuntimeError('Qdrant exited before becoming ready')
            try:
                with urllib.request.urlopen('http://127.0.0.1:16333/readyz', timeout=1) as r:
                    if r.status == 200: return p
            except OSError: time.sleep(.1)
        p.terminate(); p.wait(timeout=10)
        raise RuntimeError('Qdrant readiness timeout')
    def stop(p):
        p.terminate()
        try: p.wait(timeout=10)
        except subprocess.TimeoutExpired: p.kill(); p.wait()
    for iteration in range(2):
        server = start()
        try: subprocess.run([dotnet, str(probe), 'qdrant'], check=True, timeout=60)
        finally: stop(server)
    print('PASS Qdrant service stopped and recreated using disposable storage')
