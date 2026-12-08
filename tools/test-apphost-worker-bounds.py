#!/usr/bin/env python3
"""Production AppHost manifest regression; synthetic settings, no child services.

Requires the pinned SDK, restored packages and existing referenced-project build
outputs. Builds only AppHost (--no-restore, BuildProjectReferences=false). No
credentials, databases, TLS certificates, containers or network access required.
Raw manifests, process output and environment-name-only scrub evidence are kept
in --evidence-dir, or a temporary directory beneath TMPDIR when omitted.
"""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
PROJECT = "src/RadioManager.AppHost/RadioManager.AppHost.csproj"
APPHOST = ROOT / "src/RadioManager.AppHost/bin/Debug/net10.0/RadioManager.AppHost.dll"
BOUNDS = ("BATCH_SIZE", "CONCURRENCY", "DISPATCH_SECONDS")
PREFIXES = ("RM_HOST_", "RADIOMANAGER_", "RadioManager__", "Google__", "ASPNETCORE_")
SENTINELS = {prefix + "SCRUB_SENTINEL": "synthetic-unmapped-poison" for prefix in PREFIXES}
SENTINELS.update({"RADIOMANAGER_" + key: "synthetic-direct-poison" for key in BOUNDS})
SENTINELS.update({
    # Legacy image flags can be left on with partial settings. Neither form
    # should be validated or forwarded, even when the preparation worker runs.
    "RM_HOST_IMAGE_ENABLED": "true",
    "RM_HOST_IMAGE_KEY": "synthetic-unmapped-poison",
    "RADIOMANAGER_IMAGE_ENABLED": "true",
    "RADIOMANAGER_IMAGE_ENDPOINT": "synthetic-direct-poison",
})

# Observe the real process before Main and on exit, without changing its services
# or configuration. Compile against the installed SDK reference pack, no project
# or new package. Recording names only avoids making this a credential logger.
HOOK = r"""
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
public class StartupHook
{
    public static void Initialize()
    {
        var path = Environment.GetEnvironmentVariable("APPHOST_SCRUB_REPORT")
            ?? throw new InvalidOperationException("Missing test report path.");
        Save(path + ".before");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Save(path + ".after");
    }
    private static void Save(string path)
    {
        var names = new List<string>();
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            foreach (var prefix in new[] { "RM_HOST_", "RADIOMANAGER_", "RadioManager__", "Google__", "ASPNETCORE_" })
                if (((string)entry.Key).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                { names.Add((string)entry.Key); break; }
        names.Sort(StringComparer.Ordinal);
        File.WriteAllLines(path, names);
    }
}
"""


def run(command, env, directory, log):
    result = subprocess.run(command, cwd=directory, env=env, text=True,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=60)
    log.write_text("COMMAND: " + " ".join(map(str, command)) + "\n" + result.stdout)
    if result.returncode:
        raise RuntimeError(f"exit {result.returncode}: {log}\n{result.stdout}")
    return result.stdout


def check(condition, message, failures):
    if not condition:
        failures.append(message)


def verify(dotnet, env, directory):
    sdk = json.loads((ROOT / "global.json").read_text())["sdk"]["version"]
    run([str(dotnet), "build", PROJECT, "--no-restore", "-p:BuildProjectReferences=false",
         "--disable-build-servers"], env, ROOT, directory / "build.txt")
    reference_directories = list((dotnet.parent / "packs/Microsoft.NETCore.App.Ref").glob("*/ref/net10.0"))
    if not reference_directories:
        raise RuntimeError("Installed net10.0 SDK reference pack required; no packages installed.")
    references = max(reference_directories, key=lambda path: tuple(map(int, path.parents[1].name.split("."))))
    source = directory / "StartupHook.cs"
    source.write_text(HOOK)
    hook = directory / "ScrubHook.dll"
    run([str(dotnet), str(dotnet.parent / f"sdk/{sdk}/Roslyn/bincore/csc.dll"),
         "-nologo", "-target:library", "-nullable:enable", "-warnaserror+", f"-out:{hook}",
         *[f"-r:{path}" for path in sorted(references.glob("*.dll"))], str(source)],
        env, directory, directory / "compile-hook.txt")
    cases = [
        ("bounded-pilot", dict(zip(BOUNDS, ("1", "1", "7"))), True),
        ("distinct-values", dict(zip(BOUNDS, ("3", "2", "17"))), True),
        ("mixed-empty-missing", {"BATCH_SIZE": "4", "CONCURRENCY": ""}, True),
        ("all-missing", {}, True),
        ("all-empty", dict.fromkeys(BOUNDS, ""), True),
        ("worker-disabled", dict(zip(BOUNDS, ("1", "1", "7"))), False),
    ]
    failures = []
    for name, bounds, enabled in cases:
        case = directory / name
        case.mkdir()
        # Aspire 13.6.4 attempts an auxiliary Unix socket even in manifest mode.
        # An isolated, deliberately overlong HOME fails socket-path validation
        # before bind/listen. Keep this expected framework diagnostic in the log.
        # No production config or service-registration override is introduced.
        home = case / ("isolated-home-" + "x" * 160)
        home.mkdir()
        settings = {
            "RM_HOST_MYSQL": "Server=database.invalid;Database=synthetic;User ID=synthetic;Password=synthetic-only;",
            "RM_HOST_ATTACHMENTS": str(case),
            "RM_HOST_DATA_PROTECTION_KEYS": str(case),
            "RM_HOST_GOOGLE_CLIENT_ID": "synthetic-client",
            "RM_HOST_GOOGLE_CLIENT_SECRET": "synthetic-secret",
            "RM_HOST_GOOGLE_APPROVED_EMAILS": "operator@example.invalid",
            "RM_HOST_PUBLIC_ORIGIN": "https://localhost:7443",
            "RM_HOST_WEB_URL": "https://localhost:7443",
            "RM_HOST_TLS_CERTIFICATE_PATH": str(case / "not-a-certificate.pfx"),
            "RM_HOST_WORKER_ENABLED": str(enabled).lower(),
            "RM_HOST_TELEGRAM_ENABLED": "true",
            # Even an installation retaining the old intake switches needs no inference for Telegram.
            "RM_HOST_TELEGRAM_IMAGE_ENABLED": "true",
            "RM_HOST_TELEGRAM_VOICE_ENABLED": "true",
            "RM_HOST_VECTOR_MODEL": "synthetic-vector-model",
            "RM_HOST_TELEGRAM_TOKEN": "synthetic-telegram-token",
            "RM_HOST_TELEGRAM_USERS": "12345",
            **SENTINELS,
            **{"RM_HOST_" + key: value for key, value in bounds.items()},
        }
        if enabled:
            settings.update(RM_HOST_MODEL_ENDPOINT="https://model.invalid/", RM_HOST_MODEL_KEY="synthetic-model-key",
                            RM_HOST_MODEL_DEPLOYMENT="synthetic-model")
        child_env = {**env, **settings, "HOME": str(home), "DOTNET_ENVIRONMENT": "Production",
                     "ASPIRE_VERSION_CHECK_DISABLED": "true", "ASPIRE_ALLOW_UNSECURED_TRANSPORT": "true",
                     "DOTNET_STARTUP_HOOKS": str(hook), "APPHOST_SCRUB_REPORT": str(case / "scrub")}
        output = run([str(dotnet), str(APPHOST), "--publisher", "manifest", "--output-path",
                      str(case / "manifest.json")], child_env, case, case / "process.txt")
        resources = json.loads((case / "manifest.json").read_text())["resources"]
        before = set((case / "scrub.before").read_text().splitlines())
        after = (case / "scrub.after").read_text().splitlines()
        start = len(failures)
        check(set(SENTINELS) <= before, f"{name}: startup hook did not observe input sentinels", failures)
        check(not after, f"{name}: private environment names survived scrub: {after}", failures)
        expected_resources = {"web", "telegram"} | ({"worker"} if enabled else set())
        check(set(resources) == expected_resources, f"{name}: unexpected resource set {set(resources)}", failures)
        check("exceeds the" in output and "limit on this platform" in output,
              f"{name}: expected pre-bind Unix socket path rejection absent; review {case / 'process.txt'}", failures)
        check("Resource " not in output, f"{name}: unexpected runtime resource notification", failures)
        for resource, configuration in resources.items():
            actual = configuration.get("env", {})
            expected_origin = settings["RM_HOST_PUBLIC_ORIGIN"] if resource in ("web", "telegram") else None
            check(actual.get("RadioManager__PublicOrigin") == expected_origin,
                  f"{name}/{resource}: wrong presenter origin", failures)
            check(not any(k.upper().startswith(("RADIOMANAGER_IMAGE_", "RADIOMANAGER_TELEGRAM_IMAGE_")) for k in actual),
                  f"{name}/{resource}: retired image settings mapped", failures)
            if resource == "telegram":
                check(not any(k.startswith(("RADIOMANAGER_MODEL_", "RADIOMANAGER_VOICE_", "RADIOMANAGER_VECTOR_")) for k in actual),
                      f"{name}/telegram: submission intake received inference settings", failures)
            check(configuration.get("type") == "project.v0", f"{name}/{resource}: not a project", failures)
            for key in BOUNDS:
                mapped = "RADIOMANAGER_" + key
                expected = bounds.get(key) if resource == "worker" else None
                if expected:
                    check(actual.get(mapped) == expected,
                          f"{name}/{resource}: {mapped} expected {expected!r}, got {actual.get(mapped)!r}", failures)
                else:
                    check(mapped not in actual, f"{name}/{resource}: unexpected {mapped}", failures)
            check(not any(key.upper().startswith("RM_HOST_") for key in actual),
                  f"{name}/{resource}: raw AppHost input mapped", failures)
            check(not any(value == "synthetic-unmapped-poison" or value == "synthetic-direct-poison"
                          for value in actual.values()), f"{name}/{resource}: direct setting leaked", failures)
        print(f"{'PASS' if len(failures) == start else 'FAIL'} {name}: manifest mappings + actual environment scrub")
    summary = {"cases": len(cases), "failures": failures}
    (directory / "result.json").write_text(json.dumps(summary, indent=2) + "\n")
    for failure in failures:
        print("  " + failure)
    print(f"{len(cases)} cases; {len(failures)} failure(s). Evidence: {directory}")
    return 1 if failures else 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--evidence-dir", type=Path, help="new directory for synthetic raw evidence")
    args = parser.parse_args()
    local = ROOT / ".local/dotnet/dotnet"
    executable = str(local) if local.is_file() else shutil.which("dotnet")
    if not executable:
        parser.error("Pinned .NET SDK required; this test never installs dependencies.")
    dotnet = Path(executable).resolve()
    # Do not forward the operator's environment or credentials into the AppHost.
    env = {"HOME": str(Path.home()), "PATH": str(dotnet.parent) + os.pathsep + os.defpath,
           "DOTNET_ROOT": str(dotnet.parent), "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
           "DOTNET_SKIP_FIRST_TIME_EXPERIENCE": "1", "DOTNET_NOLOGO": "1",
           "MSBUILDDISABLENODEREUSE": "1"}
    if "TMPDIR" in os.environ:
        env["TMPDIR"] = os.environ["TMPDIR"]
    try:
        if args.evidence_dir:
            directory = args.evidence_dir.resolve()
            directory.mkdir(parents=True, exist_ok=False)
            return verify(dotnet, env, directory)
        with tempfile.TemporaryDirectory(prefix="rm-apphost-bounds-", dir=os.environ.get("TMPDIR")) as temporary:
            return verify(dotnet, env, Path(temporary))
    except (OSError, ValueError, KeyError, RuntimeError, subprocess.TimeoutExpired) as error:
        print(f"AppHost regression could not complete: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
