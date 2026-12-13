# Changelog

All notable changes to Torifune are documented in this file. The format is based on Keep a Changelog, and releases use Semantic Versioning.

## [Unreleased]

## [1.1.0] - 2026-12-02

### Added (1.1.0)

- Independent, as-you-type filename search in the Video Management and video trimming tabs, with optional fuzzy (subsequence) matching
- Video trimming tab that lists the videos of the folder shared with the Video Management tab; selecting a list item opens it with local preview, start/end markers kept per video, and non-destructive MP4 export that adds the new clip to the list. Completed-tab items can also be opened in the tab
- Independent random SD transfer window with native C# ordering, artist cooldown, duplicate detection, folder distribution, limits, and persistent settings
- Transfer preview/reports, explicit confirmation for conditional destination reset, cancellation, and partial-file cleanup
- Optional car-navigation-compatible MP4 conversion using Torifune-managed FFmpeg / FFprobe; no Python runtime required
- Transfer regression tests, generated-media integration tests, and an opt-in Windows desktop smoke test
- Video Management tab for batch re-encoding a folder (normalization, FHD upscale, primary-stream-only) with separate-folder or overwrite output, plus "reprocess all completed videos" and "import from download folder" actions

### Changed (1.1.0)

- Post-processing of the same video (same folder and file name, any extension) runs one at a time; waiting jobs show a waiting message instead of racing on shared work files
- "Reprocess completed videos" and Video Management re-encoding cannot run at the same time, and importing from the download folder is disabled while downloads or post-processing are running
- Work files (`.torifune-*`, yt-dlp format parts such as `.f137`, and `.temp` files) are excluded from import and the Video Management list
- FHD conversion of non-MP4/MOV/MKV files no longer overwrites an existing `name.fhd.mp4`; it uses `name.fhd-2.mp4` and so on
- Saving a clip now reports the updated Video Management file count

### Fixed (1.1.0)

- Embedded cover art is no longer treated as the main video stream when probing, upscaling, or keeping primary streams only
- Settings panel rows no longer overlap
- The main window stays inside the screen working area at high DPI and after display changes

## [1.0.0] - 2026-08-31

### Added

- URL and playlist analysis with selectable download formats
- persistent concurrent download queue with pause, resume, cancel, and retry
- video preview, range selection, waveform comparison, and cache management
- two-pass loudness normalization and FHD post-processing
- explicit-consent dependency download with SHA-256 verification
- portable mode, diagnostic console, and sanitized log display
- reproducible win-x64 release packaging with checksums and license notices
