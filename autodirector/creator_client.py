from __future__ import annotations

import getpass
import re
import sys

from PySide6.QtCore import QCoreApplication

from .credentials import (
    RELAY_CREDENTIAL_SERVICE,
    get_relay_token,
    set_credential,
)
from .relay_client import (
    RelayClient,
    RelayClientError,
    validate_relay_client_id,
)


def relay_connect_main(
    endpoint: str,
    client_id: str,
    *,
    name: str,
    role: str = "encoder",
    target_client_id: str = "",
) -> int:
    try:
        client_id = client_id.strip()
        target_client_id = target_client_id.strip()
        if not client_id:
            raise RelayClientError("Set VORTEXDQ_CLIENT_ID or remote_sessions.client_id")
        validate_relay_client_id(client_id)
        if target_client_id:
            validate_relay_client_id(target_client_id, "target_client_id")
        if not name.strip() or len(name.strip()) > 80:
            raise RelayClientError("Client display name must contain 1–80 characters")
        if role not in {"studio", "encoder"}:
            raise RelayClientError("Role must be studio or encoder")
        if not get_relay_token(client_id):
            raise RelayClientError(
                "Set VORTEXDQ_RELAY_TOKEN or provision a token in Windows Credential Manager"
            )
        client = RelayClient(
            endpoint,
            client_id,
            lambda: get_relay_token(client_id),
        )
    except (RelayClientError, RuntimeError) as exc:
        print(f"Relay client could not start: {exc}", file=sys.stderr)
        return 2

    application = QCoreApplication.instance() or QCoreApplication(sys.argv[:1])

    def report_status(state: str, detail: str) -> None:
        output = sys.stderr if state in {"error", "reconnecting"} else sys.stdout
        print(f"{state}: {detail}", file=output, flush=True)

    def handle_welcome(message: dict[str, object]) -> None:
        raw_scopes = message.get("scope")
        scopes = (
            ", ".join(scope for scope in raw_scopes if isinstance(scope, str))
            if isinstance(raw_scopes, list)
            else "none"
        )
        print(
            f"Authenticated as {message['cid']} in room {message['room']}; "
            f"scopes: {scopes}",
            flush=True,
        )
        client.send_control(
            {"event": "ready", "role": role, "name": name.strip()},
            target=target_client_id or "room",
        )
        client.request_peers()

    def handle_message(message: dict[str, object]) -> None:
        message_type = message.get("type")
        if message_type == "peers":
            peers = message.get("peers")
            if isinstance(peers, list):
                print(f"Room peers: {', '.join(str(peer) for peer in peers)}", flush=True)
        elif message_type == "ack":
            print(
                f"Relay acknowledged message {message.get('id')}: "
                f"delivered={message.get('delivered')}",
                flush=True,
            )
        elif message_type == "error":
            print(
                f"Relay error: {message.get('code', 'unknown')}",
                file=sys.stderr,
                flush=True,
            )
        else:
            sender = message.get("from", "relay")
            data = message.get("data")
            event = data.get("event") if isinstance(data, dict) else None
            print(
                f"Received {message_type} from {sender}"
                + (f" (event: {event})" if isinstance(event, str) else ""),
                flush=True,
            )

    client.status_changed.connect(report_status)
    client.welcome_received.connect(handle_welcome)
    client.message_received.connect(handle_message)
    client.finished.connect(application.quit)
    client.start()
    try:
        application.exec()
    except KeyboardInterrupt:
        pass
    finally:
        client.stop(send_leave=True)
        client.wait(12000)
    return 0


def store_relay_token_main(client_id: str) -> int:
    client_id = client_id.strip()
    if not re.fullmatch(r"[A-Za-z0-9._:-]{1,128}", client_id):
        print("Provide a client_id from the relay token issuer.", file=sys.stderr)
        return 2
    token = getpass.getpass("Relay token: ").strip()
    confirmation = getpass.getpass("Confirm relay token: ").strip()
    if not token or len(token) > 8192 or token != confirmation:
        print("Relay token was invalid or did not match.", file=sys.stderr)
        return 2
    try:
        set_credential(RELAY_CREDENTIAL_SERVICE, client_id, token)
    except RuntimeError as exc:
        print(f"Relay token could not be stored securely: {exc}", file=sys.stderr)
        return 2
    print(f"Relay token stored in Windows Credential Manager for {client_id}.")
    return 0
