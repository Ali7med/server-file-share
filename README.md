# WindowShare

[![GitHub](https://img.shields.io/badge/GitHub-Ali7med%2Fserver--file--share-181717?logo=github&logoColor=white)](https://github.com/Ali7med/server-file-share)

Turns a Windows PC into a drop point for files and text on your local network. Run it on
the PC, open the printed address (or scan the QR code) on a phone, tablet or laptop, and
share both ways from the browser. Nothing to install on the other devices, no account, no
cloud.

## Run it

**From source.** Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0),
get this repository, and double-click [start.bat](start.bat). It builds the app, starts it
on port 5000 and opens your browser. The window lists the addresses for other devices:

```
Open one of these addresses on any device on this network:
  http://localhost:5000   (this PC only)
  http://192.168.1.23:5000
```

**On a PC without .NET.** Build a ready-to-run zip on a PC that has the SDK:

```powershell
powershell -ExecutionPolicy Bypass -File publish.ps1
```

Copy `dist\WindowShare-win-x64.zip` to the other PC (64-bit Windows), extract it, and
double-click `start.bat` inside.

## Options

Add these after `start.bat` or after `dotnet run --project src/WindowShare.Web --`, for
example `start.bat --port 8080 --folder "D:\Shared"`.

| Flag | Default | Meaning |
| --- | --- | --- |
| `--port` | `5000` | Port to listen on |
| `--folder` | `Documents\WindowShare` | Folder that holds the shared files |
| `--max-upload-gb` | `10` | Largest single upload |
| `--min-free-gb` | `1` | Refuse uploads that would leave less free disk space than this |
| `--rate-limit` | `300` | Uploads, deletes and shared texts allowed per device per minute |
| `--blocked-extensions` | `.exe,.msi,.bat,.cmd,.com,.scr,.pif,.ps1,.vbs,.vbe,.wsf,.hta,.lnk,.reg` | File types that can't be uploaded. Replaces the whole list; `--blocked-extensions=` with nothing after it allows everything |
| `--cors-origins` | none | Other websites that may call the API from a browser, e.g. `https://app.example.com`. `*` allows every website |
| `--allowed-hosts` | none | Extra names the PC may be opened by, e.g. `files.lan`. Its IP addresses, `localhost`, its computer name and `<name>.local` always work. No `*` here |
| `--open` | off (`start.bat` turns it on; `--open=false` turns it off again) | Open the browser on this PC once the app is running |

Lists are separated by commas.

## Before you share

- **Trust.** There are no accounts and no encryption. Anyone who can reach the PC on the
  network can see, download, upload and delete everything in the folder, so only run it on
  a network you trust.
- **File types.** Programs and scripts can't be uploaded by default, but nothing is scanned, so
  still be careful with what you open. Files you put in the folder yourself aren't checked.
- **Firewall.** Windows asks on the first run whether to let the app through. Allow it for
  *private* networks, otherwise other devices can't connect.

## Use it from a script

```bash
curl -T report.pdf http://192.168.1.23:5000/api/upload/
```

[DOCS.md](DOCS.md) has the full HTTP API and the notes for working on the code.
