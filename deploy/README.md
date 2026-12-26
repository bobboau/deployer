# Installing Deployer on a server

For a Debian/Ubuntu server with MySQL 8 and systemd. The server needs nothing else beforehand: the
installer adds the ASP.NET Core 10 runtime from the distribution's packages.

## What ends up where

| Path | What |
| --- | --- |
| `/opt/deployer/app` | the application (replaced on every update; the previous one is kept as `app.old`) |
| `/etc/deployer/deployer.env` | settings, including the database password (`root:deployer`, 640) |
| `/var/lib/deployer/keys` | the keys that encrypt stored credentials. **Back this up with the database** |
| `/var/lib/deployer/files` | the file area: the only folder operation steps can read and write (backups they make, for example). Another folder: `Files__Root=` in the settings file, and add it to `ReadWritePaths=` of the service |
| `/var/lib/deployer-handoff` | hand-off folders, for installing things on this server (below); empty until one is set up |
| MySQL database `deployer`, user `deployer@localhost` | all application data |
| `deployer.service`, account `deployer` | the service; listens on `127.0.0.1:5276` only |

## Install or update

On a development machine:

```bash
deploy/package.sh            # → artifacts/deployer-package.tar.gz
```

Copy the package to the server, then on the server:

```bash
mkdir /tmp/deployer-package && tar -xzf deployer-package.tar.gz -C /tmp/deployer-package
sudo /tmp/deployer-package/install.sh
```

The same two commands update an existing installation. Settings, keys and data are left alone; the
server applies new database migrations when it starts, and the installer waits until it answers.

After a first install, open the site: while there are no users it asks you to create the first one, who is
an administrator. Do that straight away, since until then anyone who can reach the site could. Everything
else (more users, roles, access tokens for scripts) is done in the UI.

If nobody can sign in any more, or to make accounts without the UI, use the server's command line:

```bash
run() { sudo systemd-run --quiet --wait --pipe -p User=deployer -p EnvironmentFile=/etc/deployer/deployer.env \
            /usr/bin/dotnet /opt/deployer/app/Deployer.Server.dll "$@"; }
run user create --name me --password 'something'          # an administrator
run user password --name me --password 'something else'   # reset a lost password
run token create --user me --name 'my script'             # prints an access token
```

## Reverse proxy

The service is reachable only from the server itself. `apache-location.conf` publishes it under
`/deployer` on an existing Apache site; the folder must match `Hosting__PathBase` in `deployer.env`
(`DEPLOYER_PATH_BASE=` on first install changes it; empty means the site root).

Deployer is protected only by its users' passwords and tokens. Restrict who can reach it, and use HTTPS wherever the
network between browser and server is not trusted.

## Letting Deployer install something on this server

Deployer's service has no rights on the server, so it cannot unpack code into another account's folder or
restart a service. A **hand-off folder** does that part for it: Deployer hands in a package, and a small
receiver that runs as root unpacks it as the right account, restarts the service, and puts the previous
version back if the service does not stay up. Set one up, as root, with the installer that every Deployer
install leaves in `/opt/deployer/handoff` (`deploy/handoff` in the repository):

```bash
sudo /opt/deployer/handoff/install.sh myapp --directory /srv/myapp --user myapp --restart myapp.service --strip 1
```

- `--strip 1` drops the one folder a code host wraps a source archive in; leave it out for a package whose
  files are at the top.
- `--after './setup.sh'` runs a command in the directory after unpacking, as the account.
- The settings are in `/etc/deployer-handoff/myapp.conf`, which only root can change. Deployer decides
  *which* package is installed; it cannot change where it goes, as whom, or what is restarted.
- The directory's previous content is kept beside it as `<directory>.previous` (one version).
- Whoever may start runs in Deployer for an environment that uses this hand-off folder can replace that
  service's code. Set one up only for things you are willing to have installed from Deployer.

Then, in Deployer: a hosting connection of the kind "This server (hand-off folders)" (once), and an
environment with the target "Hand-off folder", where the name you chose is offered.

`journalctl -u 'deployer-handoff@myapp'` shows what the receiver did; the same lines are in the run's log.
`sudo /opt/deployer/handoff/install.sh myapp --remove` stops it.

## Looking after it

```bash
systemctl status deployer
journalctl -u deployer -n 100
```

- Back up the `deployer` database **and** `/var/lib/deployer/keys` together.
- Roll back a bad update: `systemctl stop deployer`, swap `/opt/deployer/app.old` back to `app`,
  `systemctl start deployer`. This only works if the update added no database migration.
- Only one server process may run against a database (the run queue and environment locks are in-process).
