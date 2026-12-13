import io
import subprocess
from types import SimpleNamespace
from urllib.parse import parse_qs, urlsplit

import pytest

from autodirector.media_publisher import (
    MediaPublisherConfig,
    MediaPublisherWorker,
    build_publish_credential_account,
    build_publish_command,
    build_publish_url,
    find_ffmpeg,
    list_dshow_devices,
)


def test_publish_credential_account_does_not_expose_host_or_stream_name():
    account = build_publish_credential_account(
        "media.example.test",
        8890,
        "show42-alice",
    )

    assert "media.example.test" not in account
    assert "show42-alice" not in account
    assert account == build_publish_credential_account(
        "MEDIA.EXAMPLE.TEST",
        8890,
        "show42-alice",
    )


def publisher_config(**updates):
    values = {
        "host": "media.example.test",
        "port": 8890,
        "stream_name": "show42-alice",
        "token": "signed-publish-token-for-show42",
        "capture_target": "desktop",
        "webcam_device": "Integrated Camera",
        "microphone_device": "Microphone Array",
    }
    values.update(updates)
    return MediaPublisherConfig(**values)


def test_publish_url_has_media_server_streamid_and_no_srt_passphrase():
    url = build_publish_url(publisher_config())
    query = parse_qs(urlsplit(url).query)

    assert url.startswith("srt://media.example.test:8890?")
    assert query["mode"] == ["caller"]
    assert query["streamid"] == [
        "publish:show42-alice:any:signed-publish-token-for-show42"
    ]
    assert "passphrase" not in query


def test_publish_command_captures_desktop_webcam_and_microphone():
    command = build_publish_command(publisher_config(capture_target="Game Window"), "ffmpeg")

    assert command[command.index("-f") + 1] == "gdigrab"
    assert "title=Game Window" in command
    assert "video=Integrated Camera" in command
    assert "audio=Microphone Array" in command
    video_filter = command[command.index("-filter_complex") + 1]
    assert "overlay=W-w-24:H-h-24:format=auto,format=yuv420p[out]" in video_filter
    assert command[command.index("-map", command.index("-filter_complex")) + 1] == "[out]"
    assert "2:a:0" in command
    assert command[-1].startswith("srt://")


@pytest.mark.parametrize(
    "updates",
    [
        {"stream_name": "show42/alice"},
        {"stream_name": ""},
        {"host": "https://example.com"},
        {"token": ""},
        {"port": 70000},
    ],
)
def test_publisher_rejects_invalid_server_or_stream_settings(updates):
    with pytest.raises(ValueError):
        publisher_config(**updates)


def test_device_discovery_parses_directshow_video_and_audio(monkeypatch):
    monkeypatch.setattr(
        "autodirector.media_publisher.subprocess.run",
        lambda *args, **kwargs: subprocess.CompletedProcess(
            args=["ffmpeg"],
            returncode=1,
            stdout="",
            stderr=(
                '[in#0 @ 000001] "Integrated Camera" (video)\n'
                '[in#0 @ 000001]   Alternative name "@device_pnp_camera"\n'
                '[in#0 @ 000001] "Microphone Array" (audio)\n'
                '[dshow @ 000002] "USB Webcam" (video)\n'
            ),
        ),
    )

    assert list_dshow_devices("ffmpeg") == {
        "video": ["Integrated Camera", "USB Webcam"],
        "audio": ["Microphone Array"],
    }


def test_ffmpeg_lookup_finds_user_scoped_winget_install(tmp_path, monkeypatch):
    executable = (
        tmp_path
        / "Microsoft"
        / "WinGet"
        / "Packages"
        / "Gyan.FFmpeg.Shared_test"
        / "ffmpeg-9.1-full_build-shared"
        / "bin"
        / "ffmpeg.exe"
    )
    executable.parent.mkdir(parents=True)
    executable.write_bytes(b"test")
    monkeypatch.setattr("autodirector.media_publisher.shutil.which", lambda _name: None)
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path))

    assert find_ffmpeg() == str(executable)


def test_publisher_stderr_redacts_raw_and_url_encoded_token():
    token = "signed+publish/token&secret"
    worker = MediaPublisherWorker(publisher_config(token=token), ffmpeg="ffmpeg")
    process = SimpleNamespace(
        stderr=io.BytesIO(
            f"publish rejected token={token} encoded={urlsplit(build_publish_url(publisher_config(token=token))).query}\n".encode()
        )
    )

    worker._drain_stderr(process)

    assert token not in worker._stderr_excerpt
    assert "signed%2Bpublish%2Ftoken%26secret" not in worker._stderr_excerpt
    assert "[REDACTED]" in worker._stderr_excerpt
