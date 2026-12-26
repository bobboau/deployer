#!/usr/bin/env bash
# Installs or updates Deployer on a Debian/Ubuntu server, from a package made by deploy/package.sh.
# Run as root, on the server, from the unpacked package folder:
#
#     tar -xzf deployer-package.tar.gz -C /tmp/deployer-package && sudo /tmp/deployer-package/install.sh
#
# First run: installs the ASP.NET Core runtime, creates the service account, the MySQL database and its
# user (random password, written only to /etc/deployer/deployer.env), and the systemd service.
# Every run: replaces /opt/deployer/app with the package's and restarts the service; the server applies
# database migrations when it starts. Settings and data are never overwritten.
#
# Optional environment:
#   DEPLOYER_PATH_BASE   folder the site is served under by the reverse proxy   (first run; default /deployer)
#   DEPLOYER_PORT        local port the server listens on                       (first run; default 5276)
set -euo pipefail
[ "$(id -u)" = 0 ] || { echo "Run as root." >&2; exit 1; }
here="$(cd "$(dirname "$0")" && pwd)"
[ -f "$here/app/Deployer.Server.dll" ] || { echo "No app/ folder beside this script: unpack the whole package." >&2; exit 1; }

env_file=/etc/deployer/deployer.env
path_base="${DEPLOYER_PATH_BASE-/deployer}"
port="${DEPLOYER_PORT:-5276}"

if ! dotnet --list-runtimes 2>/dev/null | grep -q '^Microsoft.AspNetCore.App 10\.'; then
  echo "Installing the ASP.NET Core 10 runtime..."
  DEBIAN_FRONTEND=noninteractive apt-get install -y -q aspnetcore-runtime-10.0
fi

if ! getent passwd deployer > /dev/null; then
  useradd --system --home-dir /var/lib/deployer --shell /usr/sbin/nologin deployer
fi
install -d -o root -g root -m 755 /opt/deployer
install -d -o root -g deployer -m 750 /etc/deployer
install -d -o deployer -g deployer -m 750 /var/lib/deployer
install -d -o deployer -g deployer -m 700 /var/lib/deployer/keys
# Where receivers set up with handoff/install.sh get their packages; empty until one is installed.
install -d -o root -g root -m 755 /var/lib/deployer-handoff

if [ ! -f "$env_file" ]; then
  echo "Creating the database and $env_file..."
  password="$(openssl rand -hex 24)"
  mysql <<SQL
CREATE DATABASE IF NOT EXISTS deployer CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;
CREATE USER IF NOT EXISTS 'deployer'@'localhost' IDENTIFIED BY '$password';
ALTER USER 'deployer'@'localhost' IDENTIFIED BY '$password';
GRANT ALL PRIVILEGES ON deployer.* TO 'deployer'@'localhost';
SQL
  umask 027
  cat > "$env_file" <<SETTINGS
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_URLS=http://127.0.0.1:$port
Hosting__PathBase=$path_base
Database__Provider=MySql
ConnectionStrings__Default=Server=127.0.0.1;Port=3306;Database=deployer;User ID=deployer;Password=$password
Secrets__KeyDirectory=/var/lib/deployer/keys
SETTINGS
  chown root:deployer "$env_file"; chmod 640 "$env_file"
  unset password
fi

echo "Installing version $(cat "$here/app/VERSION" 2>/dev/null || echo unknown)..."
rm -rf /opt/deployer/app.new
cp -r "$here/app" /opt/deployer/app.new
chown -R root:root /opt/deployer/app.new; chmod -R u=rwX,go=rX /opt/deployer/app.new
install -o root -g root -m 644 "$here/deployer.service" /etc/systemd/system/deployer.service
systemctl daemon-reload
systemctl stop deployer.service 2>/dev/null || true
rm -rf /opt/deployer/app.old
[ -d /opt/deployer/app ] && mv /opt/deployer/app /opt/deployer/app.old
mv /opt/deployer/app.new /opt/deployer/app
# The hand-off installer stays on the server, for setting up receivers later (see deploy/README.md).
if [ -d "$here/handoff" ]; then
  rm -rf /opt/deployer/handoff
  cp -r "$here/handoff" /opt/deployer/handoff
  chown -R root:root /opt/deployer/handoff; chmod -R u=rwX,go=rX /opt/deployer/handoff
fi
systemctl enable --quiet deployer.service
systemctl start deployer.service

# The server answers 401 on /api/me once it is up and the database is migrated.
url="$(grep '^ASPNETCORE_URLS=' "$env_file" | cut -d= -f2-)$(grep '^Hosting__PathBase=' "$env_file" | cut -d= -f2-)/api/me"
for _ in $(seq 1 45); do
  code="$(curl -s -o /dev/null -w '%{http_code}' "$url" || true)"
  [ "$code" = 401 ] && break
  sleep 1
done
if [ "$code" != 401 ]; then
  echo "The server did not come up ($url answered '$code'). Last log lines:" >&2
  journalctl -u deployer.service -n 40 --no-pager >&2
  exit 1
fi
echo "Deployer is running: $url answers."
echo "If this is a new installation, open the site: it asks you to create the first user (an administrator)."
