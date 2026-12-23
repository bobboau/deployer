#!/usr/bin/env bash
# Throws away every migration and the local development database, and regenerates a single "Initial"
# migration for each engine from the current model.
#
# ONLY while nothing has been deployed. Once a real database exists, delete this script and use
# scripts/add-migration.sh for every model change instead.
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet tool restore
for engine in Sqlite MySql; do
  rm -rf "src/Deployer.Data.$engine/Migrations"
  dotnet ef migrations add Initial --project "src/Deployer.Data.$engine" --startup-project "src/Deployer.Data.$engine"
done
rm -f src/Deployer.Server/deployer.db src/Deployer.Server/deployer.db-shm src/Deployer.Server/deployer.db-wal
echo "Migrations rebuilt and the local database removed. Restart the server to create a fresh one."
