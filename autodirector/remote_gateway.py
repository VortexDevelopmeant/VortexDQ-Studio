from __future__ import annotations

import ipaddress
import json
import logging
import threading
import time
from collections import deque
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from .config import RemoteSessionConfig
from .remote_sessions import RemoteSessionError, RemoteSessionManager

_MAX_REQUEST_BYTES = 8192
_logger = logging.getLogger(__name__)


class RemoteGateway:
    """TLS-only remote creator control API; it never exposes OBS operations."""

    def __init__(
        self,
        config: RemoteSessionConfig,
        sessions: RemoteSessionManager,
        *,
        bind_host: str | None = None,
        port: int | None = None,
    ):
        self.config = config
        self.sessions = sessions
        self.bind_host = bind_host or config.control_bind_host
        self.port = config.control_port if port is None else port
        self._httpd: ThreadingHTTPServer | None = None
        self._thread: threading.Thread | None = None
        self._join_rate_lock = threading.Lock()
        self._join_attempts: dict[str, deque[float]] = {}

    def _allow_join(self, address: str) -> bool:
        now = time.monotonic()
        with self._join_rate_lock:
            attempts = self._join_attempts.get(address)
            if attempts is None:
                if len(self._join_attempts) >= 1024:
                    self._join_attempts.pop(next(iter(self._join_attempts)))
                attempts = deque()
                self._join_attempts[address] = attempts
            while attempts and now - attempts[0] >= 60:
                attempts.popleft()
            if len(attempts) >= 20:
                return False
            attempts.append(now)
            return True

    @staticmethod
    def _is_loopback(host: str) -> bool:
        if host.lower() == "localhost":
            return True
        try:
            return ipaddress.ip_address(host).is_loopback
        except ValueError:
            return False

    def start(self) -> None:
        raise RuntimeError(
            "The host gateway is retired; remote clients must use the outbound relay"
        )

    def stop(self) -> None:
        httpd, thread = self._httpd, self._thread
        self._httpd = None
        self._thread = None
        if httpd is not None:
            httpd.shutdown()
            httpd.server_close()
        if thread is not None:
            thread.join(timeout=3)
            if thread.is_alive():
                raise RuntimeError("Remote control service did not stop cleanly")
        _logger.info("remote_control_stopped")

    def status(self) -> str:
        if not self._httpd:
            return "Gateway stopped"
        is_loopback = self._is_loopback(self.bind_host)
        scheme = "http" if is_loopback else "https"
        host = self.bind_host if is_loopback else self.config.public_control_host
        return f"{scheme}://{RemoteSessionConfig.format_host(host)}:{self.port}"

    def is_remote_reachable(self) -> bool:
        return bool(self._httpd) and not self._is_loopback(self.bind_host)

    def _handler_type(self):
        sessions = self.sessions
        gateway = self

        class Handler(BaseHTTPRequestHandler):
            server_version = "VortexDQRemote/1"
            sys_version = ""

            def log_message(self, _format: str, *_args: object) -> None:
                return

            def _respond(self, status: int, payload: dict[str, object]) -> None:
                body = json.dumps(payload, separators=(",", ":")).encode("utf-8")
                self.send_response(status)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(body)))
                self.send_header("Cache-Control", "no-store")
                self.send_header("Pragma", "no-cache")
                self.end_headers()
                self.wfile.write(body)

            def do_POST(self) -> None:
                if self.path != "/api/v1/join":
                    self._respond(404, {"error": "Not found"})
                    return
                if not gateway._allow_join(self.client_address[0]):
                    self._respond(429, {"error": "Too many join attempts; try again later"})
                    return
                try:
                    length = int(self.headers.get("Content-Length", "0"))
                    if not 1 <= length <= _MAX_REQUEST_BYTES:
                        self._respond(413, {"error": "Request too large"})
                        return
                    body = self.rfile.read(length)
                    payload = json.loads(body.decode("utf-8"))
                    if not isinstance(payload, dict):
                        raise TypeError
                    invitation = payload.get("invitation")
                    name = payload.get("creator_name")
                    if not isinstance(invitation, str) or not isinstance(name, str):
                        raise TypeError
                    result = sessions.request_join(invitation, name)
                except RemoteSessionError as exc:
                    self._respond(exc.status_code, {"error": str(exc)})
                except (UnicodeDecodeError, json.JSONDecodeError, TypeError, ValueError):
                    self._respond(400, {"error": "Invalid join request"})
                except Exception:
                    _logger.exception("remote_join_request_failed")
                    self._respond(500, {"error": "Unable to process join request"})
                else:
                    self._respond(201, result)

            def do_GET(self) -> None:
                prefix = "/api/v1/participants/"
                participant_id = self.path.removeprefix(prefix)
                if (
                    not self.path.startswith(prefix)
                    or "/" in participant_id
                    or len(participant_id) != 32
                ):
                    self._respond(404, {"error": "Not found"})
                    return
                authorization = self.headers.get("Authorization", "")
                scheme, _, token = authorization.partition(" ")
                if scheme.lower() != "bearer" or not token or len(token) > 256:
                    self._respond(401, {"error": "Authentication required"})
                    return
                try:
                    result = sessions.participant_status(participant_id, token)
                except RemoteSessionError as exc:
                    self._respond(exc.status_code, {"error": str(exc)})
                except Exception:
                    _logger.exception("remote_participant_status_failed")
                    self._respond(500, {"error": "Unable to read creator status"})
                else:
                    self._respond(200, result)

            def do_PUT(self) -> None:
                self._respond(405, {"error": "Method not allowed"})

            def do_DELETE(self) -> None:
                self._respond(405, {"error": "Method not allowed"})

        return Handler
