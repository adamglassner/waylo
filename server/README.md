# RingHawk Server

Your own sync server for RingHawk. It keeps your tasks and lists the same on every PC you use, with an account for
each person, and a web panel to start, stop and watch it.

- **End-to-end encrypted.** Each device encrypts your tasks with a key made from your password before sending it.
  The server stores locked records and can't read your tasks, lists or notes. Not even the person who runs the
  server can.
- **Optional.** RingHawk works on its own with everything saved on the PC. Turning sync on doesn't move your data
  off the PC: each device keeps a full copy and syncs when the server can be reached.
- **Small.** One program with a SQLite database. Runs on a Windows PC, a Linux box, a Raspberry Pi, a NAS or a VPS.
- **Ready for more.** The same server will sync the RingHawk mobile app when it arrives.

## Install

Pick one. All of them listen on port **8590** and keep their data in one folder you can back up.

### Windows

Download **RingHawkServer-<version>-Setup.exe** from the
[latest server release](https://github.com/adamglassner/waylo/releases?q=server-v) (or from **Bytehawk Servers** in the
Bytehawk Studio Launcher) and run it. It installs a Windows service that starts with Windows,
can open the firewall for your home network, and opens the web panel when it's done.

Data: `C:\ProgramData\RingHawk Server`.

### Docker

```sh
docker run -d --name ringhawk --restart unless-stopped \
  -p 8590:8590 -v ringhawk-data:/data \
  ghcr.io/adamglassner/ringhawk-server:latest
```

or with Compose, using [docker-compose.yml](docker-compose.yml): `docker compose up -d`. The image is built for
x64 and ARM64 and has a health check.

### Linux (standalone)

Download **RingHawkServer-<version>-linux-x64.tar.gz** (or `linux-arm64` for a Raspberry Pi 4/5), unpack it and
run `sudo ./install.sh`. That installs it to `/opt/ringhawk-server` as a systemd service (data in
`/var/lib/ringhawk-server`). To try it without installing, run `./start-here.sh`.

### Windows without installing

Unzip **RingHawkServer-<version>-win-x64.zip** and double-click `Start-RingHawk-Server.cmd`. Data goes in the
`data` folder next to it. `Install-Service.ps1` turns it into a Windows service later.

## Uninstall

Uninstalling keeps the server's data (every account and everything synced) unless you choose to delete it, so a
reinstall picks up where it left off. Phones and PCs always keep their own copy.

- **Windows installer:** Start Menu → **Uninstall RingHawk Server**, Settings → Apps, or **Get server →
  Uninstall** in the Bytehawk Studio Launcher. It asks whether to delete the data too (default: keep it).
  Silent: `"C:\Program Files\RingHawk Server\unins000.exe" /SILENT /DELETEDATA=1` (leave out `/DELETEDATA=1`
  to keep the data).
- **Docker:** `docker rm -f ringhawk`, then `docker volume rm ringhawk-data` to delete the data
  (with Compose: `docker compose down`, and delete the `ringhawk-data` folder).
- **Linux:** `sudo ringhawk-server-uninstall` (servers installed with 0.1.0: `sudo ./uninstall.sh` from the
  download); add `--delete-data` to remove `/var/lib/ringhawk-server` too.
- **Windows without installing:** close it (or run `Uninstall-Service.ps1` if you made it a service; add
  `-DeleteData` to remove the data), then delete the folder.

## First run

Open `http://<server>:8590` in a browser. The first visit asks you to create the **admin** account for the web
panel (this is separate from the RingHawk accounts people sync with).

Then, from the panel:

1. **Invites** → create an invite code for each person, or turn on **Open sign-up** in **Settings**.
2. On the first PC: RingHawk → **Sync & devices** (in the sidebar) → enter the server address, choose
   **Create an account**, and save the recovery key it shows.
3. On your other PCs: **Sync & devices** → the same server address, **Sign in** with that account.

The panel's **Overview** shows the address to type on your devices, whether syncing is running, requests over the
last hour, users, devices and recent activity. **Stop** pauses syncing (devices keep their data and catch up later),
**Restart** restarts the server. **Users** lets you turn accounts off, sign out their devices, or erase what's
synced. **Logs** has the activity log and the server's own log. **Settings → Backup** downloads a copy of the
database.

## Reaching it from outside your home

The apps talk plain HTTP on your home network. To sync from anywhere, put the server behind HTTPS: a reverse proxy
(Caddy, nginx, Traefik), a tunnel (Tailscale, Cloudflare Tunnel), or built-in HTTPS with your own certificate:

| Setting | Environment variable | Default |
| --- | --- | --- |
| Port | `RH_PORT` | `8590` |
| Data folder | `RH_DATA` | `data` next to the program (`/data` in Docker) |
| HTTPS port | `RH_HTTPS_PORT` | off |
| HTTPS certificate (.pfx) | `RH_HTTPS_CERT`, `RH_HTTPS_CERT_PASSWORD` | |
| First admin, without the setup page | `RH_ADMIN_USERNAME`, `RH_ADMIN_PASSWORD` | |

The same settings can go in `appsettings.json` under `"RingHawk"` (`Port`, `DataFolder`, `HttpsPort`,
`HttpsCertificate`, `HttpsCertificatePassword`).

## Forgotten passwords

- **A RingHawk account:** use **Forgot your password?** in the app with the recovery key saved when the account
  was made. The server can't reset it: without the password or the recovery key, the data can't be unlocked. The
  admin can still erase the account's synced data so it can start over from a device that has it.
- **The web panel admin:** stop the server, start it once with `RH_ADMIN_USERNAME` and `RH_ADMIN_PASSWORD` set to a
  new admin, and sign in with that.

## How it works

See [PROTOCOL.md](PROTOCOL.md) for the API and the encryption. In short: records (tasks and lists) are sealed one by
one with AES-256-GCM on the device and sent with a timestamp. The
server gives each change a sequence number; devices send what changed and fetch everything after the last number
they saw. When two devices change the same record, the newest change wins. Deletes are kept as markers so every
device sees them. Files (for attachments later) are sealed the same way.

## Building

```sh
dotnet test server/RingHawk.Server.Tests
dotnet run --project server/RingHawk.Server         # http://localhost:8590
docker build -f server/Dockerfile -t ringhawk-server .
```

The [Server workflow](../.github/workflows/server.yml) tests it, builds the standalone packages, the Docker image
and the Windows installer, takes screenshots of the web panel against a server with demo data, and publishes a
`server-v<version>` release (never marked "latest", so the launcher keeps installing the app) when the version in
`RingHawk.Server.csproj` changes on `main`.
