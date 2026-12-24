# WindowShare for developers

How to run and use the app is in the [README](README.md), including every command-line
flag. This page covers the HTTP API and the code.

## HTTP API

Plain HTTP, no authentication. File names in a URL must be percent-encoded. Replace the
address in the examples with the one your PC prints.

| Action | Request | Success |
| --- | --- | --- |
| List files | `GET /api/files` | `[{ name, size, modifiedUtc, url }]`, newest first |
| Download | `GET /download/{fileName}` | The bytes, as an attachment. `Range` is supported (`206`), so downloads can resume |
| Upload one file | `PUT /api/upload/{fileName}`, the bytes as the body | `{ name, url }` |
| Upload several files | `POST /api/upload`, `multipart/form-data` with one or more file parts | `{ saved: [{ name, url }], rejected: [{ name, error }] }` |
| Delete a file | `DELETE /api/files/{fileName}` | `200`, no body |
| List texts | `GET /api/texts` | `[{ id, text, from, sharedUtc }]`, newest first |
| Share a text | `POST /api/texts` with JSON `{ "text": "..." }`, up to 100,000 characters | `{ id, text, from, sharedUtc }` |
| Delete a text | `DELETE /api/texts/{id}` | `200`, no body |
| About the host | `GET /api/info` | `{ hostName, port, addresses, maxUploadBytes, availableBytes, blockedExtensions, retryAfterSeconds }` |
| QR code | `GET /api/qr/{address}`, one of `addresses` above | A PNG that opens that address |
| Live activity | `GET /api/events` | A server-sent event stream, see below |

```bash
curl -T report.pdf http://192.168.1.23:5000/api/upload/report.pdf
curl -O http://192.168.1.23:5000/download/report.pdf
curl -X DELETE http://192.168.1.23:5000/api/files/report.pdf
```

```powershell
Invoke-RestMethod -Method Put -Uri "http://192.168.1.23:5000/api/upload/report.pdf" -InFile "C:\report.pdf"
```

### Uploads

- **Use the `name` in the response.** It can differ from the one you sent: an existing file
  is never overwritten (the new one becomes `report (1).pdf`), characters Windows can't
  store become `_`, and names that are too long are shortened with the extension kept.
- A file appears in the share only once it has arrived completely.
- The multipart form answers `200` when at least one file was saved, so check `rejected`.
  When none was, the status is that of the last refusal, with `error` next to the two lists.
  A form that is cut short or malformed answers `400`; `saved` lists the files that arrived before that.
- `availableBytes` is what can still be uploaded, after the reserve set by `--min-free-gb`.
  It is `null` when the shared folder is on a network drive.
- `retryAfterSeconds` is `0` when your device can upload now, and otherwise how long `--rate-limit`
  makes it wait. Asking does not count towards the limit.

### Errors

A refusal has a JSON body, `{ "error": "..." }`, with a message that can be shown to a person.
The body can be empty for a `404`, and for a text that was not sent as valid JSON (`400`, `415`).

| Status | When |
| --- | --- |
| `400` | The body is not what the endpoint expects |
| `403` | The request came from another website or through a host name that isn't allowed, or the file to delete is protected |
| `404` | No such file, text or address |
| `409` | The file to delete is in use |
| `413` | The upload is larger than `--max-upload-gb` |
| `415` | The file type is on the blocked list, or a text was not sent as `application/json` |
| `429` | Over `--rate-limit`. `Retry-After` says how many seconds to wait |
| `507` | Not enough free disk space on the host |

For `413`, `415`, `429` and `507` the server can answer before it has read the whole body, which some
clients report as a broken connection. Check the limits in `/api/info` before a large upload.

### Browser apps on other websites

CORS is closed by default, and a write (anything but `GET`, `HEAD` or `OPTIONS`) whose `Origin`
header names another site gets `403`. To let a web app in, start with
`--cors-origins https://app.example.com`. Scripts and command-line programs send no `Origin`
and need nothing.

Every request must also use a known `Host`: an IP address, `localhost`, the computer name,
`<computer name>.local`, or a name given with `--allowed-hosts`. This stops a hostile website
from pointing its own domain at the PC and passing as the share.

### Live activity

`/api/events` sends one JSON object per message: `{ kind, name, from, clientId }`.

- `kind` is `connected` (first message on every connection), `file-added`, `file-removed`,
  `text-added` or `text-removed`.
- `name` is the file name, `from` the address of the device, or the computer name for the host
  itself.
- `clientId` repeats the `X-Client-Id` header of the request that caused the event. Send a
  random value with your writes to recognise your own events.

Files the host copies straight into the folder raise no event.

## The code

```
start.bat                    Runs the published exe if it is next to it, otherwise the source
publish.ps1                  Makes dist\WindowShare and dist\WindowShare-win-x64.zip
src/WindowShare.Web/
  Program.cs                 Startup, request checks and all endpoints
  ShareStore.cs              The shared folder: names, saving, disk space, deleting
  TextBoard.cs               Shared texts, the last 50, in memory only
  EventHub.cs                Sends live activity to every open page
  wwwroot/                   The web page, plain HTML, CSS and JavaScript with no build step
tests/WindowShare.Tests/     xunit tests
```

There is no database: the folder is the state. It is kept small on purpose, so prefer adding
to these files over adding layers.

Uploads are written to `.uploading` inside the shared folder and renamed into place when
complete. It has to be on the same drive for the rename to be atomic. Leftovers are deleted at
startup.

```powershell
dotnet run --project src/WindowShare.Web -- --urls http://127.0.0.1:5000 --folder C:\Temp\share
dotnet test windowShare.slnx
```

`--urls` replaces `--port`. Listening on `127.0.0.1` only avoids the firewall question while
developing.

If a build fails because a file is locked, WindowShare is still running. Close its window first.
