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
  http://localhost:5000   (this PC only)
  http://192.168.1.23:5000
```

Open one of the `192.168.x.x` addresses on another device connected to the same Wi-Fi /
router to upload and download files.

## Options

| Flag | Default | Meaning |
| --- | --- | --- |
| `--port <n>` | `5000` | TCP port to listen on |
| `--folder <path>` | `Documents\WindowShare` | Folder holding shared files |
| `--max-upload-gb <n>` | `10` | Largest single upload |
| `--min-free-gb <n>` | `1` | Refuse uploads that would leave less free disk space than this |
| `--rate-limit <n>` | `300` | Uploads, deletes and shared texts allowed per device per minute |
| `--blocked-extensions <list>` | `.exe,.msi,.bat,.cmd,.com,.scr,.pif,.ps1,.vbs,.vbe,.wsf,.hta,.lnk,.reg` | File types that can't be uploaded. Pass `""` to allow everything |
| `--cors-origins <list>` | none | Other websites whose pages may call the API, e.g. `http://192.168.1.50:3000`. `*` allows any site |

With `dotnet run`, put them after `--`:

```powershell
dotnet run --project src/WindowShare.Web -- --port 8080 --folder "D:\Shared"
```

## API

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

Examples (replace the host/port with yours):

```powershell
# Upload
Invoke-RestMethod -Method Put -Uri "http://192.168.1.23:5000/api/upload/report.pdf" -InFile "C:\report.pdf"

# List
Invoke-RestMethod -Uri "http://192.168.1.23:5000/api/files"
```

```bash
# Upload
curl -T report.pdf http://192.168.1.23:5000/api/upload/report.pdf

# Download
curl -O http://192.168.1.23:5000/download/report.pdf
```

## Notes

- Files are stored unencrypted on disk and served to anyone who can reach the PC on the
  network — only run this on a network you trust.
- Windows Firewall may prompt to allow the app through on first run; allow it for Private
  networks so other devices can connect.
