from __future__ import annotations

import hashlib
import ipaddress
import os
import re
import shutil
import subprocess
import threading
from dataclasses import dataclass
from pathlib import Path
from urllib.parse import urlencode

from PySide6.QtCore import QThread, Signal

_STREAM_NAME = re.compile(r"^[A-Za-z0-9_-]{1,64}$")
_HOST_LABEL = re.compile(r"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$")


def build_publish_credential_account(host: str, port: int, stream_name: str) -> str:
    identity = f"{host.strip().strip('[]').lower()}:{port}:{stream_name}"
    digest = hashlib.sha256(identity.encode("utf-8")).hexdigest()
    return f"publish:{digest}"


def find_ffmpeg() -> str | None:
    executable = shutil.which("ffmpeg")
    if executable:
        return executable
    local_app_data = os.getenv("LOCALAPPDATA")
    if not local_app_data:
        return None
    winget_links = Path(local_app_data) / "Microsoft" / "WinGet" / "Links" / "ffmpeg.exe"
    if winget_links.is_file():
        return str(winget_links)
    package_root = Path(local_app_data) / "Microsoft" / "WinGet" / "Packages"
    candidates = sorted(
        package_root.glob(
            "Gyan.FFmpeg.Shared_*/ffmpeg-*-full_build-shared/bin/ffmpeg.exe"
        ),
        reverse=True,
    )
    return str(candidates[0]) if candidates else None


@dataclass(frozen=True)
class MediaPublisherConfig:
    host: str
    port: int
    stream_name: str
    token: str
    capture_target: str
    webcam_device: str
    microphone_device: str
    width: int = 1280
    height: int = 720
    fps: int = 30

    def __post_init__(self) -> None:
        host = self.host.strip().strip("[]")
        if not host or any(character in host for character in "/?#@ \t\r\n"):
            raise ValueError("Media server host must be a hostname or IP address")
        try:
            ipaddress.ip_address(host)
        except ValueError:
            labels = host.rstrip(".").split(".")
            if len(host) > 253 or any(not _HOST_LABEL.fullmatch(label) for label in labels):
                raise ValueError("Media server host must be a hostname or IP address")
        if not 1 <= self.port <= 65535:
            raise ValueError("Media server port must be between 1 and 65535")
        if not _STREAM_NAME.fullmatch(self.stream_name):
            raise ValueError("Stream names must be 1–64 letters, numbers, underscores, or hyphens")
        if len(self.token) < 16:
            raise ValueError("Publish token is missing or too short")
        if not self.capture_target.strip():
            raise ValueError("Choose desktop capture or enter a game window title")
        if not self.webcam_device.strip() or not self.microphone_device.strip():
            raise ValueError("Choose both a webcam and microphone")
        if not 160 <= self.width <= 3840 or not 90 <= self.height <= 2160:
            raise ValueError("Capture dimensions are outside the supported range")
        if not 1 <= self.fps <= 60:
            raise ValueError("Capture frame rate must be between 1 and 60")


def build_publish_url(config: MediaPublisherConfig) -> str:
    host = config.host.strip().strip("[]")
    try:
        ipaddress.ip_address(host)
    except ValueError:
        pass
    else:
        if ":" in host:
            host = f"[{host}]"
    streamid = f"publish:{config.stream_name}:any:{config.token}"
    query = urlencode({"mode": "caller", "latency": "120000", "streamid": streamid})
    return f"srt://{host}:{config.port}?{query}"


def build_publish_command(config: MediaPublisherConfig, ffmpeg: str) -> list[str]:
    capture_input = (
        "desktop"
        if config.capture_target.strip().casefold() == "desktop"
        else f"title={config.capture_target.strip()}"
    )
    camera_w, camera_h = 320, 180
    video_filter = (
        f"[0:v]scale={config.width}:{config.height}:force_original_aspect_ratio=decrease,"
        f"pad={config.width}:{config.height}:(ow-iw)/2:(oh-ih)/2[screen];"
        f"[1:v]scale={camera_w}:{camera_h}:force_original_aspect_ratio=decrease,"
        f"pad={camera_w}:{camera_h}:(ow-iw)/2:(oh-ih)/2,setsar=1[webcam];"
        "[screen][webcam]overlay=W-w-24:H-h-24:format=auto,format=yuv420p[out]"
    )
    return [
        ffmpeg,
        "-hide_banner",
        "-nostdin",
        "-loglevel",
        "warning",
        "-progress",
        "pipe:1",
        "-stats_period",
        "1",
        "-thread_queue_size",
        "512",
        "-f",
        "gdigrab",
        "-framerate",
        str(config.fps),
        "-draw_mouse",
        "1",
        "-i",
        capture_input,
        "-thread_queue_size",
        "512",
        "-f",
        "dshow",
        "-video_size",
        "640x480",
        "-framerate",
        str(config.fps),
        "-i",
        f"video={config.webcam_device}",
        "-thread_queue_size",
        "512",
        "-f",
        "dshow",
        "-i",
        f"audio={config.microphone_device}",
        "-filter_complex",
        video_filter,
        "-map",
        "[out]",
        "-map",
        "2:a:0",
        "-c:v",
        "libx264",
        "-preset",
        "veryfast",
        "-tune",
        "zerolatency",
        "-b:v",
        "3500k",
        "-maxrate",
        "3500k",
        "-bufsize",
        "7000k",
        "-g",
        str(config.fps * 2),
        "-c:a",
        "aac",
        "-b:a",
        "128k",
        "-ar",
        "48000",
        "-ac",
        "2",
        "-f",
        "mpegts",
        "-mpegts_flags",
        "+resend_headers",
        "-muxdelay",
        "0",
        "-muxpreload",
        "0",
        build_publish_url(config),
    ]


def list_dshow_devices(ffmpeg: str | None = None) -> dict[str, list[str]]:
    executable = ffmpeg or find_ffmpeg()
    if not executable:
        raise RuntimeError("FFmpeg was not found on PATH")
    try:
        result = subprocess.run(
            [executable, "-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy"],
            capture_output=True,
            text=True,
            timeout=15,
            check=False,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise RuntimeError("Unable to enumerate Windows capture devices with FFmpeg") from exc
    devices = {"video": [], "audio": []}
    for line in (result.stdout + result.stderr).splitlines():
        match = re.search(
            r'\[(?:dshow|in#\d+)[^\]]*\]\s+"(.+)"\s+\((video|audio)\)$',
            line,
        )
        if match and match.group(1) not in devices[match.group(2)]:
            devices[match.group(2)].append(match.group(1))
    if not any(devices.values()):
        raise RuntimeError("FFmpeg did not report any DirectShow webcam or microphone devices")
    return devices


class MediaPublisherWorker(QThread):
    state_changed = Signal(str, str)

    def __init__(self, config: MediaPublisherConfig, ffmpeg: str | None = None):
        super().__init__()
        self.config = config
        self.ffmpeg = ffmpeg or find_ffmpeg()
        self._stop_event = threading.Event()
        self._process_lock = threading.Lock()
        self._process: subprocess.Popen[bytes] | None = None
        self._stderr_excerpt = ""
        self._stderr_lock = threading.Lock()

    def stop(self) -> None:
        self._stop_event.set()
        with self._process_lock:
            process = self._process
        if process and process.poll() is None:
            process.terminate()
        if self.isRunning() and not self.wait(5000):
            if process and process.poll() is None:
                process.kill()
            if not self.wait(2000):
                raise RuntimeError("Unable to stop MediaMTX publisher")

    def run(self) -> None:
        if not self.ffmpeg:
            self.state_changed.emit("error", "FFmpeg was not found. Install FFmpeg with SRT support.")
            return
        delay = 1
        try:
            command = build_publish_command(self.config, self.ffmpeg)
        except ValueError as exc:
            self.state_changed.emit("error", str(exc))
            return
        while not self._stop_event.is_set():
            self.state_changed.emit("connecting", "Opening MediaMTX publish connection")
            try:
                process = subprocess.Popen(
                    command,
                    stdin=subprocess.DEVNULL,
                    stdout=subprocess.PIPE,
                    stderr=subprocess.PIPE,
                    bufsize=0,
                    creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
                )
            except OSError:
                self.state_changed.emit("error", "Unable to start FFmpeg publisher")
                return
            with self._process_lock:
                self._process = process
            with self._stderr_lock:
                self._stderr_excerpt = ""
            stderr_thread = threading.Thread(
                target=self._drain_stderr,
                args=(process,),
                daemon=True,
            )
            progress_thread = threading.Thread(
                target=self._drain_progress,
                args=(process,),
                daemon=True,
            )
            stderr_thread.start()
            progress_thread.start()
            try:
                return_code = process.wait()
            except OSError:
                return_code = -1
            stderr_thread.join(timeout=1)
            progress_thread.join(timeout=1)
            with self._process_lock:
                self._process = None
            if self._stop_event.is_set():
                break
            with self._stderr_lock:
                detail = self._stderr_excerpt.strip()
            message = f"FFmpeg publisher exited (code {return_code})"
            if detail:
                message = f"{message}: {detail}"
            self.state_changed.emit("error", message)
            self.state_changed.emit("reconnecting", f"Retrying in {delay}s")
            if self._stop_event.wait(delay):
                break
            delay = min(delay * 2, 30)
        self.state_changed.emit("disconnected", "Broadcast stopped")

    def _drain_stderr(self, process: subprocess.Popen[bytes]) -> None:
        if process.stderr is None:
            return
        secret = self.config.token
        encoded_secret = urlencode({"token": secret})[6:]
        while True:
            line = process.stderr.readline()
            if not line:
                break
            text = line.decode("utf-8", errors="replace")
            text = text.replace(secret, "[REDACTED]").replace(encoded_secret, "[REDACTED]")
            with self._stderr_lock:
                self._stderr_excerpt = (self._stderr_excerpt + text)[-500:]
        process.stderr.close()

    def _drain_progress(self, process: subprocess.Popen[bytes]) -> None:
        if process.stdout is None:
            return
        reported = False
        while True:
            line = process.stdout.readline()
            if not line:
                break
            if reported or not line.startswith(b"frame="):
                continue
            try:
                frame_count = int(line.partition(b"=")[2].strip())
            except ValueError:
                continue
            if frame_count > 0:
                reported = True
                self.state_changed.emit(
                    "publishing",
                    f"Sending media to {self.config.stream_name}",
                )
        process.stdout.close()
