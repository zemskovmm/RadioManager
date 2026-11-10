#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
: "${MYSQL_BASEDIR:?Set MYSQL_BASEDIR to an extracted MySQL 8.4 distribution (bin/mysqld and bin/mysqladmin)}"
MYSQL_BASEDIR="$(cd "$MYSQL_BASEDIR" && pwd)"
DOTNET_BIN="${DOTNET_BIN:-$PWD/.local/dotnet/dotnet}"
export DOTNET_ROOT="$(dirname "$DOTNET_BIN")"
mkdir -p .local
run_dir="$(mktemp -d "$PWD/.local/mysql-test.XXXXXX")"
chmod 700 "$run_dir"
cleanup() {
  if [[ -f "$run_dir/mysql.pid" ]]; then
    "$MYSQL_BASEDIR/bin/mysqladmin" --no-defaults --socket="$run_dir/mysql.sock" --user=root shutdown >/dev/null 2>&1 || true
  fi
  # Only this invocation's freshly created directory; never a supplied datadir.
  if [[ ! -f "$run_dir/mysql.pid" ]]; then rm -rf "$run_dir"; else echo "Test server still running; retained $run_dir" >&2; fi
}
trap cleanup EXIT
"$MYSQL_BASEDIR/bin/mysqld" --no-defaults --initialize-insecure --basedir="$MYSQL_BASEDIR" --datadir="$run_dir/data" --log-error="$run_dir/initialize.log"
"$MYSQL_BASEDIR/bin/mysqld" --no-defaults --daemonize --basedir="$MYSQL_BASEDIR" --datadir="$run_dir/data" --socket="$run_dir/mysql.sock" --pid-file="$run_dir/mysql.pid" --log-error="$run_dir/server.log" --skip-networking --mysqlx=OFF --skip-log-bin --event-scheduler=OFF --innodb-flush-log-at-trx-commit=1
export RADIOMANAGER_TEST_MYSQL="Server=$run_dir/mysql.sock;User ID=root;SSL Mode=None"
if [[ "${RADIOMANAGER_TELEGRAM_ONLY:-0}" != "1" && "${RADIOMANAGER_CONSOLE_ONLY:-0}" != "1" ]]; then
  "$DOTNET_BIN" restore tests/RadioManager.Backend.IntegrationTests --locked-mode
  "$DOTNET_BIN" run --project tests/RadioManager.Backend.IntegrationTests --no-restore
fi

if [[ "${RADIOMANAGER_TEST_CONSOLE:-0}" == "1" ]]; then
  "$DOTNET_BIN" restore tests/RadioManager.Web.Tests --locked-mode
  "$DOTNET_BIN" run --project tests/RadioManager.Web.Tests --no-restore -- --console
fi

if [[ "${RADIOMANAGER_TEST_TELEGRAM:-0}" == "1" ]]; then
  "$DOTNET_BIN" restore tests/RadioManager.Telegram.Tests --locked-mode
  "$DOTNET_BIN" run --project tests/RadioManager.Telegram.Tests --no-restore
fi
