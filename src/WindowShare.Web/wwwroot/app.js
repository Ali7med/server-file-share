const dropzone = document.getElementById("dropzone");
const fileInput = document.getElementById("fileInput");
const browseButton = document.getElementById("browseButton");
const fileList = document.getElementById("fileList");
const fileCount = document.getElementById("fileCount");
const emptyState = document.getElementById("emptyState");
const uploadProgress = document.getElementById("uploadProgress");
const uploadProgressFill = document.getElementById("uploadProgressFill");
const uploadProgressLabel = document.getElementById("uploadProgressLabel");
const statusDot = document.getElementById("statusDot");
const hostNameEl = document.getElementById("hostName");
const addressList = document.getElementById("addressList");
const copyButton = document.getElementById("copyButton");

let isUploading = false;
let primaryAddress = location.origin;

browseButton.addEventListener("click", () => fileInput.click());
fileInput.addEventListener("change", () => {
  if (fileInput.files.length) {
    uploadFiles(fileInput.files);
    fileInput.value = "";
  }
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

dropzone.addEventListener("drop", (event) => {
  const files = event.dataTransfer?.files;
  if (files && files.length) {
    uploadFiles(files);
  }
});

copyButton.addEventListener("click", async () => {
  try {
    await navigator.clipboard.writeText(primaryAddress);
    const original = copyButton.textContent;
    copyButton.textContent = "Copied";
    setTimeout(() => (copyButton.textContent = original), 1400);
  } catch {
    // Clipboard access can be denied; the address is still visible to copy by hand.
  }
});

function uploadFiles(files) {
  const formData = new FormData();
  for (const file of files) {
    formData.append("file", file);
  }

  const request = new XMLHttpRequest();
  request.open("POST", "/api/upload");

  isUploading = true;
  uploadProgress.hidden = false;
  setProgress(0);

  request.upload.addEventListener("progress", (event) => {
    if (event.lengthComputable) {
      setProgress(Math.round((event.loaded / event.total) * 100));
    }
  });

  request.addEventListener("loadend", () => {
    isUploading = false;
    uploadProgress.hidden = true;
    refreshFiles();
  });

  request.send(formData);
}

function setProgress(percent) {
  uploadProgressFill.style.width = `${percent}%`;
  uploadProgressLabel.textContent = `${percent}%`;
}

async function refreshFiles() {
  if (isUploading) {
    return;
  }

  try {
    const response = await fetch("/api/files");
    const files = await response.json();
    renderFiles(files);
  } catch {
    // Network hiccup: keep showing the last known list, try again on the next tick.
  }
}

function renderFiles(files) {
  fileList.innerHTML = "";
  fileCount.textContent = files.length ? `${files.length} file${files.length === 1 ? "" : "s"}` : "";
  emptyState.hidden = files.length > 0;

  for (const file of files) {
    fileList.appendChild(buildFileRow(file));
  }
}

function buildFileRow(file) {
  const row = document.createElement("li");
  row.className = "file-row";

  const icon = document.createElement("div");
  icon.className = "file-row__icon";
  icon.textContent = extensionBadge(file.name);

  const info = document.createElement("div");
  info.className = "file-row__info";

  const name = document.createElement("div");
  name.className = "file-row__name";
  name.title = file.name;
  name.textContent = file.name;

  const meta = document.createElement("div");
  meta.className = "file-row__meta";
  meta.textContent = `${formatSize(file.size)} · ${formatDate(file.modifiedUtc)}`;

  info.append(name, meta);

  const actions = document.createElement("div");
  actions.className = "file-row__actions";

  const downloadLink = document.createElement("a");
  downloadLink.className = "icon-button";
  downloadLink.href = file.url;
  downloadLink.title = "Download";
  downloadLink.textContent = "↓";

  const deleteButton = document.createElement("button");
  deleteButton.className = "icon-button icon-button--danger";
  deleteButton.title = "Delete";
  deleteButton.textContent = "×";
  deleteButton.addEventListener("click", () => deleteFile(file.name));

  actions.append(downloadLink, deleteButton);
  row.append(icon, info, actions);
  return row;
}

async function deleteFile(name) {
  if (!confirm(`Delete "${name}"?`)) {
    return;
  }

  await fetch(`/api/files/${encodeURIComponent(name)}`, { method: "DELETE" });
  refreshFiles();
}

function extensionBadge(name) {
  const dotIndex = name.lastIndexOf(".");
  const extension = dotIndex >= 0 ? name.slice(dotIndex + 1) : "";
  return extension.slice(0, 3).toUpperCase() || "?";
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
  const date = new Date(isoString);
  return date.toLocaleString(undefined, {
    month: "short",
    day: "numeric",
    hour: "numeric",
    minute: "2-digit",
  });
}

async function loadInfo() {
  try {
    const response = await fetch("/api/info");
    const info = await response.json();

    hostNameEl.textContent = info.hostName;
    addressList.innerHTML = "";

    const addresses = info.addresses.length ? info.addresses : ["localhost"];
    for (const address of addresses) {
      const item = document.createElement("div");
      item.className = "address-list__item";
      item.textContent = `http://${address}:${info.port}`;
      addressList.appendChild(item);
    }

    primaryAddress = `http://${addresses[0]}:${info.port}`;
    statusDot.classList.add("status-dot--online");
    statusDot.title = "Reachable on your network";
  } catch {
    statusDot.title = "Could not reach the server";
  }
}

loadInfo();
refreshFiles();
setInterval(refreshFiles, 4000);
