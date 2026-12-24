# WindowShare — Documentation

WindowShare is a small ASP.NET Core app that turns a Windows PC into a LAN file-sharing
hub. Run it once, and any device on the same network — a phone, another computer, a
script, another app — can upload and download files through a plain browser or a plain
HTTP call. No client install, no account, no cloud.

## Contents

- [How it works](#how-it-works)
- [Running it](#running-it)
- [Configuration](#configuration)
- [Web UI](#web-ui)
- [HTTP API](#http-api)
- [Project layout](#project-layout)
- [Security notes](#security-notes)
- [Troubleshooting](#troubleshooting)

## How it works

WindowShare is a single ASP.NET Core minimal-API project (`WindowShare.Web`) hosted by
Kestrel. On startup it:

1. Picks a folder on disk to hold shared files (`ShareStore`) — created if missing.
2. Binds Kestrel to `0.0.0.0` (all network interfaces), not just `localhost`, so other
   devices on the LAN can reach it.
3. Serves a small static web UI (`wwwroot/`) for browsing, uploading, and downloading
   files.
4. Exposes a plain JSON/HTTP API (see below) so other programs can use it without a
   browser.
5. Prints every usable address (localhost + each LAN IPv4 address) to the console, so
   you know what to open on other devices.

There's no database — the folder on disk *is* the state. `ShareStore` lists, saves,
resolves, and deletes files in that one folder, reducing every requested name to a bare,
valid file name before touching disk.

An upload is written to a hidden-from-the-list `.uploading` subfolder and moved into place
only when complete, so nobody can download half a file. Interrupted uploads are removed.

Shared texts are kept in memory only: the latest 50, gone when the app stops.

## Running it

```powershell
dotnet run --project src/WindowShare.Web
```

or double-click [start.bat](start.bat), which builds, runs, quiets per-request log
noise so the startup banner stays visible, and opens your browser to it automatically.

The console prints something like:

```
Open one of these addresses on any device on this network:
  http://localhost:5000   (this PC only)
  http://192.168.1.23:5000
```

Open a `192.168.x.x` address from another device on the same Wi-Fi/router.

## Configuration

Passed as command-line arguments to the app (after `-- ` when using `dotnet run`):

| Flag | Default | Meaning |
| --- | --- | --- |
| `--port <n>` | `5000` | TCP port to listen on |
| `--folder <path>` | `Documents\WindowShare` | Folder holding shared files |
| `--max-upload-gb <n>` | `10` | Largest single upload |
| `--min-free-gb <n>` | `1` | Refuse uploads that would leave less free disk space than this |
| `--rate-limit <n>` | `300` | Uploads, deletes and shared texts allowed per device per minute |
| `--blocked-extensions <list>` | `.exe,.msi,.bat,.cmd,.com,.scr,.pif,.ps1,.vbs,.vbe,.wsf,.hta,.lnk,.reg` | File types that can't be uploaded. Pass `""` to allow everything |
| `--cors-origins <list>` | none | Other websites whose pages may call the API, e.g. `http://192.168.1.50:3000`. `*` allows any site |

Example:

```powershell
dotnet run --project src/WindowShare.Web -- --port 8080 --folder "D:\Shared"
```

## Web UI

`wwwroot/index.html` + `app.js` + `styles.css` — a single page, no build step, no
framework:

- Drag-and-drop (or click to browse) to upload; shows live progress.
- Shares text and links as well as files, with a copy button.
- Lists shared files, sorted by newest, name or largest.
- Shows a QR code for the selected address, so a phone can open the page by scanning it.
- Shows a message when another device shares or deletes something, using live events.

## HTTP API

Scripts, command-line tools and desktop or server programs can call the API directly.
Web pages served from another address are refused unless you list them in
`--cors-origins`, so a random website can't upload or delete files through a visitor's
browser.

| Action | Request | Response |
| --- | --- | --- |
| List files | `GET /api/files` | `[{ "name", "size", "modifiedUtc", "url" }, ...]` |
| Download a file | `GET /download/{fileName}` | File bytes, `Content-Disposition: attachment` |
| Upload (raw body) | `PUT /api/upload/{fileName}` with the file bytes as the body | `{ "name", "url" }` |
| Upload (multipart) | `POST /api/upload` with one or more `file` form fields | `{ "saved": [{ "name", "url" }], "rejected": [{ "name", "error" }] }` |
| Delete a file | `DELETE /api/files/{fileName}` | `200` or `404` |
| List shared texts | `GET /api/texts` | `[{ "id", "text", "from", "sharedUtc" }, ...]` |
| Share a text | `POST /api/texts` with `{ "text": "..." }` | The new entry |
| Delete a text | `DELETE /api/texts/{id}` | `200` or `404` |
| Host, addresses and limits | `GET /api/info` | `{ "hostName", "port", "addresses", "maxUploadBytes", "availableBytes", "blockedExtensions" }` |
| Live activity | `GET /api/events` | Server-sent events: `{ "kind", "name", "from", "clientId" }` |

Failed requests answer with `{ "error": "..." }`: `403` request from another website,
`413` too large, `415` blocked file type, `429` too many changes (see `Retry-After`),
`507` not enough disk space.

`PUT /api/upload/{fileName}` is the simplest path for scripts and other programs — no
multipart encoding needed, just stream the bytes:

```powershell
Invoke-RestMethod -Method Put -Uri "http://192.168.1.23:5000/api/upload/report.pdf" -InFile "C:\report.pdf"
```

```bash
curl -T report.pdf http://192.168.1.23:5000/api/upload/report.pdf
curl -O http://192.168.1.23:5000/download/report.pdf
```

A name collision is never overwritten — `ShareStore` appends `" (1)"`, `" (2)"`, etc.
to the file name until it finds one that doesn't exist yet, and returns the actual
saved name in the response.

## Project layout

```
windowShare/
├── start.bat                     One-click build + run + open browser
├── windowShare.slnx              Solution file
└── src/WindowShare.Web/
    ├── Program.cs                 Startup, settings, request checks, API endpoints
    ├── ShareStore.cs              Files on disk: safe names, limits, atomic saves
    ├── TextBoard.cs               Shared texts, in memory
    ├── EventHub.cs                Live activity for connected browsers
    ├── WindowShare.Web.csproj
    └── wwwroot/                   Static web UI (index.html, app.js, styles.css)
```

## Security notes

- No authentication. Anyone who can reach the PC on the network can list, download,
  upload, and delete files. Only run this on a network you trust (home, a closed
  office LAN).
- Files are stored unencrypted on disk, exactly as uploaded.
- Traffic is plain HTTP, so others on the same network could read it in transit.
- Uploads are capped in size and rate, and stop before the disk fills up.
- Program and script files can't be uploaded by default. This doesn't scan content, so
  still be careful with what you open. Files you put in the folder yourself aren't checked.
- Web pages from other sites can't change the share unless you allow them.

## Troubleshooting

**An upload is refused**
The message says why: too large (`--max-upload-gb`), blocked type
(`--blocked-extensions`), or not enough disk space (`--min-free-gb`).

**Another device can't reach the LAN address**
- Windows Firewall may be blocking it on first run — allow the app for *Private*
  networks when prompted.
- Confirm both devices are on the same Wi-Fi network/router (not, say, one on 5 GHz
  guest Wi-Fi and the other on the main network).
- The console only prints *up*, non-loopback IPv4 addresses; if none show up, check
  `ipconfig` for the PC's actual LAN IP.

**Can't rebuild — file is locked**
A running instance (yours, in another terminal, or `start.bat`'s window) has the
`.exe`/`.dll` open. Stop it (close the window or Ctrl+C) before rebuilding.
