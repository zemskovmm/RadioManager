#!/usr/bin/env bash
# Run once per new workspace, after application.bicep. Requires Azure CLI and jq.
set -euo pipefail
if [[ $# != 4 ]]; then
  printf 'Usage: bash infra/initialize-workspace.sh RESOURCE_GROUP RECONCILE_JOB STORAGE_ACCOUNT WORKSPACE\n' >&2
  exit 2
fi
group=$1 job=$2 account=$3 workspace=$4
job_id=$(az containerapp job show -g "$group" -n "$job" --only-show-errors --query id -o tsv)
api='api-version=2025-07-01'
url="https://management.azure.com${job_id}"
# A start override replaces the execution template. Preserve the deployed image,
# resource limits and Storage configuration; never update the scheduled job.
body=$(az rest --url "$url?$api" --query properties.template -o json | jq -ce \
  --arg account "$account" --arg workspace "$workspace" '
  select((.containers | length) == 1 and ((.initContainers // []) | length) == 0)
  | .containers[0] as $c
  | select($c.name == "reconcile" and $c.command == ["dotnet","RadioManager.Cloud.dll","reconcile"]
      and ($c.image | test("@sha256:[0-9a-f]{64}$"))
      and ([$c.env[] | select(.name == "RADIOMANAGER_STORAGE_ACCOUNT").value] == [$account])
      and ([$c.env[] | select(.name == "RADIOMANAGER_WORKSPACE").value] == [$workspace]))
  | {containers: [$c | {name, image, resources, env, command: ["dotnet","RadioManager.Cloud.dll","initialize"]}]}')
execution=$(az rest --method post --url "$url/start?$api" --body "$body" --query name -o tsv)
[[ -n "$execution" ]] || { printf 'No execution name returned; inspect job history before retrying.\n' >&2; exit 1; }
printf 'Initialization execution: %s\n' "$execution"
for ((i=0; i<60; i++)); do
  status=$(az containerapp job execution show -g "$group" -n "$job" --job-execution-name "$execution" --only-show-errors --query properties.status -o tsv)
  case "$status" in
    Succeeded) printf 'Workspace ready: %s\n' "$workspace"; exit 0 ;;
    Failed|Stopped|Canceled) printf 'Initialization %s: %s\n' "$status" "$execution" >&2; exit 1 ;;
  esac
  sleep 5
done
printf 'Execution %s still unconfirmed; inspect it before retrying.\n' "$execution" >&2
exit 1
