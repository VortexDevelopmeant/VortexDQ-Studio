from __future__ import annotations

import re
import subprocess
import threading
import time
from urllib.parse import parse_qsl, urlencode, urlsplit, urlunsplit

from PySide6.QtCore import QThread, Signal
from PySide6.QtGui import QImage

from .config import CreatorConfig, media_read_stream_name
from .media_publisher import find_ffmpeg


class SrtFeedWorker(QThread):
    state_changed = Signal(str, str)
    frame_ready = Signal(QImage)
    metrics_changed = Signal(dict)

    def __init__(
        self,
        creator: CreatorConfig,
        passphrase: str | None = None,
        ffmpeg: str | None = None,
        output_udp_port: int | None = None,
        access_token: str | None = None,
    ):
        super().__init__()
        self.creator = creator
        self.passphrase = passphrase
        self.access_token = access_token
        self.ffmpeg = ffmpeg or find_ffmpeg()
        self.output_udp_port = output_udp_port
        self._stop_event = threading.Event()
        self._process_lock = threading.Lock()
        self._process: subprocess.Popen[bytes] | None = None
        self._last_stderr = ""
        self.reconnect_count = 0

    def stop(self) -> None:
        self._stop_event.set()
        with self._process_lock:
            process = self._process
        if process and process.poll() is None:
            process.terminate()
        if self.isRunning():
            self.wait(5000)
        with self._process_lock:
            process = self._process
            self._process = None
        if process and process.poll() is None:
            process.kill()
            process.wait(timeout=2)
        if self.isRunning() and not self.wait(2000):
            raise RuntimeError(f"Unable to stop SRT worker for {self.creator.name}")

    def _command(self) -> list[str]:
        if not self.ffmpeg:
            raise RuntimeError("FFmpeg was not found. Install FFmpeg with SRT protocol support.")
        if not self.creator.srt_url:
            raise RuntimeError("No SRT URL is configured")
        width, height, fps = self.creator.width, self.creator.height, self.creator.fps
        video_filter = (
            f"fps={fps},scale={width}:{height}:force_original_aspect_ratio=decrease,"
            f"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2"
        )
        command = [
            self.ffmpeg,
            "-nostdin",
            "-hide_banner",
            "-loglevel",
            "info",
            "-protocol_whitelist",
            "pipe,crypto,data,srt",
            "-f",
            "concat",
            "-safe",
            "0",
            "-fflags",
            "nobuffer",
            "-flags",
            "low_delay",
            "-rw_timeout",
            "5000000",
            "-i",
            "pipe:0",
            "-an",
            "-vf",
            video_filter,
            "-pix_fmt",
            "rgb24",
            "-f",
            "rawvideo",
            "pipe:1",
        ]
        if self.output_udp_port is not None:
            command.extend(
                [
                    "-map",
                    "0:v:0",
                    "-map",
                    "0:a?",
                    "-c",
                    "copy",
                    "-f",
                    "mpegts",
                    f"udp://127.0.0.1:{self.output_udp_port}?pkt_size=1316",
                ]
            )
        return command

    def _input_url(self) -> str:
        parsed = urlsplit(self.creator.srt_url)
        query = [
            (key, value)
            for key, value in parse_qsl(parsed.query)
            if key not in {"passphrase", "enforced_encryption", "streamid"}
        ]
        stream_name = media_read_stream_name(self.creator.srt_url)
        if stream_name:
            if not self.access_token:
                raise RuntimeError("Media read token is missing from Windows Credential Manager")
            query.append(("streamid", f"read:{stream_name}:any:{self.access_token}"))
        else:
            if not self.passphrase:
                raise RuntimeError("SRT passphrase is missing from Windows Credential Manager")
            query.extend([
                ("passphrase", self.passphrase),
                ("enforced_encryption", "1"),
            ])
        return urlunsplit(parsed._replace(query=urlencode(query)))

    def _input_manifest(self) -> bytes:
        url = self._input_url().replace("\\", "\\\\").replace("'", "\\'")
        return f"ffconcat version 1.0\nfile '{url}'\n".encode()

    def run(self) -> None:
        if not self.creator.srt_url:
            self.state_changed.emit("disabled", "SRT URL is not configured")
            return
        media_stream = media_read_stream_name(self.creator.srt_url)
        if media_stream and not self.access_token:
            self.state_changed.emit(
                "error", "Media read token is missing from Windows Credential Manager"
            )
            return
        if not media_stream and not self.passphrase:
            self.state_changed.emit("error", "SRT passphrase is missing from Windows Credential Manager")
            return
        if not self._supports_srt():
            self.state_changed.emit("error", "Installed FFmpeg does not include SRT protocol support")
            return
        delay = 1
        while not self._stop_event.is_set():
            try:
                stable_connection = self._run_ffmpeg()
                if self._stop_event.is_set():
                    break
                if stable_connection:
                    delay = 1
                reason = "SRT feed ended"
            except (OSError, RuntimeError, subprocess.SubprocessError):
                reason = (
                    "FFmpeg could not read the SRT feed; check the URL, access token or "
                    "passphrase, and network"
                )
            if self._stop_event.is_set():
                break

            self.reconnect_count += 1
            self.state_changed.emit("error", reason)
            delay = min(delay, self.creator.reconnect_max_seconds)
            self.state_changed.emit("reconnecting", f"Retrying in {delay}s")
            if self._stop_event.wait(delay):
                break
            delay = min(delay * 2, self.creator.reconnect_max_seconds)
        self.state_changed.emit("disconnected", "Feed stopped")

    def _supports_srt(self) -> bool:
        if not self.ffmpeg:
            self.state_changed.emit("error", "FFmpeg was not found on PATH")
            return False
        try:
            result = subprocess.run(
                [self.ffmpeg, "-hide_banner", "-protocols"],
                capture_output=True,
                text=True,
                timeout=5,
                check=False,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
        except (OSError, subprocess.TimeoutExpired):
            self.state_changed.emit("error", "Unable to inspect FFmpeg SRT support")
            return False
        protocols = set(result.stdout.splitlines()) | set(result.stderr.splitlines())
        if result.returncode != 0 or "srt" not in {
            line.strip() for line in protocols
        }:
            return False
        if not self.passphrase:
            return True
        try:
            options = subprocess.run(
                [self.ffmpeg, "-hide_banner", "-h", "protocol=srt"],
                capture_output=True,
                text=True,
                timeout=5,
                check=False,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
        except (OSError, subprocess.TimeoutExpired):
            self.state_changed.emit(
                "error", "Unable to inspect FFmpeg SRT encryption support"
            )
            return False
        details = options.stdout + options.stderr
        required_options = ("-passphrase", "-pbkeylen", "-enforced_encryption")
        if options.returncode != 0 or not all(
            option in details for option in required_options
        ) or not re.search(r"-pbkeylen[^\r\n]*\b32\b", details):
            self.state_changed.emit(
                "error", "Installed FFmpeg lacks required SRT encryption controls"
            )
            return False
        maximum_match = re.search(
            r"-passphrase[^\r\n]*size\[0,10\.\.(\d+)\]", details
        )
        maximum_passphrase_length = int(maximum_match.group(1)) if maximum_match else 79
        if self.passphrase and len(self.passphrase) > maximum_passphrase_length:
            self.state_changed.emit(
                "error",
                "SRT passphrase exceeds the maximum supported by installed FFmpeg",
            )
            return False
        return True

    def _run_ffmpeg(self) -> bool:
        command = self._command()
        self.state_changed.emit("connecting", "Opening SRT connection")
        connection_started = time.monotonic()
        process = subprocess.Popen(
            command,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            bufsize=0,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        with self._process_lock:
            self._process = process
        self._last_stderr = ""
        stderr_thread = threading.Thread(target=self._drain_stderr, args=(process,), daemon=True)
        stderr_thread.start()
        frame_bytes = self.creator.width * self.creator.height * 3
        frame_count = 0
        fps_started = time.monotonic()
        connection_reported = False
        try:
            if process.stdin is None:
                raise RuntimeError("FFmpeg input pipe was not created")
            try:
                process.stdin.write(self._input_manifest())
                process.stdin.close()
            except (BrokenPipeError, OSError) as exc:
                raise RuntimeError(
                    "FFmpeg could not receive the SRT connection configuration"
                ) from exc
            while not self._stop_event.is_set():
                frame_data = self._read_frame(process, frame_bytes)
                if not frame_data:
                    break
                if not connection_reported:
                    self.state_changed.emit("connected", "Receiving SRT video")
                    connection_reported = True
                image = QImage(
                    frame_data,
                    self.creator.width,
                    self.creator.height,
                    self.creator.width * 3,
                    QImage.Format.Format_RGB888,
                ).copy()
                self.frame_ready.emit(image)
                frame_count += 1
                elapsed = time.monotonic() - fps_started
                if elapsed >= 1:
                    self.metrics_changed.emit({
                        "decoded_fps": round(frame_count / elapsed, 1),
                        "configured_width": self.creator.width,
                        "configured_height": self.creator.height,
                        "configured_fps": self.creator.fps,
                        "reconnections": self.reconnect_count,
                    })
                    frame_count = 0
                    fps_started = time.monotonic()
        finally:
            if process.stdin and not process.stdin.closed:
                try:
                    process.stdin.close()
                except OSError:
                    if process.poll() is None:
                        raise
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=2)
            stderr_thread.join(timeout=1)
            if stderr_thread.is_alive() and process.stderr:
                process.stderr.close()
                stderr_thread.join(timeout=1)
            elif process.stderr:
                process.stderr.close()
            if process.stdout:
                process.stdout.close()
            with self._process_lock:
                if self._process is process:
                    self._process = None
        if process.returncode not in (0, -15, 255) and not self._stop_event.is_set():
            raise RuntimeError(
                self._last_stderr
                or "FFmpeg could not read the SRT feed; check its URL, credentials, and network"
            )
        return time.monotonic() - connection_started >= 15

    @staticmethod
    def _read_frame(process: subprocess.Popen[bytes], size: int) -> bytes:
        if process.stdout is None:
            return b""
        data = bytearray()
        while len(data) < size:
            chunk = process.stdout.read(size - len(data))
            if not chunk:
                return b""
            data.extend(chunk)
        return bytes(data)

    def _drain_stderr(self, process: subprocess.Popen[bytes]) -> None:
        if process.stderr is None:
            return
        pattern = re.compile(r"Stream #.*Video:.*?(\d{2,5})x(\d{2,5}).*?(?:,\s*([\d.]+)\s*fps)?")
        while True:
            try:
                raw_line = process.stderr.readline()
            except ValueError:
                return
            if not raw_line:
                return
            line = raw_line.decode("utf-8", errors="replace").strip()
            if "error" in line.lower() or "failed" in line.lower():
                self._last_stderr = "FFmpeg reported an input or decoding error"
            match = pattern.search(line)
            if match:
                source_fps = float(match.group(3)) if match.group(3) else None
                self.metrics_changed.emit({
                    "source_width": int(match.group(1)),
                    "source_height": int(match.group(2)),
                    "source_fps": source_fps,
                    "source_bitrate": "Not reported by input",
                    "dropped_frames": "Not reported by input",
                    "latency": "Not reported by input",
                })
