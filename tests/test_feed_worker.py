import io
import subprocess
from types import SimpleNamespace
from unittest.mock import Mock
from urllib.parse import parse_qs, urlsplit

import pytest

from autodirector.config import CreatorConfig
from autodirector.feed_worker import SrtFeedWorker


@pytest.fixture
def creator():
    return CreatorConfig(
        name="Creator 01",
        audio_source="Mic 01",
        source_name="Camera 01",
        srt_url="srt://example.com:9001?mode=caller",
        width=160,
        height=90,
        fps=15,
    )


def test_ffmpeg_command_requests_configured_raw_video(creator):
    worker = SrtFeedWorker(creator, passphrase="creator-one-key", ffmpeg="ffmpeg")
    command = worker._command()

    assert command[0] == "ffmpeg"
    assert command[command.index("-i") + 1] == "pipe:0"
    assert "creator-one-key" not in " ".join(command)
    assert command[command.index("-protocol_whitelist") + 1] == "pipe,crypto,data,srt"
    assert "fps=15,scale=160:90" in command[command.index("-vf") + 1]
    assert command[-1] == "pipe:1"
    input_url = worker._input_url()
    input_options = parse_qs(urlsplit(input_url).query)
    assert input_options["enforced_encryption"] == ["1"]
    assert b"passphrase=creator-one-key" in worker._input_manifest()


def test_remote_ffmpeg_worker_relays_audio_video_to_localhost_only(creator):
    worker = SrtFeedWorker(
        creator.model_copy(update={
            "srt_url": "srt://0.0.0.0:12000?mode=listener&transtype=live",
        }),
        passphrase="remote-session-encryption-key",
        ffmpeg="ffmpeg",
        output_udp_port=30000,
    )
    command = worker._command()

    assert command[-1] == "udp://127.0.0.1:30000?pkt_size=1316"
    assert command[command.index("-map", command.index("pipe:1")) + 1] == "0:v:0"
    options = parse_qs(urlsplit(worker._input_url()).query)
    assert options["enforced_encryption"] == ["1"]
    assert "remote-session-encryption-key" not in " ".join(command)


def test_mediatmx_read_token_is_in_ffconcat_stdin_not_ffmpeg_arguments(creator):
    reader = creator.model_copy(update={
        "srt_url": (
            "srt://media.example.test:8890?mode=caller&"
            "streamid=read%3Ashow42-alice%3Aany"
        ),
    })
    token = "signed-read-token-that-is-not-in-url"
    worker = SrtFeedWorker(
        reader,
        access_token=token,
        ffmpeg="ffmpeg",
    )

    input_options = parse_qs(urlsplit(worker._input_url()).query)

    assert input_options["streamid"] == [f"read:show42-alice:any:{token}"]
    assert "passphrase" not in input_options
    assert token not in " ".join(worker._command())
    assert token.encode() in worker._input_manifest()


def test_srt_support_check_requires_ffmpeg_encryption_options(creator, monkeypatch):
    results = [
        subprocess.CompletedProcess(
            args=["ffmpeg"], returncode=0, stdout="Input:\nsrt\n", stderr=""
        ),
        subprocess.CompletedProcess(
            args=["ffmpeg"],
            returncode=0,
            stdout=(
                "-passphrase Crypto PBKDF2 Passphrase size[0,10..64]\n"
                "-pbkeylen Crypto key len {16,24,32}\n"
                "-enforced_encryption"
            ),
            stderr="",
        ),
    ]
    monkeypatch.setattr(
        "autodirector.feed_worker.subprocess.run",
        lambda *args, **kwargs: results.pop(0),
    )
    worker = SrtFeedWorker(creator, passphrase="creator-one-key", ffmpeg="ffmpeg")

    assert worker._supports_srt()


def test_read_frame_returns_only_complete_frames():
    process = SimpleNamespace(stdout=io.BytesIO(b"abcdefgh"))

    assert SrtFeedWorker._read_frame(process, 4) == b"abcd"
    assert SrtFeedWorker._read_frame(process, 4) == b"efgh"
    assert SrtFeedWorker._read_frame(process, 4) == b""


def test_reconnect_backoff_doubles_and_can_be_stopped(creator):
    worker = SrtFeedWorker(creator, passphrase="creator-one-key", ffmpeg="ffmpeg")
    worker._supports_srt = Mock(return_value=True)
    worker._run_ffmpeg = Mock(side_effect=RuntimeError("test disconnect"))
    waits = []

    def wait(delay):
        waits.append(delay)
        return len(waits) == 2

    worker._stop_event.wait = wait
    worker.run()

    assert waits == [1, 2]
    assert worker.reconnect_count == 2


def test_ffmpeg_frame_is_copied_and_process_streams_are_closed(creator, monkeypatch):
    frame_bytes = bytes([255, 0, 0] * 160 * 90)
    process = SimpleNamespace(
        stdin=io.BytesIO(),
        stdout=io.BytesIO(frame_bytes),
        stderr=io.BytesIO(b""),
        returncode=0,
        poll=lambda: 0,
        wait=lambda timeout=None: 0,
    )
    worker = SrtFeedWorker(creator, passphrase="creator-one-key", ffmpeg="ffmpeg")
    captured = []
    worker.frame_ready.connect(captured.append)
    worker.frame_ready.connect(lambda _image: worker._stop_event.set())
    monkeypatch.setattr("autodirector.feed_worker.subprocess.Popen", lambda *args, **kwargs: process)

    worker._run_ffmpeg()

    assert len(captured) == 1
    assert captured[0].size().width() == 160
    assert captured[0].size().height() == 90
    assert process.stdin.closed
    assert process.stdout.closed
    assert process.stderr.closed
