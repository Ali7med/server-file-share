# WindowShare — Feature Plan

Based on research across LAN-share tools (LocalSend, Snapdrop, PairDrop, AirDrop, Send
Anywhere), cloud/self-hosted file platforms (Nextcloud, Seafile, FileBrowser, WeTransfer),
and security/reliability-focused tools (Syncthing, Resilio, Tailscale, dufs). Ranked by
value vs. effort for WindowShare's model specifically: no accounts, browser-only, one
Windows host, LAN-trust by design.

## Tier 0 — Fix now (security/correctness, not really "features")

These aren't new capabilities — they're gaps the research surfaced in what's already
shipped, and they're cheap to close:

1. **Restrict CORS and check the origin of writes.** (Shipped) It was `AllowAnyOrigin`,
   which combined with no auth meant *any website* a LAN device's browser had open could
   script uploads/deletes against WindowShare in the background (CSRF-style) and read the
   files. The web UI is same-origin, so CORS is now closed unless opted in with
   `--cors-origins`. Closing it only hides responses and blocks preflighted requests: a
   cross-site form POST still reaches the server, so writes from another `Origin` are also
   refused.
2. **Atomic writes.** (Shipped) Uploads now write to a temp file and are renamed into place
   on completion, instead of streaming directly to the final name. A concurrent download was
   never the problem, it got an error because the file was locked. The real damage was an
   interrupted `PUT`, which left a truncated file behind that looked complete.
3. **A sane upload cap + disk-space check.** (Shipped) The unlimited body size (added to
   fix the 30 MB default) should pair with a configurable ceiling and a "stop accepting uploads
   past N GB free" check — right now one bad upload can fill the host's disk.
4. **Basic rate limiting.** (Shipped) ASP.NET Core's built-in rate-limiting middleware, a
   fixed window per IP — a few lines, blocks accidental or deliberate flooding.

## Tier 1 — Quick wins (low effort, clearly worth it)

- **Sort the file list** (name/date/size) (Shipped) — almost free, already have the data.
- **QR code for the LAN URL** at startup/on the home page (Shipped, on the home page) —
  trivial, meaningfully lowers friction for "scan to open on your phone."
- **Clipboard/text sharing** (Shipped) — a textbox that shares a text snippet the same
  way a file does. Loved in PairDrop/LocalSend, very low effort here.
- **Upload/download toast notifications** across connected browsers (who uploaded what,
  just now) (Shipped, for everything except downloads) — a small SSE/WebSocket push, no
  accounts needed to show it.
- **Extension blocklist** for obviously dangerous files (`.exe`, `.bat`, `.ps1`, etc.)
  (Shipped) — cheap defense since downloaders trust the share blindly.

## Tier 2 — Medium effort, good value

- **Image thumbnails/previews** — the single most-cited reason people prefer
  WeTransfer-style tools over a bare file list; start with images only.
- **Download-as-ZIP** for multiple selected files — straightforward with
  `System.IO.Compression` over the flat folder.
- **Subfolders** — path-aware list/upload/delete endpoints over the same disk folder (no
  DB needed), with careful path-traversal guarding. Unlocks folder drag-drop too.
- **Read-only / upload-only mode** — a config flag that disables delete (or disables
  download) server-side; useful for a "drop box for guests" mode.
- **Simple shared-passphrase gate** — one passphrase, a session cookie once entered; a
  lightweight middle ground that keeps the "no accounts" pitch intact.
- **Minimal audit log** — IP + timestamp + filename per upload/delete to a local log
  file. No accounts needed for this to be useful.
- **Disk quota** — a configurable total-size ceiling for the shared folder.

## Tier 3 — Bigger investment

- **HTTPS via a self-signed cert generated on first run.** The most valuable security
  upgrade on this list (LAN ≠ safe-from-everyone-on-it), but real effort: cert
  generation, and every device has to click through a "not trusted" warning once.
- **Resumable/chunked uploads** (tus protocol) — meaningfully more reliable for very
  large files over flaky Wi-Fi, but needs chunk-tracking state and a client library
  (Uppy/tus-js-client). Biggest effort-to-value question mark on this list.
- **Named/recognizable devices** — a nickname set once (localStorage), shown in the
  host's activity log/toasts — gives a PairDrop-style trust layer without accounts.
- **Expiring and/or password-protected share links** — mainly useful if WindowShare is
  ever used for guest access beyond "whoever's already on this LAN."

## Explicitly out of scope

Full user accounts and per-file permissions, antivirus scanning, and WebRTC/cross-network
relay (Send Anywhere-style) all conflict with WindowShare's "zero-friction LAN drop
point" positioning, or need infrastructure disproportionate to the app's size. Revisit
only if the product's scope changes.

---

*Research sources: LocalSend protocol repo, PairDrop README, Snapdrop WebRTC explainer,
Apple AirDrop support docs, Nextcloud/Seafile/FileBrowser feature docs, tus.io protocol,
dufs README, WeTransfer vs. Dropbox/Google Drive comparisons.*
