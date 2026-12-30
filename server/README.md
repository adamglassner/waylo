# RingHawk Server

The server RingHawk connects to: accounts for your family and friends, contacts and presence, end-to-end
encrypted chats with photos and files, voice and video calls (one-on-one, group and scheduled meetings) and
voicemail, plus a web panel to start, stop and watch it.

- **End-to-end encrypted.** Messages, photos, files, voicemail and group names are locked on the device with
  keys only the people in the chat have. The server stores locked data and can't read it. Not even the person who
  runs the server can.
- **Calls go between devices.** The server rings people and passes the WebRTC connection messages along; the audio
  and video itself goes straight between devices (encrypted by WebRTC), or through a TURN relay if you set one up.
- **Small.** One program with a SQLite database. Runs on a Windows PC, a Linux box, a Raspberry Pi, a NAS or a VPS.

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

Uninstalling keeps the server's data (every account, chat and file) unless you choose to delete it, so a
reinstall picks up where it left off.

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
panel (this is separate from the RingHawk accounts people chat with).

Then, from the panel:

1. **Invites** → create an invite code for each person, or turn on **Open sign-up** in **Settings**.
2. Each person opens RingHawk, types the server address, chooses **Create an account** (with their invite code)
   and saves the recovery key it shows.
3. People add each other on the **Contacts** page. Once a request is accepted they can chat and call.

The panel's **Overview** shows the address to type in the app, who's online, calls going on now, calls and
messages today, shared files and recent activity. **Stop** pauses the server for the apps (they reconnect later),
**Restart** restarts it. **Users** lets you turn accounts off, sign out their devices, or erase an account.
**Logs** has the activity log and the server's own log. **Settings → Backup** downloads a copy of the database,
and **Settings → Calls** sets the STUN and TURN servers calls use.

## Calls across the internet (TURN)

On the same home network, calls connect directly. Between different networks most calls still connect directly
using STUN (the server hands out `stun:stun.l.google.com:19302` by default). Some networks (strict firewalls,
mobile carriers) block that; then a call needs a **TURN relay**. RingHawk Server doesn't include one: run
[coturn](https://github.com/coturn/coturn) (or use a hosted TURN service) and enter its address
(`turn:turn.example.com:3478`), username and password in **Settings → Calls**. The relay only ever sees encrypted
audio and video.

## Reaching it from outside your home

The apps talk plain HTTP on your home network. To use RingHawk from anywhere, put the server behind HTTPS: a reverse proxy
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
  was made. The server can't reset it: without the password or the recovery key, the account's messages can't be
  unlocked. The admin can still erase the account so the person can start a new one.
- **The web panel admin:** stop the server, start it once with `RH_ADMIN_USERNAME` and `RH_ADMIN_PASSWORD` set to a
  new admin, and sign in with that.

## How it works

See [PROTOCOL.md](PROTOCOL.md) for the API and the encryption. In short: each account has an identity key pair
(P-256); its private half is locked with the account's data key, which is locked with the password. Each chat has
its own AES-256 key, boxed separately for every member's identity key, and replaced whenever someone joins or
leaves. Messages, files and titles are sealed with AES-256-GCM before they leave the device. A WebSocket
(`/api/v1/live`) brings new messages, typing, read receipts, presence, contact requests, ringing calls and the WebRTC
connection messages as they happen.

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
