#!/usr/bin/env python3
"""Qualify Linux Storage/Web SDK tests on an owned loopback-only Azurite.

Run from any directory: python3 tools/test-cloud-container.py [--suite web]
The default platform is ACA's linux/amd64. No host ports, host mounts, production
configuration, shared fixtures, credentials on argv, or cloud writes are used.
"""
import argparse
import base64
import json
import os
from pathlib import Path
import re
import secrets
import signal
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[1]
AZURITE = "mcr.microsoft.com/azure-storage/azurite@sha256:647c63a91102a9d8e8000aab803436e1fc85fbb285e7ce830a82ee5d6661cf37"
LABEL = "radiomanager.container-test"


def require_suite_completion(result, summary):
    output = result.stdout + "\n" + result.stderr
    if re.search(r"^\s*SKIP(?:PED)?\b", output, re.I | re.M) or not re.search(summary, result.stdout, re.M):
        raise RuntimeError("Qualification suite skipped checks or did not report a positive completion count.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--suite", choices=("all", "storage", "web"), default="all")
    parser.add_argument("--platform", choices=("linux/amd64", "linux/arm64"), default="linux/amd64")
    parser.add_argument("--skip-build", action="store_true", help="Use an already-built qualification image for this platform.")
    parser.add_argument("--image", help="Exact sha256 image ID for --skip-build, including a full-suite image used for a Web-only rerun.")
    parser.add_argument("--context", type=Path, default=ROOT,
                        help="Docker build context, optionally a frozen .dockerignore-filtered candidate snapshot.")
    args = parser.parse_args()
    if args.image and (not args.skip_build or not re.fullmatch(r"sha256:[0-9a-f]{64}", args.image)):
        parser.error("--image requires --skip-build and an exact sha256 image ID.")
    context = args.context.resolve()
    if not context.is_dir() or not (context / "Dockerfile").is_file() or not (context / ".dockerignore").is_file():
        parser.error("The build context must contain Dockerfile and .dockerignore.")

    def interrupted(signum, _frame):
        raise RuntimeError(f"Container qualification interrupted by signal {signum}; owned cleanup will run.")

    signal.signal(signal.SIGINT, interrupted)
    signal.signal(signal.SIGTERM, interrupted)
    target = "qualification-web" if args.suite == "web" else "qualification"
    image = args.image or ("radiomanager-" + target + ":" + args.platform.replace("/", "-"))
    token = "radiomanager-container-" + secrets.token_hex(8)
    key = base64.b64encode(secrets.token_bytes(32)).decode("ascii")
    connection = ";".join(["DefaultEndpointsProtocol=http", "AccountName=radiotest", "AccountKey=" + key]
        + [f"{kind}Endpoint=http://127.0.0.1:{port}/radiotest"
           for kind, port in (("Blob", 10000), ("Queue", 10001), ("Table", 10002))])
    private = (connection, "radiotest:" + key, key)

    def safe(text):
        for value in private:
            text = text.replace(value, "[fixture credential suppressed]")
        return text

    def command(*argv, env=None, timeout=180, check=True, show=False):
        try:
            result = subprocess.run(argv, cwd=ROOT, env=env, text=True, capture_output=True, timeout=timeout)
        except subprocess.TimeoutExpired as error:
            # Timeout exceptions can contain command output; never render them raw.
            raise RuntimeError("Container qualification command timed out; owned cleanup will run.") from None
        if show or (check and result.returncode):
            for output in (result.stdout, result.stderr):
                if output:
                    print(safe(output), end="" if output.endswith("\n") else "\n", flush=True)
        if check and result.returncode:
            raise RuntimeError(f"Container qualification command exited {result.returncode}.")
        return result

    def inspect(kind, ident):
        return json.loads(command("docker", kind, "inspect", ident).stdout)[0]

    def owned(kind, ident):
        info = inspect(kind, ident)
        labels = info["Config"].get("Labels", {}) if kind == "container" else info.get("Labels", {})
        if info["Id"] != ident or labels.get(LABEL) != token:
            raise RuntimeError("Refusing to use/remove a resource whose exact identity or ownership changed.")
        return info

    def recover_owned(kind, name):
        # An interrupt can arrive after Docker created a resource but before its
        # returned ID was assigned. Recover only this random exact name + label.
        result = command("docker", kind, "inspect", name, check=False)
        if result.returncode:
            if "No such" in result.stderr:
                return None
            raise RuntimeError("Unable to verify interrupted resource creation.")
        info = json.loads(result.stdout)[0]
        labels = info["Config"].get("Labels", {}) if kind == "container" else info.get("Labels", {})
        if labels.get(LABEL) != token:
            raise RuntimeError("Refusing to adopt a resource without this run's exact ownership label.")
        return info["Id"]

    def remove_container(ident):
        owned("container", ident)
        command("docker", "container", "rm", "--force", ident)
        remaining = command("docker", "container", "ls", "--all", "--quiet", "--filter", "id=" + ident).stdout.strip()
        if remaining:
            raise RuntimeError("Owned container remains after cleanup.")

    if not args.skip_build:
        print("Building locked Linux qualification target: " + args.platform, flush=True)
        command("docker", "build", "--platform", args.platform, "--target", target, "--tag", image,
                "--progress", "plain", str(context), timeout=1800, show=True)
    image_info = inspect("image", image)
    if image_info["Os"] + "/" + image_info["Architecture"] != args.platform:
        raise RuntimeError("Qualification image platform mismatch.")
    if image_info["Config"].get("User") in (None, "", "0", "root"):
        raise RuntimeError("Qualification image must run non-root.")
    # Resolve the mutable local tag once; subsequent use binds the exact image ID.
    image_id = image_info["Id"]
    print("Qualification image: " + image_id + " (" + args.platform + ", user "
          + image_info["Config"]["User"] + ")", flush=True)
    network = fixture = runner = None
    cleanup_errors = []
    try:
        network = command("docker", "network", "create", "--internal", "--label", LABEL + "=" + token, token).stdout.strip()
        net = owned("network", network)
        if not net["Internal"]:
            raise RuntimeError("Fixture network must block external egress.")
        fixture_env = os.environ.copy()
        fixture_env["AZURITE_ACCOUNTS"] = "radiotest:" + key
        fixture = command("docker", "run", "--detach", "--name", token + "-azurite", "--label", LABEL + "=" + token,
            "--network", network, "--user", "1000:1000", "--read-only", "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges", "--tmpfs", "/data:rw,nosuid,nodev,size=256m,mode=1777",
            "--env", "AZURITE_ACCOUNTS", AZURITE, "azurite", "--location", "/data",
            "--blobHost", "127.0.0.1", "--queueHost", "127.0.0.1", "--tableHost", "127.0.0.1",
            "--skipApiVersionCheck", "--silent", env=fixture_env).stdout.strip()
        fixture_info = owned("container", fixture)
        if fixture_info["HostConfig"].get("PortBindings") or fixture_info["HostConfig"]["NetworkMode"] != network:
            raise RuntimeError("Fixture must have no published ports and use only its owned network.")
        runner_env = os.environ.copy()
        runner_env["RADIOMANAGER_TEST_STORAGE"] = connection
        runner = command("docker", "run", "--detach", "--platform", args.platform, "--name", token + "-runner", "--label", LABEL + "=" + token,
            "--network", "container:" + fixture, "--read-only", "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges", "--tmpfs", "/tmp:rw,nosuid,nodev,size=256m,mode=1777",
            "--env", "RADIOMANAGER_TEST_STORAGE", "--entrypoint", "/bin/sleep", image_id, "infinity",
            env=runner_env).stdout.strip()
        runner_info = owned("container", runner)
        if runner_info["HostConfig"]["NetworkMode"] != "container:" + fixture or runner_info["HostConfig"].get("PortBindings"):
            raise RuntimeError("Runner must share the exact fixture network namespace without published ports.")
        fixture_ns = command("docker", "exec", fixture, "readlink", "/proc/self/ns/net").stdout.strip()
        runner_ns = command("docker", "exec", runner, "readlink", "/proc/self/ns/net").stdout.strip()
        if not fixture_ns.startswith("net:[") or fixture_ns != runner_ns:
            raise RuntimeError("Fixture/runner loopback network namespace identity mismatch.")
        command("docker", "exec", runner, "/bin/bash", "-c",
            "for i in {1..100}; do if (exec 3<>/dev/tcp/127.0.0.1/10000) 2>/dev/null "
            "&& (exec 3<>/dev/tcp/127.0.0.1/10001) 2>/dev/null "
            "&& (exec 3<>/dev/tcp/127.0.0.1/10002) 2>/dev/null; then exit 0; fi; sleep .2; done; exit 1", timeout=30)
        print("Verified exact shared loopback namespace, internal network, non-root runner and no published ports.", flush=True)
        command("docker", "exec", runner, "dotnet", "--version", show=True)
        if args.suite in ("all", "storage"):
            print("Running actual Linux Storage.Tests (all suites).", flush=True)
            result = command("docker", "exec", runner, "dotnet", "tests/RadioManager.Storage.Tests/bin/Release/net10.0/RadioManager.Storage.Tests.dll",
                    timeout=1800, show=True)
            require_suite_completion(result, r"^[1-9]\d* real Azure Storage checks passed \(all\)\.$")
        if args.suite in ("all", "web"):
            print("Running actual Linux Web.Tests --cloud.", flush=True)
            result = command("docker", "exec", runner, "dotnet", "tests/RadioManager.Web.Tests/bin/Release/net10.0/RadioManager.Web.Tests.dll", "--cloud",
                    timeout=600, show=True)
            require_suite_completion(result, r"^PASS: [1-9]\d* cloud-host checks;")
        print("Linux qualification suites passed: " + args.suite, flush=True)
    finally:
        # Finish exact-owner cleanup even if a second interrupt arrives.
        signal.signal(signal.SIGINT, signal.SIG_IGN)
        signal.signal(signal.SIGTERM, signal.SIG_IGN)
        # Each cleanup is independent so one failure cannot strand the other owners.
        for ident, name in ((runner, token + "-runner"), (fixture, token + "-azurite")):
            try:
                ident = ident or recover_owned("container", name)
                if ident:
                    remove_container(ident)
            except Exception as error:
                cleanup_errors.append(safe(str(error)))
        try:
            network = network or recover_owned("network", token)
            if network:
                owned("network", network)
                command("docker", "network", "rm", network)
                if command("docker", "network", "ls", "--quiet", "--filter", "id=" + network).stdout.strip():
                    raise RuntimeError("Owned network remains after cleanup.")
        except Exception as error:
            cleanup_errors.append(safe(str(error)))
        if cleanup_errors:
            raise RuntimeError("Owned cleanup verification failed: " + "; ".join(cleanup_errors))
        print("Verified absence of owned fixture, runner and network.", flush=True)


if __name__ == "__main__":
    try:
        main()
    except (RuntimeError, OSError, ValueError) as error:
        print(str(error), file=sys.stderr)
        sys.exit(1)
