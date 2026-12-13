from __future__ import annotations

import json
import queue
import random
import re
import threading
import time
import uuid
from collections.abc import Callable
from typing import Any
from urllib.parse import urlsplit

import structlog
from PySide6.QtCore import QThread, Signal
from websockets.exceptions import InvalidStatus, WebSocketException
from websockets.sync.client import connect

logger = structlog.get_logger(__name__)
_MAX_MESSAGE_SIZE = 1_048_576
_ID_PATTERN = re.compile(r"^[A-Za-z0-9._:-]{1,128}$")


class RelayClientError(RuntimeError):
    pass


def validate_relay_endpoint(value: str) -> str:
    endpoint = value.strip()
    try:
        parsed = urlsplit(endpoint)
        port = parsed.port
    except ValueError:
        raise RelayClientError("Relay endpoint is invalid") from None
    if (
        parsed.scheme != "wss"
        or not parsed.hostname
        or parsed.username
        or parsed.password
        or parsed.path != "/relay"
        or parsed.query
        or parsed.fragment
        or (port is not None and not 1 <= port <= 65535)
    ):
        raise RelayClientError("Relay endpoint must be a WSS URL ending in /relay")
    return endpoint


def validate_relay_client_id(value: str, label: str = "client_id") -> str:
    if not isinstance(value, str) or not _ID_PATTERN.fullmatch(value):
        raise RelayClientError(f"{label} must contain 1–128 safe characters")
    return value


def _validate_welcome(message: dict[str, Any], expected_cid: str) -> tuple[str, int, float]:
    if message.get("type") != "welcome":
        raise RelayClientError("Relay did not send a welcome message")
    cid = message.get("cid")
    room = message.get("room")
    scopes = message.get("scope")
    heartbeat = message.get("heartbeat")
    expires_at = message.get("exp")
    server_time_ms = message.get("server_time")
    if cid != expected_cid:
        raise RelayClientError("Relay identity does not match the configured client_id")
    if (
        not isinstance(room, str)
        or not room
        or not isinstance(scopes, list)
        or any(not isinstance(scope, str) for scope in scopes)
        or not {"recv", "send"}.issubset(scopes)
        or not isinstance(heartbeat, (int, float))
        or heartbeat <= 0
        or not isinstance(expires_at, (int, float))
        or not isinstance(server_time_ms, (int, float))
        or server_time_ms <= 0
    ):
        raise RelayClientError("Relay welcome message is invalid")
    time_offset = server_time_ms / 1000 - time.time()
    if expires_at <= time.time() + time_offset:
        raise RelayClientError("Relay token is expired")
    return room, int(expires_at), time_offset


class RelayClient(QThread):
    status_changed = Signal(str, str)
    welcome_received = Signal(object)
    message_received = Signal(object)

    def __init__(
        self,
        endpoint: str,
        expected_cid: str,
        token_provider: Callable[[], str | None],
        *,
        reconnect_min_seconds: float = 1.0,
        reconnect_max_seconds: float = 30.0,
        parent=None,
    ):
        super().__init__(parent)
        self.endpoint = validate_relay_endpoint(endpoint)
        self.expected_cid = validate_relay_client_id(expected_cid)
        self._token_provider = token_provider
        self._reconnect_min_seconds = max(0.01, reconnect_min_seconds)
        self._reconnect_max_seconds = max(
            self._reconnect_min_seconds, reconnect_max_seconds
        )
        self._outgoing: queue.Queue[dict[str, Any]] = queue.Queue()
        self._stop_event = threading.Event()
        self._send_leave_on_stop = False

    def send(self, message: dict[str, Any]) -> str | None:
        if not isinstance(message, dict):
            raise RelayClientError("Relay messages must be JSON objects")
        try:
            encoded = json.dumps(message, allow_nan=False).encode("utf-8")
        except (TypeError, ValueError):
            raise RelayClientError("Relay message must contain valid JSON values") from None
        if len(encoded) > _MAX_MESSAGE_SIZE:
            raise RelayClientError("Relay message exceeds the configured size limit")
        message_id = message.get("id")
        if message_id is not None and (
            not isinstance(message_id, str) or not _ID_PATTERN.fullmatch(message_id)
        ):
            raise RelayClientError("Relay message id must be at most 128 safe characters")
        self._outgoing.put(message)
        return message_id

    def request_peers(self) -> str:
        message_id = uuid.uuid4().hex
        self.send({"type": "peers", "id": message_id})
        return message_id

    def send_control(
        self,
        data: dict[str, Any],
        target: str = "room",
    ) -> str:
        if target not in {"room", "*"}:
            validate_relay_client_id(target, "target")
        message_id = uuid.uuid4().hex
        self.send({
            "type": "control",
            "to": target,
            "id": message_id,
            "data": data,
        })
        return message_id

    def stop(self, *, send_leave: bool = False) -> None:
        self._send_leave_on_stop = send_leave
        self._stop_event.set()

    def run(self) -> None:
        delay = self._reconnect_min_seconds
        try:
            while not self._stop_event.is_set():
                try:
                    token = self._token_provider()
                    if not token:
                        raise RelayClientError(
                            "No relay token is available in the environment or Windows Credential Manager"
                        )
                    self.status_changed.emit("connecting", "Connecting to relay")
                    with connect(
                        self.endpoint,
                        additional_headers={"Authorization": f"Bearer {token}"},
                        open_timeout=10,
                        close_timeout=5,
                        max_size=_MAX_MESSAGE_SIZE,
                        max_queue=32,
                        ping_interval=None,
                    ) as websocket:
                        self._run_connection(websocket, token)
                    delay = self._reconnect_min_seconds
                except (RuntimeError, WebSocketException, OSError, TimeoutError) as exc:
                    if self._stop_event.is_set():
                        break
                    if isinstance(exc, RelayClientError):
                        detail = str(exc)
                    elif isinstance(exc, InvalidStatus) and exc.response.status_code == 401:
                        detail = (
                            "Relay rejected the token (401); update the stored credential"
                        )
                    elif getattr(getattr(exc, "rcvd", None), "code", None) == 4401:
                        detail = (
                            "Relay token expired (4401); update the stored credential"
                        )
                    else:
                        detail = f"Relay connection failed ({type(exc).__name__})"
                    logger.warning("relay_connection_failed", error_type=type(exc).__name__)
                    self.status_changed.emit("reconnecting", detail)
                    self._stop_event.wait(delay * random.uniform(0.8, 1.2))
                    delay = min(delay * 2, self._reconnect_max_seconds)
        finally:
            self.status_changed.emit("disconnected", "Relay connection closed")

    def _run_connection(self, websocket, token: str) -> None:
        first_frame = websocket.recv(timeout=10)
        message = self._decode_message(first_frame)
        room, expires_at, time_offset = _validate_welcome(
            message, self.expected_cid
        )
        self.welcome_received.emit(message)
        self.status_changed.emit(
            "connected", f"Connected as {self.expected_cid} in room {room}"
        )
        refresh_check_at = expires_at - 60

        while not self._stop_event.is_set():
            self._send_queued(websocket)
            now = time.time() + time_offset
            if now >= expires_at:
                raise RelayClientError("Relay token expired; reconnecting for fresh credentials")
            if now >= refresh_check_at:
                replacement = self._token_provider()
                if replacement and replacement != token:
                    refresh_id = uuid.uuid4().hex
                    websocket.send(json.dumps({
                        "type": "refresh",
                        "id": refresh_id,
                        "token": replacement,
                    }))
                    refreshed = self._wait_for_refresh(
                        websocket, refresh_id, expires_at, time_offset
                    )
                    expires_at = int(refreshed["exp"])
                    token = replacement
                    refresh_check_at = expires_at - 60
                    self.status_changed.emit("connected", "Relay token refreshed")
                else:
                    self.status_changed.emit(
                        "refreshing",
                        "Waiting for a replacement relay token in Windows Credential Manager",
                    )
                    refresh_check_at = min(expires_at, now + 5)

            try:
                frame = websocket.recv(timeout=0.25)
            except TimeoutError:
                continue
            if frame is not None:
                self._dispatch(self._decode_message(frame))

        if self._send_leave_on_stop:
            websocket.send(json.dumps({
                "type": "control",
                "to": "room",
                "id": uuid.uuid4().hex,
                "data": {"event": "leave"},
            }))

    def _wait_for_refresh(
        self,
        websocket,
        refresh_id: str,
        old_expiration: int,
        time_offset: float,
    ) -> dict[str, Any]:
        remaining = max(0, old_expiration - (time.time() + time_offset))
        deadline = time.monotonic() + min(10, remaining)
        while not self._stop_event.is_set() and time.monotonic() < deadline:
            try:
                frame = websocket.recv(timeout=0.25)
            except TimeoutError:
                continue
            if frame is None:
                continue
            message = self._decode_message(frame)
            if message.get("id") != refresh_id:
                self._dispatch(message)
                continue
            if message.get("type") == "error":
                raise RelayClientError(
                    f"Relay rejected token refresh ({message.get('code', 'unknown')})"
                )
            if (
                message.get("type") != "refreshed"
                or not isinstance(message.get("exp"), (int, float))
                or not isinstance(message.get("scope"), list)
                or any(not isinstance(scope, str) for scope in message["scope"])
                or not {"recv", "send"}.issubset(message["scope"])
                or message["exp"] <= time.time() + time_offset
            ):
                raise RelayClientError("Relay token refresh response is invalid")
            return message
        raise RelayClientError("Relay token refresh timed out")

    def _send_queued(self, websocket) -> None:
        while True:
            try:
                message = self._outgoing.get_nowait()
            except queue.Empty:
                return
            websocket.send(json.dumps(message, separators=(",", ":"), ensure_ascii=True))

    def _decode_message(self, frame: str | bytes) -> dict[str, Any]:
        if isinstance(frame, bytes):
            raise RelayClientError("Binary WebSocket frames are not supported")
        try:
            message = json.loads(frame)
        except json.JSONDecodeError:
            raise RelayClientError("Relay sent invalid JSON") from None
        if not isinstance(message, dict) or not isinstance(message.get("type"), str):
            raise RelayClientError("Relay message must be a JSON object with a type")
        return message

    def _dispatch(self, message: dict[str, Any]) -> None:
        if message.get("type") == "error":
            code = message.get("code", "unknown")
            self.status_changed.emit("error", f"Relay returned error: {code}")
        self.message_received.emit(message)
