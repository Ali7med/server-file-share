const $ = (id) => document.getElementById(id);

const dropzone = $("dropzone");
const fileInput = $("fileInput");
const fileList = $("fileList");
const uploadProgress = $("uploadProgress");
const addressList = $("addressList");
const copyButton = $("copyButton");
const textForm = $("textForm");
const textInput = $("textInput");
const textList = $("textList");
const sortSelect = $("sortSelect");
const statusDot = $("statusDot");

// crypto.randomUUID only exists on https or localhost, and phones open this page over plain http.
const clientId = Math.random().toString(36).slice(2) + Date.now().toString(36);

const sorters = {
  newest: (a, b) => b.modifiedUtc.localeCompare(a.modifiedUtc),
  name: (a, b) => a.name.localeCompare(b.name, undefined, { numeric: true, sensitivity: "base" }),
  largest: (a, b) => b.size - a.size,
};

let files = [];
let info = null;
let isUploading = false;
let primaryAddress = location.origin;

/* Uploading files */

$("browseButton").addEventListener("click", () => fileInput.click());
fileInput.addEventListener("change", () => {
  uploadFiles([...fileInput.files]);
  fileInput.value = "";
});

["dragenter", "dragover"].forEach((eventName) =>
  dropzone.addEventListener(eventName, (event) => {
    event.preventDefault();
    dropzone.classList.add("dropzone--active");
  })
);

["dragleave", "drop"].forEach((eventName) =>
  dropzone.addEventListener(eventName, (event) => {
    event.preventDefault();
    dropzone.classList.remove("dropzone--active");
  })
);

dropzone.addEventListener("drop", (event) => uploadFiles([...event.dataTransfer.files]));

async function uploadFiles(candidates) {
  if (!candidates.length) {
    return;
  }

  if (isUploading) {
    showToast("Wait for the current upload to finish first.", "error");
    return;
  }

  isUploading = true;
  await loadInfo();
  const accepted = candidates.filter(isAllowedType);
  if (!accepted.length || !fitsLimits(accepted)) {
    isUploading = false;
    return;
  }

  const formData = new FormData();
  accepted.forEach((file) => formData.append("file", file));

  const request = new XMLHttpRequest();
  request.open("POST", "/api/upload");
  request.setRequestHeader("X-Client-Id", clientId);
  request.responseType = "json";

  setProgress(0);
  uploadProgress.hidden = false;

  request.upload.addEventListener("progress", (event) => {
    if (event.lengthComputable) {
      setProgress(Math.round((event.loaded / event.total) * 100));
    }
  });

  request.addEventListener("loadend", () => {
    isUploading = false;
    uploadProgress.hidden = true;

    const result = request.response;
    (result?.rejected ?? []).forEach((item) => showToast(`${item.name}: ${item.error}`, "error"));
    if (request.status !== 200 && !result?.rejected?.length) {
      showToast(result?.error ?? "The upload was interrupted. Check the connection and try again.", "error");
    }

    refreshFiles();
  });

  request.send(formData);
}

function isAllowedType(file) {
  const extension = file.name.slice(file.name.lastIndexOf(".")).toLowerCase();
  const blocked = info?.blockedExtensions.some((item) => item.toLowerCase() === extension);
  if (blocked) {
    showToast(`${file.name}: ${extension} files can't be uploaded to this share.`, "error");
  }
  return !blocked;
}

// The server enforces these too, but it can only refuse by cutting the connection mid-upload.
function fitsLimits(accepted) {
  const total = accepted.reduce((sum, file) => sum + file.size, 0);
  if (info && total > info.maxUploadBytes) {
    showToast(`That's ${formatSize(total)}. One upload can be at most ${formatSize(info.maxUploadBytes)}.`, "error");
    return false;
  }
  if (info?.availableBytes != null && total > info.availableBytes) {
    showToast(`Not enough space: ${info.hostName} can take ${formatSize(info.availableBytes)} more.`, "error");
    return false;
  }
  return true;
}

function setProgress(percent) {
  $("uploadProgressFill").style.width = `${percent}%`;
  $("uploadProgressLabel").textContent = `${percent}%`;
}

/* File list */

sortSelect.value = localStorage.getItem("sort") ?? "newest";
if (!sortSelect.value) {
  sortSelect.value = "newest";
}
sortSelect.addEventListener("change", () => {
  localStorage.setItem("sort", sortSelect.value);
  renderFiles();
});

async function refreshFiles() {
  const latest = await getJson("/api/files");
  if (latest && (JSON.stringify(latest) !== JSON.stringify(files) || !latest.length)) {
    files = latest;
    renderFiles();
  }
}

function renderFiles() {
  $("fileCount").textContent = files.length ? `${files.length} file${files.length === 1 ? "" : "s"}` : "";
  $("emptyState").hidden = files.length > 0;
  fileList.hidden = files.length === 0;
  fileList.replaceChildren(...[...files].sort(sorters[sortSelect.value]).map(buildFileRow));
}

function buildFileRow(file) {
  const download = element("a", "icon-button", "\u2193");
  download.href = file.url;
  download.title = "Download";
  download.setAttribute("aria-label", `Download ${file.name}`);

  return buildRow({
    badge: extensionBadge(file.name),
    title: file.name,
    meta: `${formatSize(file.size)}, ${formatDate(file.modifiedUtc)}`,
    actions: [download, removeButton(`Delete ${file.name}`, () => deleteFile(file.name))],
  });
}

async function deleteFile(name) {
  if (!confirm(`Delete "${name}"?`)) {
    return;
  }

  await send("DELETE", `/api/files/${encodeURIComponent(name)}`);
  refreshFiles();
}

/* Shared text */

textForm.addEventListener("submit", async (event) => {
  event.preventDefault();
  if (!textInput.value.trim()) {
    textInput.focus();
    return;
  }

  if (await send("POST", "/api/texts", { text: textInput.value })) {
    textInput.value = "";
    refreshTexts();
  }
});

textInput.addEventListener("keydown", (event) => {
  if (event.key === "Enter" && (event.ctrlKey || event.metaKey)) {
    textForm.requestSubmit();
  }
});

async function refreshTexts() {
  const texts = await getJson("/api/texts");
  if (!texts) {
    return;
  }

  textList.hidden = texts.length === 0;
  textList.replaceChildren(...texts.map(buildTextRow));
}

function buildTextRow(entry) {
  const copy = element("button", "ghost-button ghost-button--small", "Copy");
  copy.type = "button";
  copy.addEventListener("click", () => copyWithFeedback(copy, entry.text));

  return buildRow({
    title: entry.text,
    meta: `${entry.from}, ${formatDate(entry.sharedUtc)}`,
    actions: [
      copy,
      removeButton("Delete this text", async () => {
        await send("DELETE", `/api/texts/${entry.id}`);
        refreshTexts();
      }),
    ],
  });
}

/* This machine */

copyButton.addEventListener("click", () => copyWithFeedback(copyButton, primaryAddress));

async function loadInfo() {
  info = (await getJson("/api/info")) ?? info;
}

async function showMachine() {
  await loadInfo();
  if (!info) {
    return;
  }

  $("hostName").textContent = info.hostName;
  addressList.replaceChildren(
    ...info.addresses.map((address) => {
      const button = element("button", "address-list__item", `http://${address}:${info.port}`);
      button.type = "button";
      button.dataset.address = address;
      button.addEventListener("click", () => selectAddress(address));
      return button;
    })
  );

  // The address this page was opened with is known to work, so prefer it over a guess.
  const best = info.addresses.includes(location.hostname) ? location.hostname : info.addresses[0];
  if (best) {
    selectAddress(best);
  }
}

function selectAddress(address) {
  primaryAddress = `http://${address}:${info.port}`;
  for (const item of addressList.children) {
    item.setAttribute("aria-pressed", item.dataset.address === address);
  }

  const qrCode = $("qrCode");
  qrCode.src = `/api/qr/${address}`;
  qrCode.alt = `QR code that opens ${primaryAddress}`;
  qrCode.hidden = false;
}

/* Live activity */

function listenForActivity() {
  const events = new EventSource("/api/events");

  events.addEventListener("message", (message) => {
    const activity = JSON.parse(message.data);
    if (activity.kind === "connected") {
      statusDot.classList.add("status-dot--online");
      statusDot.title = "Connected";
      refreshFiles();
      refreshTexts();
      return;
    }

    activity.kind.startsWith("text") ? refreshTexts() : refreshFiles();

    const messages = {
      "file-added": `${activity.from} shared ${activity.name}`,
      "file-removed": `${activity.from} deleted ${activity.name}`,
      "text-added": `${activity.from} shared some text`,
    };
    if (activity.clientId !== clientId && messages[activity.kind]) {
      showToast(messages[activity.kind]);
    }
  });

  events.addEventListener("error", () => {
    statusDot.classList.remove("status-dot--online");
    statusDot.title = "Disconnected, trying again";
  });
}

function showToast(text, kind = "info") {
  const toast = element("div", `toast toast--${kind}`, text);
  toast.dir = "auto";
  $("toasts").append(toast);
  setTimeout(() => toast.remove(), kind === "error" ? 9000 : 5000);
}

/* Helpers */

async function getJson(url) {
  try {
    const response = await fetch(url);
    return response.ok ? await response.json() : null;
  } catch {
    return null;
  }
}

async function send(method, url, body) {
  let error = "Can't reach the server. Check the connection and try again.";
  try {
    const response = await fetch(url, {
      method,
      headers: { "X-Client-Id": clientId, ...(body && { "Content-Type": "application/json" }) },
      body: body && JSON.stringify(body),
    });
    // A 404 on delete means someone else already removed it, which is the outcome we wanted.
    if (response.ok || (method === "DELETE" && response.status === 404)) {
      return true;
    }
    error = (await response.json().catch(() => null))?.error ?? `The server refused this (${response.status}).`;
  } catch {
    // Keep the connection message.
  }
  showToast(error, "error");
  return false;
}

async function copyWithFeedback(button, text) {
  const original = button.dataset.label ?? button.textContent;
  button.dataset.label = original;
  button.textContent = (await copyText(text)) ? "Copied" : "Copy failed";
  setTimeout(() => (button.textContent = original), 1400);
}

async function copyText(text) {
  if (navigator.clipboard) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch {
      // Fall through to the older way.
    }
  }

  // navigator.clipboard is missing on plain http, which is how every other device opens this page.
  const holder = element("textarea", "offscreen");
  holder.value = text;
  holder.readOnly = true;
  document.body.append(holder);
  holder.select();
  const copied = document.execCommand("copy");
  holder.remove();
  return copied;
}

function element(tag, className, text = "") {
  const node = document.createElement(tag);
  node.className = className;
  node.textContent = text;
  return node;
}

function buildRow({ badge, title, meta, actions }) {
  const row = element("li", "file-row");
  const details = element("div", "file-row__info");
  const name = element("div", "file-row__name", title);
  name.title = title;
  name.dir = "auto";
  details.append(name, element("div", "file-row__meta", meta));

  const actionBar = element("div", "file-row__actions");
  actionBar.append(...actions);

  if (badge) {
    row.append(element("div", "file-row__icon", badge));
  }
  row.append(details, actionBar);
  return row;
}

function removeButton(label, onClick) {
  const button = element("button", "icon-button icon-button--danger", "\u00d7");
  button.type = "button";
  button.title = "Delete";
  button.setAttribute("aria-label", label);
  button.addEventListener("click", onClick);
  return button;
}

function extensionBadge(name) {
  const dotIndex = name.lastIndexOf(".");
  const extension = dotIndex >= 0 ? name.slice(dotIndex + 1) : "";
  return extension.slice(0, 4).toUpperCase() || "?";
}

function formatSize(bytes) {
  if (bytes < 1024) return `${bytes} B`;
  const units = ["KB", "MB", "GB", "TB"];
  let value = bytes / 1024;
  let unitIndex = 0;
  while (value >= 1024 && unitIndex < units.length - 1) {
    value /= 1024;
    unitIndex += 1;
  }
  return `${value.toFixed(value < 10 ? 1 : 0)} ${units[unitIndex]}`;
}

function formatDate(isoString) {
  return new Date(isoString).toLocaleString(undefined, {
    month: "short",
    day: "numeric",
    hour: "numeric",
    minute: "2-digit",
  });
}

showMachine();
refreshFiles();
refreshTexts();
listenForActivity();

// Uploads arrive through live events; this catches files the host drops straight into the folder.
setInterval(refreshFiles, 10000);
