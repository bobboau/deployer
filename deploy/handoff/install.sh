#!/usr/bin/env bash
# Sets up one hand-off folder: a place where Deployer, which has no rights of its own on the server, hands
# in a package, and a root-owned receiver unpacks it as the right account and restarts the service.
# Run as root, on the server, from this folder (it is in the Deployer package and in the repository):
#
#   sudo ./install.sh NAME --directory DIR --user ACCOUNT [--restart UNIT] [--strip N] [--after 'COMMAND']
#
#   NAME        what the hand-off folder is called; Deployer's environments choose it by this name
#   --directory where packages are unpacked (over what is there; the previous content is kept beside it
#               as DIR.previous and put back if the new version does not start)
#   --user      the account that owns DIR; unpacking and --after run as it, never as root
#   --restart   the systemd unit to restart afterwards; it must stay up for 10 seconds
#   --strip     leading folders to drop from the paths in the package (1 for a source archive from a code host)
#   --after     a command to run in DIR after unpacking, as the account (for example ./setup.sh)
#
# The settings are written to /etc/deployer-handoff/NAME.conf, which only root can change: Deployer decides
# which package is installed, never where, as whom or what is restarted. Run again with other options to
# change them; without options to reinstall the receiver and keep the settings.
#
#   sudo ./install.sh NAME --remove     stop watching and remove the folder (the settings file is kept)
set -euo pipefail
[ "$(id -u)" = 0 ] || { echo "Run as root." >&2; exit 1; }
here="$(cd "$(dirname "$0")" && pwd)"
name="${1:-}"; shift || true
[[ "$name" =~ ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$ ]] || { sed -n '2,20p' "$0" >&2; exit 2; }

directory=""; user=""; restart=""; strip=0; after=""; remove=no
while [ $# -gt 0 ]; do
  case "$1" in
    --directory) directory="$2"; shift 2 ;;
    --user) user="$2"; shift 2 ;;
    --restart) restart="$2"; shift 2 ;;
    --strip) strip="$2"; shift 2 ;;
    --after) after="$2"; shift 2 ;;
    --remove) remove=yes; shift ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

root=/var/lib/deployer-handoff
conf=/etc/deployer-handoff/$name.conf

if [ "$remove" = yes ]; then
  systemctl disable --now "deployer-handoff@$name.path" 2>/dev/null || true
  rm -rf "${root:?}/$name"
  echo "Removed the hand-off folder '$name'. Its settings are still in $conf."
  exit 0
fi

getent passwd deployer > /dev/null || { echo "There is no 'deployer' account: install Deployer first." >&2; exit 1; }

install -o root -g root -m 755 "$here/deployer-handoff-receive" /usr/local/sbin/deployer-handoff-receive
install -o root -g root -m 644 "$here/deployer-handoff@.path" "$here/deployer-handoff@.service" /etc/systemd/system/
install -d -o root -g root -m 755 "$root" "$root/$name" "$root/$name/done" /etc/deployer-handoff
install -d -o deployer -g deployer -m 700 "$root/$name/incoming"

if [ -n "$directory" ] || [ -n "$user" ]; then
  [ -n "$directory" ] && [ -n "$user" ] || { echo "Give both --directory and --user." >&2; exit 2; }
  umask 022
  {
    echo "# Written by deploy/handoff/install.sh. Only root may change this file."
    echo "[install]"
    echo "directory = $directory"
    echo "user = $user"
    echo "strip_components = $strip"
    [ -z "$after" ] || echo "after_unpack = $after"
    [ -z "$restart" ] || echo "restart = $restart"
  } > "$conf"
  chown root:root "$conf"; chmod 644 "$conf"
elif [ ! -f "$conf" ]; then
  echo "There are no settings for '$name' yet: give --directory and --user." >&2
  exit 2
fi

/usr/local/sbin/deployer-handoff-receive --check "$name"
systemctl daemon-reload
systemctl enable --quiet --now "deployer-handoff@$name.path"
echo "Watching $root/$name/incoming. In Deployer, add a hosting connection 'This server (hand-off folders)'"
echo "and an environment with the target 'Hand-off folder' named '$name'."
