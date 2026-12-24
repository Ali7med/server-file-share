const $ = (id) => document.getElementById(id);

const dropzone = $("dropzone");
const fileInput = $("fileInput");
const fileList = $("fileList");
const uploadList = $("uploadList");
const machine = $("machine");
const otherAddresses = $("otherAddresses");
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
let primaryAddress = location.origin;
$("primaryAddress").textContent = primaryAddress;

/* Choosing files */

// The button inside has no handler of its own: its click bubbles up, so the picker opens once.
dropzone.addEventListener("click", () => fileInput.click());
fileInput.addEventListener("change", () => {
  addFiles([...fileInput.files]);
  fileInput.value = "";
});

const isFileDrag = (event) => event.dataTransfer?.types.includes("Files");
let dragTimer;

function highlightDropzone(active) {
  clearTimeout(dragTimer);
  dropzone.classList.toggle("dropzone--active", active);
}

// dragover repeats for as long as the drag is over the page. Letting the highlight expire avoids
// dragleave, which also fires on every child element and never fires for one that was just removed.
["dragenter", "dragover"].forEach((eventName) =>
  window.addEventListener(eventName, (event) => {
    if (isFileDrag(event)) {
      event.preventDefault();
      event.dataTransfer.dropEffect = "copy";
      highlightDropzone(true);
      dragTimer = setTimeout(highlightDropzone, 600, false);
    }
  })
);

window.addEventListener("drop", (event) => {
  if (!isFileDrag(event)) {
    return;
  }

  event.preventDefault();
  highlightDropzone(false);

  const isFolder = [...event.dataTransfer.items]
    .filter((item) => item.kind === "file")
    .map((item) => item.webkitGetAsEntry?.()?.isDirectory);
  if (isFolder.includes(true)) {
    showToast("Folders can't be uploaded. Open the folder and drop the files inside it.", "error");
  }
  addFiles([...event.dataTransfer.files].filter((_, index) => !isFolder[index]));
});

/* Upload queue */

const MAX_PAUSES = 5;

// A job is checking, waiting, sending, paused or failed. Finished and cancelled ones leave the list.
let jobs = [];
let isSending = false;
let batch = newBatch();

$("retryAllButton").addEventListener("click", () => {
  admit(jobs.filter(isFailed));
  $("cancelAllButton").focus();
});
$("cancelAllButton").addEventListener("click", () => {
  const pending = jobs.filter((job) => !isFailed(job));
  (pending.length ? pending : jobs).forEach(removeJob);
});

window.addEventListener("beforeunload", (event) => {
  if (!jobs.every(isFailed)) {
    event.preventDefault();
    event.returnValue = "";
  }
});

function newBatch() {
  return { shared: 0, renamed: [], failed: new Set() };
}

function isFailed(job) {
  return job.state === "failed";
}

function addFiles(files) {
  if (!files.length) {
    return;
  }

  const added = files.map(createJob);
  jobs.push(...added);
  uploadList.append(...added.map((job) => job.row));
  announce(`Uploading ${countFiles(files.length)}`);
  admit(added);
}

function createJob(file) {
  const job = { file };
  // Retry hides itself, so hand its keyboard focus on.
  job.retry = smallButton("Retry", () => {
    admit([job]);
    job.cancel.focus();
  });
  job.cancel = smallButton("Cancel", () => removeJob(job));
  job.row = buildRow({ title: file.name, meta: "", actions: [job.retry, job.cancel] });
  job.meta = job.row.querySelector(".file-row__meta");
  job.bar = element("div", "progress");
  job.fill = element("div", "progress__fill");
  job.bar.append(job.fill);
  job.meta.after(job.bar);
  return job;
}

// The server enforces these limits too, but it can only refuse by cutting the connection mid-upload.
async function admit(candidates) {
  candidates.forEach((job) => {
    batch.failed.delete(job);
    setState(job, "checking", "Waiting");
  });
  await loadInfo();

  // What the server has already received is no longer part of availableBytes.
  const queuedBytes = jobs
    .filter((job) => job.state === "waiting" || job.state === "sending" || job.state === "paused")
    .reduce((sum, job) => sum + job.file.size - (job.state === "sending" ? job.sent : 0), 0);
  let room = (info?.availableBytes ?? Infinity) - queuedBytes;

  for (const job of candidates.filter((job) => jobs.includes(job))) {
    const problem = findProblem(job.file, room);
    if (problem) {
      failJob(job, problem);
    } else {
      room -= job.file.size;
      setState(job, "waiting", "Waiting");
    }
  }

  runQueue();
}

function findProblem(file, room) {
  const extension = file.name.slice(file.name.lastIndexOf(".")).toLowerCase();
  if (info?.blockedExtensions.some((item) => item.toLowerCase() === extension)) {
    return `${extension} files can't be uploaded to this share.`;
  }
  if (info && file.size > info.maxUploadBytes) {
    return `This file is ${formatSize(file.size)}. The limit is ${formatSize(info.maxUploadBytes)} per file.`;
  }
  if (file.size > room) {
    return `Not enough space: ${info.hostName} can take ${formatSize(Math.max(0, room))} more.`;
  }
  return null;
}

async function runQueue() {
  if (isSending) {
    return;
  }

  isSending = true;
  let job;
  while ((job = jobs.find(({ state }) => state === "waiting"))) {
    await uploadJob(job);
  }
  isSending = false;

  // Files still being checked start the queue again and finish the batch themselves.
  if (!jobs.some(({ state }) => state === "checking")) {
    reportBatch();
  }
}

async function uploadJob(job) {
  for (let pauses = 0; ; pauses++) {
    // Ask first: a 429 in the middle of a large upload cuts the connection, and its reason is lost.
    const wait = (await loadInfo())?.retryAfterSeconds;
    if (!jobs.includes(job)) {
      return;
    }
    if (wait && pauses < MAX_PAUSES) {
      await pauseJob(job, wait);
      continue;
    }

    const request = await sendFile(job);
    if (!jobs.includes(job)) {
      return;
    }

    if (request.status === 200) {
      batch.shared += 1;
      const savedName = request.response?.name ?? job.file.name;
      if (savedName !== job.file.name) {
        batch.renamed.push(`${job.file.name} was saved as ${savedName}`);
      }
      removeJob(job);
      refreshFiles();
      return;
    }

    if (request.status !== 429 || pauses === MAX_PAUSES) {
      const fallback = request.status
        ? `The server refused this (${request.status}).`
        : "The upload was interrupted. Check the connection and try again.";
      failJob(job, request.response?.error ?? fallback);
      return;
    }

    await pauseJob(job, Math.min(Number(request.getResponseHeader("Retry-After")) || 60, 300));
    if (!jobs.includes(job)) {
      return;
    }
  }
}

function sendFile(job) {
  return new Promise((resolve) => {
    const request = new XMLHttpRequest();
    job.request = request;
    request.open("PUT", `/api/upload/${encodeURIComponent(job.file.name)}`);
    request.setRequestHeader("X-Client-Id", clientId);
    request.responseType = "json";

    setProgress(job, 0);
    request.upload.addEventListener("progress", (event) => {
      if (event.lengthComputable) {
        setProgress(job, event.loaded);
      }
    });
    request.upload.addEventListener("load", () => {
      setProgress(job, job.file.size);
      setState(job, "sending", `100%, ${info?.hostName ?? "the server"} is finishing`);
    });
    request.addEventListener("loadend", () => resolve(request));
    request.send(job.file);
  });
}

async function pauseJob(job, seconds) {
  const resumeAt = Date.now() + seconds * 1000;
  announce(`Too many uploads at once. Continuing in ${seconds} seconds.`);

  let left = seconds;
  while (left > 0 && jobs.includes(job)) {
    setState(job, "paused", `Too many uploads at once. Continues in ${left} s`);
    await new Promise((resolve) => setTimeout(resolve, 1000));
    left = Math.ceil((resumeAt - Date.now()) / 1000);
  }
}

function setProgress(job, sent) {
  job.sent = sent;
  const percent = Math.floor((sent / (job.file.size || 1)) * 100);
  job.fill.style.width = `${percent}%`;
  setState(job, "sending", `${percent}% of ${formatSize(job.file.size)}`);
}

function setState(job, state, text) {
  job.state = state;
  job.meta.textContent = text;
  job.bar.hidden = state !== "sending";
  job.retry.hidden = state !== "failed";
  job.cancel.textContent = state === "failed" ? "Dismiss" : "Cancel";
  job.row.classList.toggle("file-row--failed", state === "failed");
  renderUploads();
}

function failJob(job, reason) {
  job.error = reason;
  batch.failed.add(job);
  setState(job, "failed", reason);
}

function removeJob(job) {
  jobs = jobs.filter((other) => other !== job);
  batch.failed.delete(job);
  job.request?.abort();

  const focused = document.activeElement;
  const hadFocus = $("uploads").contains(focused);
  job.row.remove();
  renderUploads();
  if (hadFocus && !focused.offsetParent) { // Removed with its row, or hidden with the header.
    (jobs[0]?.cancel ?? $("browseButton")).focus();
  }
}

function renderUploads() {
  const failed = jobs.filter(isFailed).length;
  const pending = jobs.length - failed;
  $("uploads").hidden = jobs.length === 0;
  $("uploadsHeader").hidden = jobs.length < 2;
  $("uploadsSummary").textContent = pending
    ? `Uploading, ${countFiles(pending)} to go`
    : `${countFiles(failed)} not shared`;
  $("retryAllButton").hidden = failed < 2;
  $("cancelAllButton").textContent = pending ? "Cancel all" : "Dismiss all";
}

function reportBatch() {
  const { shared, renamed, failed } = batch;
  batch = newBatch();
  if (!shared && !failed.size) {
    return;
  }

  const parts = [];
  if (shared) {
    parts.push(`${countFiles(shared)} shared`);
  }
  if (renamed.length) {
    parts.push(renamed.length > 3 ? `${renamed.length} were saved under a new name` : renamed.join(". "));
  }
  if (failed.size) {
    const [first] = failed;
    parts.push(failed.size === 1 ? `${first.file.name} was not shared: ${first.error}` : `${countFiles(failed.size)} not shared`);
  }
  showToast(parts.join(". "), failed.size ? "error" : "info");
}

// For screen readers: the start and the pauses. Percentages stay silent and the end arrives as a toast.
function announce(text) {
  $("announcer").textContent = text;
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

const refreshFiles = coalesce(async () => {
  const latest = await getJson("/api/files");
  if (latest && (JSON.stringify(latest) !== JSON.stringify(files) || !latest.length)) {
    files = latest;
    renderFiles();
  }
});

function renderFiles() {
  $("fileCount").textContent = files.length ? countFiles(files.length) : "";
  $("emptyState").hidden = files.length > 0;
  fileList.hidden = files.length === 0;
  replaceRows(fileList, [...files].sort(sorters[sortSelect.value]).map(buildFileRow));
}

function buildFileRow(file) {
  const download = element("a", "icon-button", "\u2193");
  download.href = file.url;
  download.title = "Download";
  download.setAttribute("aria-label", `Download ${file.name}`);

  return buildRow({
    key: file.name,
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

const refreshTexts = coalesce(async () => {
  const texts = await getJson("/api/texts");
  if (!texts) {
    return;
  }

  textList.hidden = texts.length === 0;
  replaceRows(textList, texts.map(buildTextRow));
});

function buildTextRow(entry) {
  const copy = smallButton("Copy", () => copyWithFeedback(copy, entry.text));

  return buildRow({
    key: entry.id,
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

const wideScreen = matchMedia("(min-width: 761px)");
const matchScreen = () => (machine.open = wideScreen.matches);
wideScreen.addEventListener("change", matchScreen);
matchScreen();

// Scrolling by hand keeps #machine out of the URL, where it would jump past the files on every reload.
$("addDeviceLink").addEventListener("click", (event) => {
  event.preventDefault();
  machine.open = true;
  machine.scrollIntoView();
  machine.querySelector("summary").focus({ preventScroll: true });
});
copyButton.addEventListener("click", () => copyWithFeedback(copyButton, primaryAddress));

// Keeps the last known info when the server can't be reached, but returns only a fresh answer.
async function loadInfo() {
  const latest = await getJson("/api/info");
  info = latest ?? info;
  return latest;
}

async function showMachine() {
  await loadInfo();
  if (!info) {
    return;
  }

  $("hostName").textContent = info.hostName;

  // The address this page was opened with is known to work, so prefer it over a guess.
  const best = info.addresses.includes(location.hostname) ? location.hostname : info.addresses[0];
  if (best) {
    selectAddress(best);
  }
}

function selectAddress(address) {
  primaryAddress = `http://${address}:${info.port}`;
  $("primaryAddress").textContent = primaryAddress;

  const others = info.addresses.filter((other) => other !== address);
  otherAddresses.hidden = others.length === 0;
  otherAddresses.open = false;
  $("addressList").replaceChildren(
    ...others.map((other) => {
      const button = element("button", "address-list__item", `http://${other}:${info.port}`);
      button.type = "button";
      button.addEventListener("click", () => {
        selectAddress(other);
        otherAddresses.querySelector("summary").focus();
      });
      return button;
    })
  );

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
      $("connectionLabel").textContent = "Connected to";
      refreshFiles();
      refreshTexts();
      return;
    }

    activity.kind.startsWith("text") ? refreshTexts() : refreshFiles();

    if (activity.clientId === clientId) {
      return;
    }

    if (activity.kind === "file-added") {
      noteSharedFile(activity);
      return;
    }

    const messages = {
      "file-removed": `${activity.from} deleted ${activity.name}`,
      "text-added": `${activity.from} shared some text`,
    };
    if (messages[activity.kind]) {
      showToast(messages[activity.kind]);
    }
  });

  events.addEventListener("error", () => {
    statusDot.classList.remove("status-dot--online");
    statusDot.title = "Disconnected, trying again";
    $("connectionLabel").textContent = "Reconnecting to";
  });
}

// One toast per device: it waits for a pause between files and, while still visible, keeps counting.
const bursts = new Map();

function noteSharedFile({ from, name }) {
  const burst = bursts.get(from) ?? { count: 0 };
  bursts.set(from, burst);
  burst.count += 1;

  clearTimeout(burst.timer);
  burst.timer = setTimeout(() => {
    burst.toast?.remove();
    burst.toast = showToast(`${from} shared ${burst.count === 1 ? name : countFiles(burst.count)}`);
    burst.timer = setTimeout(() => bursts.delete(from), 5000);
  }, 1000);
}

function showToast(text, kind = "info") {
  const toast = element("div", `toast toast--${kind}`, text);
  toast.dir = "auto";
  $("toasts").append(toast);
  setTimeout(() => toast.remove(), kind === "error" ? 9000 : 5000);
  return toast;
}

/* Helpers */

// Runs one refresh at a time and folds any calls made meanwhile into a single extra run.
function coalesce(refresh) {
  let running = false;
  let again = false;
  return async () => {
    again = true;
    if (running) {
      return;
    }

    running = true;
    while (again) {
      again = false;
      await refresh();
    }
    running = false;
  };
}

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

// Rebuilding a list drops keyboard focus, so give it back to the same row or the one that took its place.
function replaceRows(list, rows) {
  const oldRows = [...list.children];
  const index = oldRows.findIndex((row) => row.contains(document.activeElement));
  const controls = (row) => [...(row?.querySelectorAll("a, button") ?? [])];
  const position = controls(oldRows[index]).indexOf(document.activeElement);

  list.replaceChildren(...rows);
  if (index >= 0) {
    const row = rows.find((row) => row.dataset.key === oldRows[index].dataset.key) ?? rows[index] ?? rows.at(-1);
    (controls(row)[position] ?? $("browseButton")).focus({ preventScroll: true });
  }
}

function buildRow({ key, badge, title, meta, actions }) {
  const row = element("li", "file-row");
  row.dataset.key = key;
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

function smallButton(label, onClick) {
  const button = element("button", "ghost-button ghost-button--small", label);
  button.type = "button";
  button.addEventListener("click", onClick);
  return button;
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

function countFiles(count) {
  return `${count} file${count === 1 ? "" : "s"}`;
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
