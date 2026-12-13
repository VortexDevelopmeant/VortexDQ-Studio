import json

import pytest
from pydantic import ValidationError

from autodirector.config import AppConfig, AppSettings


def settings_data():
    return {
        "workspace": "Test",
        "obs": {"host": "127.0.0.1", "port": 4455},
        "creators": [
            {
                "name": f"Creator {index:02d}",
                "audio_source": f"Creator {index:02d} Mic",
                "source_name": f"Creator {index:02d}",
                "srt_url": "",
            }
            for index in range(1, 4)
        ],
    }


def test_rejects_non_loopback_obs_host():
    data = settings_data()
    data["obs"]["host"] = "203.0.113.8"

    with pytest.raises(ValidationError, match="loopback"):
        AppSettings.model_validate(data)


def test_srt_requires_unique_credentials():
    data = settings_data()
    data["creators"][0]["srt_url"] = "srt://example.com:9001?mode=caller&passphrase=first-key-123"
    data["creators"][1]["srt_url"] = "srt://example.com:9002?mode=caller&passphrase=first-key-123"

    with pytest.raises(ValidationError, match="unique SRT passphrase"):
        AppSettings.model_validate(data)


def test_srt_rejects_invalid_port_and_short_passphrase():
    data = settings_data()
    data["creators"][0]["srt_url"] = "srt://example.com:70000?mode=caller&passphrase=short"

    with pytest.raises(ValidationError):
        AppSettings.model_validate(data)


def test_srt_clients_cannot_bind_as_listener_or_rendezvous():
    for mode in ("listener", "rendezvous"):
        data = settings_data()
        data["creators"][0]["srt_url"] = (
            f"srt://example.com:9001?mode={mode}"
        )
        with pytest.raises(ValidationError, match="caller mode"):
            AppSettings.model_validate(data)


def test_sanitized_srt_urls_support_keyring_managed_credentials():
    data = settings_data()
    data["creators"][0]["srt_url"] = "srt://creator-one.example:9001?mode=caller"
    data["creators"][1]["srt_url"] = "srt://creator-two.example:9002?mode=caller"

    settings = AppSettings.model_validate(data)

    assert len(settings.creators) == 3


def test_mediatmx_read_urls_keep_reusable_read_tokens_out_of_config():
    data = settings_data()
    data["creators"][0]["srt_url"] = (
        "srt://media.example.test:8890?mode=caller&streamid=read:show42-alice:any"
    )
    data["creators"][1]["srt_url"] = (
        "srt://media.example.test:8890?mode=caller&streamid=read:show42-bob:any"
    )

    settings = AppSettings.model_validate(data)

    assert len(settings.creators) == 3


@pytest.mark.parametrize(
    "streamid",
    [
        "publish:show42-alice:any",
        "read:show42/alice:any",
        "read:show42-alice:any:embedded-token",
    ],
)
def test_srt_feed_rejects_non_read_or_tokenized_streamids(streamid):
    data = settings_data()
    data["creators"][0]["srt_url"] = (
        f"srt://media.example.test:8890?mode=caller&streamid={streamid}"
    )

    with pytest.raises(ValidationError, match="streamid"):
        AppSettings.model_validate(data)


def test_mediatmx_read_url_cannot_use_an_srt_passphrase():
    data = settings_data()
    data["creators"][0]["srt_url"] = (
        "srt://media.example.test:8890?mode=caller&streamid=read:show42-alice:any"
        "&passphrase=secret-passphrase"
    )

    with pytest.raises(ValidationError, match="token, not an SRT passphrase"):
        AppSettings.model_validate(data)


def test_invalid_config_error_does_not_echo_srt_secret(tmp_path):
    data = settings_data()
    secret = "secret123"
    data["creators"][0]["srt_url"] = (
        f"srt://creator.example:9001?mode=caller&passphrase={secret}"
    )
    path = tmp_path / "config.json"
    path.write_text(json.dumps(data), encoding="utf-8")

    with pytest.raises(ValueError) as error:
        AppConfig.load(path)

    assert secret not in str(error.value)


def test_app_config_rejects_embedded_passphrase_without_persisting_it(tmp_path):
    path = tmp_path / "config.json"
    path.write_text(json.dumps(settings_data()), encoding="utf-8")
    config = AppConfig.load(path)
    with pytest.raises(ValueError, match="Windows Credential Manager"):
        config.save_creator_feed(
            0,
            "srt://creator.example:9001?mode=caller&passphrase=creator-one-key",
        )

    saved = json.loads(path.read_text(encoding="utf-8"))
    assert "creator-one-key" not in path.read_text(encoding="utf-8")
    assert "password" not in saved["obs"]


def test_remote_session_limit_can_exceed_three_creators():
    data = settings_data()
    data["remote_sessions"] = {
        "media_port_start": 12000,
        "media_port_end": 12031,
        "max_participants": 24,
        "media_bind_host": "0.0.0.0",
        "media_public_host": "media.example.test",
    }

    settings = AppSettings.model_validate(data)

    assert settings.remote_sessions.max_participants == 24


def test_remote_public_media_must_not_point_to_loopback():
    with pytest.raises(ValidationError, match="reachable by remote creators"):
        AppSettings.model_validate({
            **settings_data(),
            "remote_sessions": {
                "media_public_host": "127.0.0.1",
                "media_port_start": 12000,
                "media_port_end": 12015,
                "max_participants": 16,
            },
        })


@pytest.mark.parametrize(
    "endpoint",
    [
        "http://status.vortexdq.com/relay",
        "ws://status.vortexdq.com/relay",
        "wss://status.vortexdq.com/control",
        "wss://user:token@status.vortexdq.com/relay",
    ],
)
def test_remote_relay_endpoint_requires_wss_relay_path(endpoint):
    with pytest.raises(ValidationError, match="WSS URL"):
        AppSettings.model_validate({
            **settings_data(),
            "remote_sessions": {"relay_endpoint": endpoint},
        })


def test_client_ids_are_bounded_and_endpoint_can_be_configured():
    settings = AppSettings.model_validate({
        **settings_data(),
        "remote_sessions": {
            "relay_endpoint": "wss://relay.example.test/relay",
            "client_id": "studio-A",
            "target_client_id": "creator-1",
        },
    })

    assert settings.remote_sessions.client_id == "studio-A"
    assert settings.remote_sessions.target_client_id == "creator-1"
    with pytest.raises(ValidationError, match="safe characters"):
        AppSettings.model_validate({
            **settings_data(),
            "remote_sessions": {"client_id": "invalid id"},
        })
