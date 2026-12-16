# WindowShare

[![GitHub](https://img.shields.io/badge/GitHub-Ali7med%2Fserver--file--share-181717?logo=github&logoColor=white)](https://github.com/Ali7med/server-file-share)

A small web app that shares files over your LAN. Run it on a Windows PC, then open the
printed URL from any device on the same network — phone, laptop, tablet — to upload or
download files. No app install needed on the other devices, just a browser.

## Run it

```powershell
dotnet run --project src/WindowShare.Web
```

The console prints the addresses to use, e.g.:

```
Open one of these addresses on any device on this network:
  http://localhost:5050   (this PC only)
  http://192.168.1.23:5050
```

Open one of the `192.168.x.x` addresses on another device connected to the same Wi-Fi /
router to upload and download files.

## Options

- `--port 8080` — change the port (default `5050` via `.claude/launch.json`; `5000` otherwise).
- `--folder "D:\Some\Folder"` — change where shared files are stored (default:
  `Documents\WindowShare`).

## API

Other programs/scripts can use the share directly over HTTP — CORS is open, so this also
works from browser-based apps on another origin.

| Action | Request |
| --- | --- |
| List files | `GET /api/files` → `[{ "name", "size", "modifiedUtc", "url" }, ...]` |
| Download a file | `GET /download/{fileName}` |
| Upload (raw body, simplest for scripts) | `PUT /api/upload/{fileName}` with the file bytes as the body |
| Upload (multipart, what the web UI uses) | `POST /api/upload` with one or more `file` form fields |
| Delete a file | `DELETE /api/files/{fileName}` |

Examples (replace the host/port with yours):

```powershell
# Upload
Invoke-RestMethod -Method Put -Uri "http://192.168.1.23:5050/api/upload/report.pdf" -InFile "C:\report.pdf"

# List
Invoke-RestMethod -Uri "http://192.168.1.23:5050/api/files"
```

```bash
# Upload
curl -T report.pdf http://192.168.1.23:5050/api/upload/report.pdf

# Download
curl -O http://192.168.1.23:5050/download/report.pdf
```

## Notes

- Files are stored unencrypted on disk and served to anyone who can reach the PC on the
  network — only run this on a network you trust.
- Windows Firewall may prompt to allow the app through on first run; allow it for Private
  networks so other devices can connect.
