# Changelog

All notable changes to Torifune are documented in this file. The format is based on Keep a Changelog, and releases use Semantic Versioning.

## [Unreleased]

## [1.2.0] - 2026-12-31

### Added (1.2.0)

- Random SD transfer progress panel showing completed / planned file counts with an overall progress bar, the current file and its progress, elapsed and estimated remaining time, and transferred size with average speed for plain copies; the window title also shows the progress, and completion, cancellation, and failure are highlighted
- Deletion progress (`n / total`) while the destination is being reset
- Optional [Deno](https://deno.com/) setup (explicit consent, SHA-256 verified): yt-dlp needs a JavaScript runtime to list all YouTube formats. Startup is not blocked without it, and it can be installed later from the Context card
- Progress for time-range downloads and for FHD conversion

### Changed (1.2.0)

- Time-range downloads include the range in the file name, for example `title (00.01.30-00.02.00) [id].mp4`
- When only post-processing fails, the downloaded file is kept and the item is reported as completed with the error message
- FHD conversion no longer has a fixed time limit; it is stopped only when FFmpeg makes no progress for 10 minutes
- Split `MainViewModel` into partial classes by feature and removed unused files and code
- Builds now use the .NET 11 SDK (11.0.101, pinned in `global.json`); the app still targets .NET 10, and release packages bundle the newer .NET 10 runtime patch provided by that SDK

### Fixed (1.2.0)

- Analyzing a video and adding it without changing the range no longer turns the full download into a time-range download, which showed no progress and was treated as stalled after five minutes
- The end time of the previous video is no longer applied to the next URL or to playlist items
- Downloading another range of the same video no longer returns the previously saved file as the result
- Closing the app before the queue has loaded no longer overwrites the saved queue with an empty one
- Retrying or resuming an item right after canceling or pausing it no longer leaves it stuck as running
- Audio normalization works for WebM / Ogg (Opus), and is skipped for videos with silent or no audio instead of failing
- Partial preview downloads are no longer reused as cached previews
- A failed yt-dlp update is reported as an error instead of "up to date"
- yt-dlp / FFmpeg files that cannot be started are treated as not installed, and an interrupted extraction no longer leaves broken files
- Queue lists keep the selection and scroll position while progress is updated
- Unexpected UI errors are logged and shown instead of closing the app
- Windows user names that contain spaces are fully masked in the debug console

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

### Added (1.0.0)

- URL and playlist analysis with selectable download formats
- persistent concurrent download queue with pause, resume, cancel, and retry
- video preview, range selection, waveform comparison, and cache management
- two-pass loudness normalization and FHD post-processing
- explicit-consent dependency download with SHA-256 verification
- portable mode, diagnostic console, and sanitized log display
- reproducible win-x64 release packaging with checksums and license notices
