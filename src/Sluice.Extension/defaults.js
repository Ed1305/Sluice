/** Settings before the user has saved any. Imported by background.js and options.js. */
export const DEFAULTS = {
  enabled: true,
  minSizeBytes: 0,
  extensions: [
    "zip", "rar", "7z", "tar", "gz", "bz2", "xz", "iso", "exe", "msi", "appx", "dmg",
    "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "epub",
    "mp3", "flac", "wav", "aac", "m4a", "ogg", "opus",
    "mp4", "mkv", "avi", "mov", "webm", "wmv", "flv", "m4v",
    "jpg", "jpeg", "png", "gif", "webp", "svg", "tiff",
    "apk", "deb", "rpm", "bin", "img"
  ],
  blockedHosts: [],
  // The floating "Download this video" button. overlay.js keeps its own copy of these two
  // defaults because a content script cannot import a module.
  overlayEnabled: true,
  overlayHiddenHosts: []
};
