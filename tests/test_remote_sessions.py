from __future__ import annotations

import sqlite3
from datetime import UTC, datetime, timedelta

import pytest

from autodirector.config import RemoteSessionConfig
from autodirector.relay_client import RelayClientError, validate_relay_endpoint
from autodirector.remote_gateway import RemoteGateway
from autodirector.remote_sessions import (
    REMOTE_MEDIA_CREDENTIAL_SERVICE,
    RemoteSessionError,
    RemoteSessionManager,
)


class Clock:
    def __init__(self):
        self.value = datetime(2026, 11, 26, tzinfo=UTC)

    def __call__(self):
        return self.value


@pytest.fixture
def session_system(tmp_path):
    secrets = {}
    config = RemoteSessionConfig(
        control_bind_host="127.0.0.1",
        media_bind_host="0.0.0.0",
        media_public_host="media.example.test",
        media_port_start=12000,
        media_port_end=12003,
        local_output_port_start=30000,
        max_participants=4,
    )
    manager = RemoteSessionManager(
        tmp_path / "sessions.sqlite3",
        config,
        get_secret=lambda service, account: secrets.get((service, account)),
        set_secret=lambda service, account, secret: secrets.__setitem__(
            (service, account), secret
        ),
        delete_secret=lambda service, account: secrets.pop((service, account), None),
    )
    return manager, secrets, config


def test_session_create_end_and_active_session_guard(session_system):
    manager, _, _ = session_system
    session = manager.create_session(3)

    assert manager.active_session()["id"] == session["id"]
    with pytest.raises(RemoteSessionError, match="active production session"):
        manager.create_session(2)

    manager.end_session(str(session["id"]))

    assert manager.active_session() is None
    assert manager.create_session(2)["max_creators"] == 2


def test_invitation_is_unique_hashed_expiring_and_revocable(session_system, tmp_path):
    manager, _, _ = session_system
    clock = Clock()
    manager.clock = clock
    session = manager.create_session(4)
    first = manager.create_invitation(str(session["id"]), expires_in_minutes=1)
    second = manager.create_invitation(str(session["id"]))

    assert first["code"] != second["code"]
    with sqlite3.connect(manager.path) as connection:
        stored = repr(connection.execute(
            "SELECT secret_salt, secret_hash FROM remote_invitations"
        ).fetchall())
    assert str(first["code"]).encode() not in stored.encode()

    clock.value += timedelta(minutes=2)
    with pytest.raises(RemoteSessionError, match="expired"):
        manager.request_join(str(first["code"]), "Creator One")
    invite_states = {
        item["id"]: item["state"]
        for item in manager.list_invitations(str(session["id"]))
    }
    assert invite_states[first["id"]] == "expired"

    manager.revoke_invitation(str(session["id"]), str(second["id"]))
    with pytest.raises(RemoteSessionError, match="expired"):
        manager.request_join(str(second["code"]), "Creator Two")


def test_creator_limit_duplicate_identity_and_single_use_invite(session_system):
    manager, _, _ = session_system
    session = manager.create_session(2)
    first_invite = manager.create_invitation(str(session["id"]))
    second_invite = manager.create_invitation(str(session["id"]))
    joined = manager.request_join(str(first_invite["code"]), "Creator Alpha")

    with pytest.raises(RemoteSessionError, match="already joined"):
        manager.request_join(str(second_invite["code"]), "creator alpha")
    with pytest.raises(RemoteSessionError, match="expired"):
        manager.request_join(str(first_invite["code"]), "Different Identity")

    second = manager.request_join(str(second_invite["code"]), "Creator Beta")
    with pytest.raises(RemoteSessionError, match="Creator limit"):
        manager.create_invitation(str(session["id"]))
    assert joined["state"] == second["state"] == "pending"


def test_approval_authentication_encryption_assignment_and_secret_redaction(
    session_system,
):
    manager, secrets, _ = session_system
    session = manager.create_session(2)
    invite = manager.create_invitation(str(session["id"]))
    join = manager.request_join(str(invite["code"]), "Creator Alpha")
    participant_id = join["participant_id"]
    with pytest.raises(RemoteSessionError, match="authentication failed"):
        manager.participant_status(participant_id, "wrong-token")
    assert manager.participant_status(participant_id, join["participant_token"])["state"] == "pending"

    participant = manager.approve_participant(participant_id)
    passphrase = secrets[(REMOTE_MEDIA_CREDENTIAL_SERVICE, participant_id)]
    status = manager.participant_status(participant_id, join["participant_token"])
    assert participant.media_port == 12000
    assert participant.local_output_port == 30000
    assert status["srt_encryption"].startswith("AES-256")
    assert "pbkeylen=32" in str(status["srt_url"])
    assert len(passphrase) >= 32

    manager.assign_source(participant_id, "Creator Input")
    manager.update_media_state(participant_id, "connected")
    assert manager.list_participants(str(session["id"]))[0].assigned_source == "Creator Input"

    raw = manager.path.read_bytes()
    assert invite["code"].encode() not in raw
    assert join["participant_token"].encode() not in raw
    assert passphrase.encode() not in raw


def test_approved_creators_receive_distinct_ports_and_srt_credentials(session_system):
    manager, secrets, _ = session_system
    session = manager.create_session(2)
    approved = []
    for creator_name in ("Creator Alpha", "Creator Beta"):
        invite = manager.create_invitation(str(session["id"]))
        joined = manager.request_join(str(invite["code"]), creator_name)
        approved.append(manager.approve_participant(joined["participant_id"]))

    passphrases = {
        secrets[(REMOTE_MEDIA_CREDENTIAL_SERVICE, participant.participant_id)]
        for participant in approved
    }
    assert len({participant.media_port for participant in approved}) == 2
    assert len(passphrases) == 2
    manager.assign_source(approved[0].participant_id, "Creator Input")
    with pytest.raises(RemoteSessionError, match="already assigned"):
        manager.assign_source(approved[1].participant_id, "Creator Input")


def test_disconnect_reconnect_remove_and_release_port(session_system):
    manager, secrets, _ = session_system
    session = manager.create_session(1)
    invite = manager.create_invitation(str(session["id"]))
    join = manager.request_join(str(invite["code"]), "Creator Alpha")
    first = manager.approve_participant(join["participant_id"])

    manager.update_media_state(first.participant_id, "disconnected")
    reconnected = manager.reconnect_participant(first.participant_id)
    assert reconnected.media_port == first.media_port
    assert reconnected.state == "approved"

    manager.remove_participant(first.participant_id)
    assert (REMOTE_MEDIA_CREDENTIAL_SERVICE, first.participant_id) not in secrets
    next_invite = manager.create_invitation(str(session["id"]))
    next_join = manager.request_join(str(next_invite["code"]), "Creator Beta")
    second = manager.approve_participant(next_join["participant_id"])
    assert second.media_port == first.media_port


def test_interrupted_feed_is_marked_disconnected_for_startup_recovery(session_system):
    manager, secrets, config = session_system
    session = manager.create_session(1)
    invitation = manager.create_invitation(str(session["id"]))
    joined = manager.request_join(str(invitation["code"]), "Creator Alpha")
    participant = manager.approve_participant(joined["participant_id"])
    manager.update_media_state(participant.participant_id, "connected")
    reopened = RemoteSessionManager(
        manager.path,
        config,
        get_secret=lambda service, account: secrets.get((service, account)),
        set_secret=lambda service, account, secret: secrets.__setitem__(
            (service, account), secret
        ),
        delete_secret=lambda service, account: secrets.pop((service, account), None),
    )

    recovered = reopened.recover_interrupted_feeds()

    assert len(recovered) == 1
    assert recovered[0].participant_id == participant.participant_id
    assert recovered[0].state == "disconnected"


def test_creator_limit_must_fit_media_port_range():
    with pytest.raises(ValueError, match="port range"):
        RemoteSessionConfig(
            media_port_start=10000,
            media_port_end=10001,
            max_participants=3,
        )


def test_legacy_gateway_is_retired_and_never_opens_a_listener(session_system):
    manager, _, config = session_system
    gateway = RemoteGateway(config, manager, bind_host="127.0.0.1", port=0)
    with pytest.raises(RuntimeError, match="retired"):
        gateway.start()
    assert gateway.status() == "Gateway stopped"


def test_gateway_limits_join_attempts_per_client(session_system):
    manager, _, config = session_system
    gateway = RemoteGateway(config, manager)

    assert all(gateway._allow_join("203.0.113.8") for _ in range(20))
    assert not gateway._allow_join("203.0.113.8")
    assert gateway._allow_join("203.0.113.9")


@pytest.mark.parametrize(
    "endpoint",
    [
        "http://status.vortexdq.com/relay",
        "ws://status.vortexdq.com/relay",
        "wss://status.vortexdq.com/other",
        "wss://user:secret@status.vortexdq.com/relay",
        "wss://status.vortexdq.com/relay?token=secret",
    ],
)
def test_relay_client_rejects_unsafe_endpoint(endpoint):
    with pytest.raises(RelayClientError):
        validate_relay_endpoint(endpoint)


def test_relay_client_accepts_configured_wss_endpoint():
    assert validate_relay_endpoint("wss://status.vortexdq.com/relay") == (
        "wss://status.vortexdq.com/relay"
    )
