RingHawk Server: the server RingHawk connects to. Accounts for your family and friends, contacts and presence, end-to-end encrypted chats with photos and files, voice and video calls (one-on-one, group and scheduled meetings), voicemail, and a web panel to run it. The server can't read messages or files, and call audio and video go straight between devices. See [server/README.md](https://github.com/adamglassner/waylo/blob/main/server/README.md) for setup.

**Downloads**

- **RingHawkServer-<version>-Setup.exe**: Windows installer. Installs a Windows service, can open the firewall for your home network, and opens the web panel.
- **RingHawkServer-<version>-win-x64.zip**: Windows without installing. Run `Start-RingHawk-Server.cmd`.
- **RingHawkServer-<version>-linux-x64.tar.gz** / **linux-arm64.tar.gz**: Linux and Raspberry Pi. `sudo ./install.sh` sets up a systemd service.
- **Docker**: `docker run -d --name ringhawk --restart unless-stopped -p 8590:8590 -v ringhawk-data:/data ghcr.io/adamglassner/ringhawk-server:latest`

Then open `http://<server>:8590` to create the admin account, and make an invite for each person (or turn on open sign-up).

**What's new in 0.1.0**

- First release, for RingHawk 0.2.0. Accounts with invites or open sign-up and recovery keys; contacts with requests, favorites, search and blocking; presence (available, away, busy, invisible, in a call) and status messages; profile pictures; end-to-end encrypted one-on-one and group chats with photos and files (up to 100 MB), replies, reactions, edits, deletes, typing and read receipts; voice and video call ringing and WebRTC signaling for calls of up to 8 people; meetings with codes; voicemail when a one-on-one call isn't answered; call history.
- Web panel: overview (online now, calls now, calls and messages today, shared files), users, devices, invites, settings (sign-up, STUN and TURN servers for calls, backup), logs, stop and restart.
- Windows service, Linux systemd service and Docker image for x64 and ARM64.
