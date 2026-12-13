from __future__ import annotations

import json
import queue
import threading
import time

import pytest
from PySide6.QtCore import Qt

from autodirector.relay_client import RelayClient, RelayClientError, _validate_welcome


class FakeConnection:
    def __init__(self, initial_frames):
        self.frames = queue.Queue()
        for frame in initial_frames:
            self.frames.put(json.dumps(frame))
        self.sent = []

    def __enter__(self):
        return self

    def __exit__(self, *_args):
        return False

    def recv(self, timeout=None):
        try:
            return self.frames.get(timeout=timeout)
        except queue.Empty:
            raise TimeoutError from None

    def send(self, value):
        message = json.loads(value)
        self.sent.append(message)
        if message["type"] == "refresh":
            self.frames.put(json.dumps({
                "type": "refreshed",
                "id": message["id"],
                "exp": int(time.time()) + 3600,
                "scope": ["media", "recv", "send"],
            }))


def _welcome(client_id="studio-A", expires_in=3600):
    return {
        "type": "welcome",
        "cid": client_id,
        "room": "show42",
        "scope": ["media", "recv", "send"],
        "heartbeat": 20,
        "exp": int(time.time()) + expires_in,
        "server_time": int(time.time() * 1000),
    }


def test_welcome_checks_server_identity_and_room_claim():
    room, expires_at, _ = _validate_welcome(_welcome(), "studio-A")

    assert room == "show42"
    assert expires_at > int(time.time())
    with pytest.raises(RelayClientError, match="client_id"):
        _validate_welcome(_welcome("unexpected-client"), "studio-A")


def test_client_authenticates_routes_control_and_reads_forwarded_messages(monkeypatch):
    connection = FakeConnection([
        _welcome(),
        {
            "type": "control",
            "from": "creator-A",
            "to": "studio-A",
            "id": "m1",
            "ts": 1764400000000,
            "data": {"event": "ready", "role": "encoder"},
        },
    ])
    connect_args = {}
    monkeypatch.setattr(
        "autodirector.relay_client.connect",
        lambda endpoint, **kwargs: (
            connect_args.update({"endpoint": endpoint, **kwargs}) or connection
        ),
    )
    received = threading.Event()
    client = RelayClient(
        "wss://status.vortexdq.com/relay",
        "studio-A",
        lambda: "token-secret",
        reconnect_min_seconds=0.01,
    )
    client.welcome_received.connect(
        lambda _message: (
            client.send_control({"event": "cue", "scene": 2}, "creator-A"),
            client.request_peers(),
        ),
        Qt.ConnectionType.DirectConnection,
    )
    client.message_received.connect(
        lambda message: received.set()
        if message.get("type") == "control"
        else None,
        Qt.ConnectionType.DirectConnection,
    )
    client.start()
    try:
        assert received.wait(2)
    finally:
        client.stop(send_leave=True)
        assert client.wait(2000)

    assert connect_args["endpoint"] == "wss://status.vortexdq.com/relay"
    assert connect_args["additional_headers"] == {
        "Authorization": "Bearer token-secret"
    }
    assert connect_args["ping_interval"] is None
    assert any(
        message["type"] == "control"
        and message["to"] == "creator-A"
        and message["data"]["event"] == "cue"
        for message in connection.sent
    )
    assert any(message["type"] == "peers" for message in connection.sent)
    assert any(
        message["type"] == "control" and message["data"]["event"] == "leave"
        for message in connection.sent
    )


def test_client_refreshes_changed_token_without_logging_it(monkeypatch):
    connection = FakeConnection([_welcome(expires_in=60)])
    monkeypatch.setattr(
        "autodirector.relay_client.connect",
        lambda _endpoint, **_kwargs: connection,
    )
    tokens = iter(["old-token", "replacement-token"])
    refreshed = threading.Event()
    client = RelayClient(
        "wss://status.vortexdq.com/relay",
        "studio-A",
        lambda: next(tokens),
        reconnect_min_seconds=0.01,
    )
    client.status_changed.connect(
        lambda state, detail: (
            refreshed.set()
            if state == "connected" and detail == "Relay token refreshed"
            else None
        ),
        Qt.ConnectionType.DirectConnection,
    )
    client.start()
    try:
        assert refreshed.wait(2)
    finally:
        client.stop()
        assert client.wait(2000)

    refresh_messages = [
        message for message in connection.sent if message["type"] == "refresh"
    ]
    assert len(refresh_messages) == 1
    assert refresh_messages[0]["token"] == "replacement-token"
