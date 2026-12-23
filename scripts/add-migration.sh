#!/usr/bin/env bash
# Adds a migration with the same name to every database engine. The model is shared, the migrations are not.
# Usage: scripts/add-migration.sh AddSomething
set -euo pipefail
name="${1:?Usage: scripts/add-migration.sh MigrationName}"
cd "$(dirname "$0")/.."
dotnet tool restore
for engine in Sqlite MySql; do
  dotnet ef migrations add "$name" --project "src/Deployer.Data.$engine" --startup-project "src/Deployer.Data.$engine"
done
