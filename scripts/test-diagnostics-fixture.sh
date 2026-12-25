#!/usr/bin/env bash
# Only starts a fresh dedicated disposable SQL container. No existing or production SQL endpoint.
set -euo pipefail
cd "$(dirname "$0")/.."
image_version="${1:-2022-latest}"
case "$image_version" in 2019-latest|2022-latest) ;; *) echo "Use 2019-latest or 2022-latest." >&2; exit 2;; esac
engine="${CONTAINER_ENGINE:-docker}"
command -v "$engine" >/dev/null
password="Scout!$(openssl rand -hex 24)Aa1"
if [[ "${GITHUB_ACTIONS:-}" == true ]]; then printf '::add-mask::%s\n' "$password"; fi
name="tsql-scout-fixture-$(openssl rand -hex 8)"
created=false
cleanup() {
  if [[ "$created" == true ]] && ! "$engine" rm -f "$name" >/dev/null 2>&1; then
    echo "Fixture cleanup blocked for $name; remove only that disposable container." >&2
    exit 1
  fi
  unset password MSSQL_SA_PASSWORD TSCOUT_FIXTURE_ADMIN SQLCMDPASSWORD
}
trap cleanup EXIT
export MSSQL_SA_PASSWORD="$password"
"$engine" run -d --name "$name" -e ACCEPT_EULA=Y -e MSSQL_PID=Developer \
  -e MSSQL_SA_PASSWORD -p 127.0.0.1::1433 "mcr.microsoft.com/mssql/server:$image_version" >/dev/null
created=true
port="$("$engine" port "$name" 1433/tcp | sed -n 's/^127\.0\.0\.1:\([0-9]*\)$/\1/p')"
[[ "$port" =~ ^[0-9]+$ ]] || { echo "No loopback-only fixture port found." >&2; exit 1; }
export SQLCMDPASSWORD="$password"
ready=false
for _ in {1..90}; do
  if "$engine" exec -e SQLCMDPASSWORD "$name" sh -c '
    for tool in /opt/mssql-tools18/bin/sqlcmd /opt/mssql-tools/bin/sqlcmd; do
      if [ -x "$tool" ]; then exec "$tool" -C -S localhost -U sa -l 2 -Q "SELECT 1"; fi
    done
    exit 1
  ' >/dev/null 2>&1; then ready=true; break; fi
  sleep 2
done
[[ "$ready" == true ]] || { echo "Dedicated SQL fixture did not become ready." >&2; exit 1; }
# Public engine build only; don't echo connection strings or credentials.
"$engine" exec -e SQLCMDPASSWORD "$name" sh -c '
  for tool in /opt/mssql-tools18/bin/sqlcmd /opt/mssql-tools/bin/sqlcmd; do
    if [ -x "$tool" ]; then exec "$tool" -C -S localhost -U sa -l 5 -Q "$1"; fi
  done
  exit 1
' sh "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128)) AS FixtureProductVersion"
export TSCOUT_FIXTURE_ISOLATED=YES
export TSCOUT_FIXTURE_ADMIN="Server=127.0.0.1,$port;Database=master;User ID=sa;Password=$password;Encrypt=true;TrustServerCertificate=true;Connect Timeout=5"
export TSCOUT_FIXTURE_CLI="$PWD/bin/Release/net10.0/tsql-scout.dll"
dotnet test TsqlScout.slnx -c Release --nologo
