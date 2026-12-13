# VortexDQ Studio performance report: webcam lag and media pipeline

Measured on 1 December 2026 on the development PC: Intel Core i5-13400F (16 threads), NVIDIA RTX 4060, 16 GB RAM, two monitors (capture target: `\\.\DISPLAY2`, 1920×1080), Logitech C930e webcam, FFmpeg 8.1.2, OBS Studio 32.2.2.

Raw results are in [`docs/benchmarks/`](benchmarks/) (one JSON line per run). The harness is [`VortexDQStudio.Benchmarks`](../VortexDQStudio.Benchmarks/).

"Before" is the last working build (30 Nov 2026, 21:02). The source tree at the start of this work did not compile. A half-finished switch from raw BGRA preview frames back to MJPEG had left two compile errors.

## 1. Original problems

| Symptom (old build) | Measured |
|---|---|
| Preview with webcam lags behind the screen | **3.1 s average, up to 4.0 s** (desktop only: 61 ms) |
| Preview freezes | 16 freezes of about **1.2 s** in 20 s; frames arrive in bursts |
| Recording with webcam + mic is close to a still image | **714 of 732** recorded frames were duplicates |
| Broadcast with webcam + mic is close to a still image | **1,207 of 1,222** sent frames were duplicates |
| First preview frame with webcam | 4.0 s |
| Stopping preview or broadcast reported as an error | "FFmpeg exited with code -1" on every normal stop |
| Desktop capture on multi-monitor PCs | Always GDI (`gdigrab`), which cannot sustain 1080p30 while composing |
| Desktop Duplication on single-monitor PCs | `video_size` **cropped** the capture to the top-left corner instead of scaling it |

The lag was **not** CPU load: FFmpeg used *less* CPU with the webcam on (1.6% vs 6.3%) because it sat waiting. The UI thread was also not blocked (see §8).

## 2. Root causes

1. **Inputs on different clocks, each aligned to its own first frame.** `gdigrab` stamps frames with wall-clock time (Unix epoch). DirectShow (webcam and microphone) stamps them with the monotonic QPC clock. Without `-copyts`, FFmpeg aligns every input to its own first frame. The C930e needs about 1.5 s to start streaming, so the overlay treated camera frames as "due" seconds later than the desktop frames. It waited for them, and the whole composition (preview, recording, stream) ran seconds behind in bursts. *Proof:* with only the clocks aligned, latency fell from 3.5 s to 0.6 s (experiments A→E). With alignment plus fix 2, it fell to 0.13 s.
2. **Constant-frame-rate conversion on the preview output.** With a webcam in the graph, the CFR stage of the raw preview output held about 0.5 s of frames. *Proof:* `showinfo` tracing showed frames leaving the filter graph 60 ms after capture but reaching the app about 600 ms later. Switching only that stage to `-fps_mode passthrough` cut glass-to-app latency from 615 ms to 127 ms.
3. **Video and audio in one filter graph.** FFmpeg runs one filter graph on one thread. DirectShow delivers microphone audio in large chunks (about 0.5 s), so video processing stalled between chunks. Desktop capture was blocked meanwhile, and the CFR output filled the gaps with duplicates. That's why recordings and streams were nearly still images. *Proof:* splitting the graphs took recording duplicates from 523 to 56.
4. **Desktop capture method.** On multi-monitor systems the app always used GDI capture, which reached about 22 fps when composing with the webcam. DXGI Desktop Duplication (`ddagrab`) of the selected monitor sustains a steady 30 fps at 62 ms with less CPU. Its `video_size` option crops rather than scales, which caused the single-monitor bug. `dup_frames=0` would also have frozen webcam overlays on a static desktop.
5. **Normal stops reported as failures.** `StopAsync` kills FFmpeg (exit code -1), and the monitor reported that as an error.

## 3. Optimizations implemented

| Change | Where |
|---|---|
| One launch-relative timeline: `-copyts` plus per-clock `-itsoffset` (wall clock for `gdigrab`, QPC for DirectShow webcam/mic, arrival time for SRT guests) | `FfmpegLiveInputs.cs` (`FfmpegLiveClock`) for preview, recording and broadcast |
| Preview forwards frames as soon as they are composed (`-fps_mode passthrough`, fine encoder time base) | `MediaPreviewService.BuildPreviewStartInfo` |
| Video and audio in separate filter graphs (separate FFmpeg threads) | `FfmpegService.CapturePipeline.AddFilterGraphs` |
| Desktop Duplication on the selected monitor: DXGI output lookup, full-output capture (no crop), `dup_frames=1` | `CaptureDisplayService.FindDesktopDuplicationOutput`, `FfmpegLiveInputs.AppendDesktopCapture` |
| Webcam input: 64 MB real-time buffer and an 8-frame queue (no drops on hiccups; device timestamps let stale frames be discarded instead of adding latency) | `FfmpegLiveInputs.AppendWebcam` |
| Raw BGRA preview completed: zero-copy hand-off from a bounded 3-buffer pool. The pipe is always drained and stale frames are dropped while the UI is busy (one frame in flight). The UI copies into a reused `WriteableBitmap`. No MJPEG encode in FFmpeg, no JPEG decode in the app | `MediaPreviewService.ReadFramesAsync`/`TryDeliverFrame`, `PreviewFrameBufferPool`, `MainPage.ApplyPreviewFrame` |
| Looping video clips no longer use `-re`, which would lag them behind the live timeline | `FfmpegLiveInputs.AppendVideoClip` |
| Every FFmpeg process is assigned to a kill-on-close Windows Job Object | `FfmpegProcessJob.cs` and all launch sites |
| Requested stops report "stopped", not "error" | `MediaPreviewService`, `MediaPublisherService` |
| Fixed the two compile errors left by the abandoned MJPEG change | `MediaPreviewService.cs`, `MainPage.xaml.cs` |

Configuration files are unchanged and fully compatible. `preview_jpeg_quality` is still accepted but is no longer used, because the preview is raw.

## 4. Files changed

- Core: `Services/MediaPreviewService.cs`, `Services/FfmpegService.cs`, `Services/CaptureDisplayService.cs`, `Services/MediaPublisherService.cs`, `Services/MediaRecordingService.cs`, new `Services/FfmpegLiveInputs.cs`, new `Services/FfmpegProcessJob.cs`, `VortexDQStudio.Core.csproj` (unsafe blocks for the DXGI vtable calls)
- App: `MainPage.xaml.cs` (WriteableBitmap preview)
- Tests: `MediaPreviewServiceTests.cs`, `ConfigurationAndMediaTests.cs`, new `PreviewPipelineRegressionTests.cs`
- New: `VortexDQStudio.Benchmarks/` (harness), `docs/` (this report and raw results)

## 5–8. Before / after measurements

All runs used the same scene: the selected monitor, plus the webcam tile from the active scene. Each measured 20 s after a 5–8 s warm-up. CPU is a percentage of the whole machine (16 threads). GPU figures are per-process engine utilization from Windows performance counters.

### Preview, 1280×720 @ 30 (the profile in use when the lag was reported)

| | Before: desktop | Before: desktop + webcam | **After: desktop + webcam** | After: desktop |
|---|---|---|---|---|
| Glass-to-app latency (avg / p95 / max) | 61 / 79 / 85 ms | **3,099 / 3,945 / 3,980 ms** | **64 / 73 / 77 ms** | 61 / 71 / 74 ms |
| Delivered FPS | 30.1 | 31.6 (bursts) | **30.0 steady** | 30.0 |
| Frame interval p99 / max | 53 / 55 ms | 1,223 / 1,248 ms | **54 / 56 ms** | 52 / 55 ms |
| Freezes (> 2 frame intervals) | 0 | 16 | **0** | 0 |
| Time to first frame | 0.9 s | 4.0 s | **2.4 s** | 0.8 s |
| FFmpeg CPU | 6.3% | 1.6% (stalled) | 5.6% | 7.6% |
| FFmpeg RAM (working set) | 70 MB | 186 MB | **142 MB** | 87 MB |
| FFmpeg GPU 3D | 0% | 0% | 5.3% (Desktop Duplication) | 6.0% |
| Frame hand-off cost per frame | 0.3 ms | 0.4 ms | 0.3 ms | 0.3 ms |

Glass-to-app latency is measured optically. A 16-bit counter is painted on the captured monitor about 60 times per second, read back from each delivered frame, and compared with when it was painted. Webcam-specific latency (sensor to app) could not be measured this way without pointing the camera at a screen. The composition no longer waits on the camera, and in traces the camera branch reached the filter graph about 25–36 ms after its device timestamp.

The current saved settings (changed during this work) use a **2560×1440 @ 144 preview** on a 1920×1080 monitor. At that profile the new build delivers 84 fps with no freeze longer than 18 ms (FFmpeg 19% CPU). The old build delivered 92 fps of mostly duplicated GDI frames, with a 1.24 s freeze. The latency marker cannot be read at that upscaled size on either build.

### Whole app (WinUI), preview 720p30 with webcam

| | Before | After | OBS 32.2.2 (same scene, preview visible) |
|---|---|---|---|
| UI thread `WM_NULL` round trip p50 / p99 / max | 0.2 / 1.7 / 183 ms | 0.2 / 3.7 / 181 ms | 0.1 / 0.5 / 0.7 ms |
| UI stalls > 100 ms in 20 s | 1 | 1 | 0 |
| App process CPU | 1.2% | 2.6% | – |
| App process RAM | 197 MB | 228 MB | – |
| FFmpeg CPU / RAM | 1.5% / 184 MB | 4.4% / 141 MB | – |
| **Total CPU / RAM** | 2.7% / 381 MB (preview 3 s late) | **7.0% / 369 MB** | **0.6% / 153 MB** |
| GPU 3D (app + FFmpeg) | 0.9% | 7.2% | 2.5% (VRAM 36 MB) |

The UI thread was not the bottleneck in either build. The "lag across the app" was the preview itself running seconds late and freezing. The new build uses more CPU than the old one because it now renders 30 fresh frames per second instead of waiting.

### Recording, 1280×720 @ 30, NVENC CQ 18, desktop + webcam + microphone

| | Before | After | OBS (NVENC CQP 18, same scene, mic) |
|---|---|---|---|
| Frames written / **duplicated** / dropped | 732 / **714** / 0 | 726 / **56** / 17 | – |
| Unique frames | about 2% | **about 92%** (duplicates come from the camera start-up gap) | – |
| CPU | 0.9% | 3.6% | 1.0% |
| RAM | 323 MB | 344 MB | 250 MB |
| GPU 3D / NVENC | 3.5% / 5.6% | 16% / 5.7% | 4.0% / 7.7% |
| Audio placement | every input forced to start at 0 | audio starts where the microphone started (1.44 s); tracks end together | – |

### Broadcast, 1920×1080 @ 60, NVENC 12 Mbps, SRT + 1 extra RTMP destination (local sinks)

| | Before | After |
|---|---|---|
| Frames sent / **duplicated** / dropped | 1,222 / **1,207** / 0 | 1,437 / **406** / 53 |
| CPU / RAM | 3.8% / 332 MB | 8.4% / 363 MB |
| GPU 3D / NVENC | 16% / 18% | 26% / 23% |

One shared encode feeds all destinations through FFmpeg's `tee` muxer with `onfail=ignore`; that is unchanged.

### OBS comparison: summary

- **Latency and smoothness:** the webcam preview now matches desktop-only capture (about 64 ms) and runs at a steady 30 fps.
- **Resources:** OBS is still clearly more efficient. For preview, VortexDQ uses about 7% CPU vs 0.6% and 369 MB vs 153 MB. For recording (FFmpeg only), it uses 3.6% vs 1.0% CPU.
- **Why OBS is lighter:** OBS composes on the GPU and keeps frames as textures. VortexDQ downloads the captured desktop from the GPU, scales and overlays on the CPU in FFmpeg, then pipes raw BGRA (about 110 MB/s at 720p30) to the UI.
- **Claim limits:** VortexDQ is **not** faster than OBS under equivalent conditions, and this report does not claim it is.

## 10. Automated tests

`dotnet test VortexDQStudio.Tests`: **84 passed, 0 failed**. That's all 78 original tests (6 of them updated to the corrected argument contract) plus 6 new regression tests. The release build of the app succeeds.

The 6 new regression tests cover:
- the shared launch clock across desktop, webcam and guests
- preview without CFR conversion
- clips without `-re`
- frame dropping while the UI is busy, and the zero-copy hand-off
- separate audio and video filter graphs
- FFmpeg processes joining the kill-on-close job

The updated tests now also check bounded webcam buffering and that the ddagrab output index is used without the crop.

## 11. Remaining limitations

- **Not verified:**
  - **No 60-minute soak test.** The longest runs were about 30 s; memory growth over those runs was under 4 MB for FFmpeg.
  - **Multi-guest load and guest timing:** not tested (no SRT guest feeds are configured). Guest feeds are now stamped on arrival. That keeps them aligned with local sources, but A/V alignment *within* a guest feed depends on the sender's muxing.
  - **Orphan protection:** a forced app kill did not leave FFmpeg running in either build, because FFmpeg exits when the preview pipe breaks. The job object is verified only by a unit test (each process joins it).
- **Behavior:**
  - **Preview, recording and broadcast are still separate FFmpeg processes and cannot run together.** Preview pauses during a broadcast, and recording and broadcasting are mutually exclusive.
  - **Broadcast still duplicates about 28% of frames at 1080p60.** This is partly the 2.4 s camera start-up gap and partly the 15 fps camera pacing a 60 fps output.
  - **Startup alignment:** Desktop Duplication timestamps start at its own first frame, so alignment with the camera is approximate (about 0.1 s) on that path.
  - **Microphone latency:** the DirectShow default buffer (about 0.5 s) still adds latency, though it no longer stalls video.
- **Environment:** the C930e drops to 15 fps in dim light (camera auto-exposure). Better lighting, or disabling "low light compensation" in Logitech's software, restores 30 fps.

## 12. Recommended next optimizations

1. **Single always-on capture engine.** One FFmpeg process captures and composes once, then splits to preview, encoder(s) and recorder. That enables preview during broadcast, and recording and broadcast together, without opening devices twice.
2. **GPU composition.** Keep Desktop Duplication frames on the GPU (`scale_d3d11` or a CUDA path, `overlay_cuda`) or move composition into the app with Direct3D/Win2D. This is the main gap to OBS's CPU usage.
3. **Shared-texture preview.** Use a shared D3D texture or a swap chain instead of piping raw BGRA to a `WriteableBitmap`.
4. **Cap preview FPS at the display refresh rate.** A 144 fps preview on a 60 Hz monitor costs about 3–5 times the work for frames nobody sees.
5. **Smaller microphone buffer** (`-audio_buffer_size` of about 20–50 ms) after a listening test for glitches.
6. **Warm the webcam format probe** in the background at app start. That cuts about 1 s from the first preview.
7. **Live webcam toggle.** Keep the camera always in the graph and switch its visibility with a filter command, so toggling it never restarts the pipeline.

## Reproducing

```powershell
dotnet build .\VortexDQStudio.Benchmarks\VortexDQStudio.Benchmarks.csproj -c Release -o .\bench
.\bench\VortexDQStudio.Benchmarks.exe preview --webcam on --width 1280 --height 720 --fps 30 --seconds 20
.\bench\VortexDQStudio.Benchmarks.exe record --webcam on --width 1280 --height 720 --fps 30 --encoder h264_nvenc
.\bench\VortexDQStudio.Benchmarks.exe app --exe <path to VortexDQStudio.exe> --webcam on --pw 1280 --ph 720 --pf 30
.\bench\VortexDQStudio.Benchmarks.exe obs --webcam on [--record on]
```

To measure an older build, compile the harness against its Core DLL with `-p:CoreDll=<path>`. The `obs` command uses its own "VortexDQ Bench" profile and scene collection, and restores OBS's `user.ini` and `global.ini` afterwards.
