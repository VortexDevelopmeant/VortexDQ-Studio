from __future__ import annotations

import hashlib
import hmac
import secrets
import sqlite3
import threading
import uuid
from collections.abc import Callable
from dataclasses import dataclass
from datetime import UTC, datetime, timedelta
from pathlib import Path
from urllib.parse import urlencode

from .config import RemoteSessionConfig
from .credentials import delete_credential, get_credential, set_credential

REMOTE_MEDIA_CREDENTIAL_SERVICE = "VortexDQ Studio Remote SRT"
_ACTIVE_PARTICIPANT_STATES = (
    "pending",
    "approved",
    "connecting",
    "connected",
    "reconnecting",
    "disconnected",
    "error",
)


class RemoteSessionError(ValueError):
    def __init__(self, message: str, status_code: int = 400):
        super().__init__(message)
        self.status_code = status_code


@dataclass(frozen=True)
class RemoteParticipant:
    participant_id: str
    session_id: str
    name: str
    state: str
    media_port: int | None
    local_output_port: int | None
    assigned_source: str | None


class RemoteSessionManager:
    """Persistent invitations and participant lifecycle for remote productions."""

    def __init__(
        self,
        path: Path,
        config: RemoteSessionConfig,
        *,
        get_secret: Callable[[str, str], str | None] = get_credential,
        set_secret: Callable[[str, str, str], None] = set_credential,
        delete_secret: Callable[[str, str], None] = delete_credential,
        clock: Callable[[], datetime] | None = None,
    ):
        self.path = path
        self.config = config
        self.get_secret = get_secret
        self.set_secret = set_secret
        self.delete_secret = delete_secret
        self.clock = clock or (lambda: datetime.now(UTC))
        self._lock = threading.RLock()
        self.path.parent.mkdir(parents=True, exist_ok=True)
        with self._connect() as connection:
            connection.executescript(
                """
                CREATE TABLE IF NOT EXISTS remote_sessions (
                    id TEXT PRIMARY KEY,
                    created_at TEXT NOT NULL,
                    ended_at TEXT,
                    state TEXT NOT NULL,
                    max_creators INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS remote_invitations (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL REFERENCES remote_sessions(id),
                    secret_salt BLOB NOT NULL,
                    secret_hash BLOB NOT NULL,
                    created_at TEXT NOT NULL,
                    expires_at TEXT NOT NULL,
                    state TEXT NOT NULL,
                    claimed_participant_id TEXT
                );
                CREATE TABLE IF NOT EXISTS remote_participants (
                    id TEXT PRIMARY KEY,
                    session_id TEXT NOT NULL REFERENCES remote_sessions(id),
                    invitation_id TEXT NOT NULL REFERENCES remote_invitations(id),
                    name TEXT NOT NULL,
                    normalized_name TEXT NOT NULL,
                    auth_salt BLOB NOT NULL,
                    auth_hash BLOB NOT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    state TEXT NOT NULL,
                    media_port INTEGER,
                    local_output_port INTEGER,
                    assigned_source TEXT
                );
                CREATE INDEX IF NOT EXISTS remote_invitations_session_idx
                    ON remote_invitations(session_id, state);
                CREATE INDEX IF NOT EXISTS remote_participants_session_idx
                    ON remote_participants(session_id, state);
                """
            )

    def _connect(self) -> sqlite3.Connection:
        connection = sqlite3.connect(self.path, timeout=5)
        connection.row_factory = sqlite3.Row
        connection.execute("PRAGMA foreign_keys=ON")
        connection.execute("PRAGMA journal_mode=WAL")
        return connection

    @staticmethod
    def _participant(row: sqlite3.Row) -> RemoteParticipant:
        values = dict(row)
        values["participant_id"] = values.pop("id")
        return RemoteParticipant(**values)

    def _now(self) -> datetime:
        value = self.clock()
        return value.replace(tzinfo=UTC) if value.tzinfo is None else value.astimezone(UTC)

    @staticmethod
    def _token_hash(token: str, salt: bytes | None = None) -> tuple[bytes, bytes]:
        salt = salt or secrets.token_bytes(16)
        digest = hashlib.scrypt(
            token.encode("utf-8"),
            salt=salt,
            n=2**14,
            r=8,
            p=1,
            dklen=32,
        )
        return salt, digest

    def create_session(self, max_creators: int) -> dict[str, object]:
        if not 1 <= max_creators <= self.config.max_participants:
            raise RemoteSessionError("Creator limit is outside the configured range")
        now = self._now().isoformat()
        session_id = uuid.uuid4().hex
        with self._lock, self._connect() as connection:
            if connection.execute(
                "SELECT 1 FROM remote_sessions WHERE state='active' LIMIT 1"
            ).fetchone():
                raise RemoteSessionError("End the active production session first", 409)
            connection.execute(
                "INSERT INTO remote_sessions(id, created_at, state, max_creators) "
                "VALUES (?, ?, 'active', ?)",
                (session_id, now, max_creators),
            )
        return {
            "id": session_id,
            "created_at": now,
            "state": "active",
            "max_creators": max_creators,
        }

    def active_session(self) -> dict[str, object] | None:
        with self._lock, self._connect() as connection:
            row = connection.execute(
                "SELECT id, created_at, state, max_creators FROM remote_sessions "
                "WHERE state='active' ORDER BY created_at DESC LIMIT 1"
            ).fetchone()
        return dict(row) if row else None

    def recover_interrupted_feeds(self) -> list[RemoteParticipant]:
        session = self.active_session()
        if not session:
            return []
        with self._lock, self._connect() as connection:
            connection.execute(
                "UPDATE remote_participants SET state='disconnected', updated_at=? "
                "WHERE session_id=? AND state IN "
                "('approved', 'connecting', 'connected', 'reconnecting', 'error')",
                (self._now().isoformat(), session["id"]),
            )
        return [
            participant
            for participant in self.list_participants(str(session["id"]))
            if participant.state == "disconnected"
        ]

    def end_session(self, session_id: str) -> None:
        with self._lock, self._connect() as connection:
            session = connection.execute(
                "SELECT state FROM remote_sessions WHERE id=?", (session_id,)
            ).fetchone()
            if not session or session["state"] != "active":
                raise RemoteSessionError("Production session is not active", 404)
            participant_ids = [
                row["id"]
                for row in connection.execute(
                    "SELECT id FROM remote_participants WHERE session_id=?",
                    (session_id,),
                )
            ]
            now = self._now().isoformat()
            connection.execute(
                "UPDATE remote_sessions SET state='ended', ended_at=? WHERE id=?",
                (now, session_id),
            )
            connection.execute(
                "UPDATE remote_invitations SET state='revoked' "
                "WHERE session_id=? AND state='issued'",
                (session_id,),
            )
            connection.execute(
                "UPDATE remote_participants SET state='ended', updated_at=? "
                "WHERE session_id=? AND state NOT IN ('removed', 'rejected')",
                (now, session_id),
            )
        for participant_id in participant_ids:
            self.delete_secret(REMOTE_MEDIA_CREDENTIAL_SERVICE, participant_id)

    def create_invitation(
        self, session_id: str, expires_in_minutes: int = 60
    ) -> dict[str, object]:
        if not 1 <= expires_in_minutes <= 1440:
            raise RemoteSessionError("Invitation expiry must be between 1 and 1440 minutes")
        now = self._now()
        invitation_id = uuid.uuid4().hex
        secret = secrets.token_urlsafe(32)
        salt, digest = self._token_hash(secret)
        with self._lock, self._connect() as connection:
            session = connection.execute(
                "SELECT max_creators FROM remote_sessions WHERE id=? AND state='active'",
                (session_id,),
            ).fetchone()
            if not session:
                raise RemoteSessionError("Production session is not active", 404)
            connection.execute(
                "UPDATE remote_invitations SET state='expired' "
                "WHERE session_id=? AND state='issued' AND expires_at<=?",
                (session_id, now.isoformat()),
            )
            occupied = connection.execute(
                "SELECT COUNT(*) AS count FROM remote_participants "
                "WHERE session_id=? AND state NOT IN ('removed', 'rejected', 'ended')",
                (session_id,),
            ).fetchone()["count"]
            reserved = connection.execute(
                "SELECT COUNT(*) AS count FROM remote_invitations "
                "WHERE session_id=? AND state='issued' AND expires_at>?",
                (session_id, now.isoformat()),
            ).fetchone()["count"]
            if occupied + reserved >= session["max_creators"]:
                raise RemoteSessionError("Creator limit is already reserved", 409)
            expires_at = (now + timedelta(minutes=expires_in_minutes)).isoformat()
            connection.execute(
                "INSERT INTO remote_invitations"
                "(id, session_id, secret_salt, secret_hash, created_at, expires_at, state) "
                "VALUES (?, ?, ?, ?, ?, ?, 'issued')",
                (
                    invitation_id,
                    session_id,
                    salt,
                    digest,
                    now.isoformat(),
                    expires_at,
                ),
            )
        return {
            "id": invitation_id,
            "expires_at": expires_at,
            "state": "issued",
            "code": f"{invitation_id}.{secret}",
        }

    def list_invitations(self, session_id: str) -> list[dict[str, object]]:
        now = self._now().isoformat()
        with self._lock, self._connect() as connection:
            connection.execute(
                "UPDATE remote_invitations SET state='expired' "
                "WHERE session_id=? AND state='issued' AND expires_at<=?",
                (session_id, now),
            )
            rows = connection.execute(
                "SELECT id, created_at, expires_at, state, claimed_participant_id "
                "FROM remote_invitations WHERE session_id=? ORDER BY created_at DESC",
                (session_id,),
            ).fetchall()
        return [dict(row) for row in rows]

    def revoke_invitation(self, session_id: str, invitation_id: str) -> None:
        with self._lock, self._connect() as connection:
            result = connection.execute(
                "UPDATE remote_invitations SET state='revoked' "
                "WHERE id=? AND session_id=? AND state='issued'",
                (invitation_id, session_id),
            )
            if result.rowcount != 1:
                raise RemoteSessionError("Invitation is no longer active", 404)

    def request_join(self, invitation_code: str, creator_name: str) -> dict[str, str]:
        name = creator_name.strip()
        normalized_name = name.casefold()
        if (
            not 1 <= len(name) <= 80
            or any(not character.isprintable() for character in name)
        ):
            raise RemoteSessionError("Creator name must contain 1–80 printable characters")
        try:
            if not 33 <= len(invitation_code) <= 128:
                raise ValueError
            invitation_id, secret = invitation_code.split(".", 1)
            if len(invitation_id) != 32 or len(secret) < 32:
                raise ValueError
            bytes.fromhex(invitation_id)
        except ValueError as exc:
            raise RemoteSessionError("Invitation is invalid or expired", 403) from exc
        now = self._now()
        token = secrets.token_urlsafe(32)
        auth_salt, auth_hash = self._token_hash(token)
        with self._lock, self._connect() as connection:
            invitation = connection.execute(
                """
                SELECT i.session_id, i.secret_salt, i.secret_hash, i.expires_at, i.state,
                       s.state AS session_state, s.max_creators
                FROM remote_invitations i
                JOIN remote_sessions s ON s.id=i.session_id
                WHERE i.id=?
                """,
                (invitation_id,),
            ).fetchone()
            if not invitation:
                raise RemoteSessionError("Invitation is invalid or expired", 403)
            _, supplied_hash = self._token_hash(secret, invitation["secret_salt"])
            if not hmac.compare_digest(supplied_hash, invitation["secret_hash"]):
                raise RemoteSessionError("Invitation is invalid or expired", 403)
            if invitation["state"] == "issued" and (
                datetime.fromisoformat(invitation["expires_at"]) <= now
            ):
                connection.execute(
                    "UPDATE remote_invitations SET state='expired' WHERE id=?",
                    (invitation_id,),
                )
                connection.commit()
                raise RemoteSessionError("Invitation is invalid or expired", 410)
            if invitation["state"] != "issued" or invitation["session_state"] != "active":
                raise RemoteSessionError("Invitation is invalid or expired", 410)
            duplicate = connection.execute(
                "SELECT 1 FROM remote_participants "
                "WHERE session_id=? AND normalized_name=? LIMIT 1",
                (invitation["session_id"], normalized_name),
            ).fetchone()
            if duplicate:
                raise RemoteSessionError("A creator with that identity already joined", 409)
            count = connection.execute(
                "SELECT COUNT(*) AS count FROM remote_participants "
                "WHERE session_id=? AND state NOT IN ('removed', 'rejected', 'ended')",
                (invitation["session_id"],),
            ).fetchone()["count"]
            if count >= invitation["max_creators"]:
                raise RemoteSessionError("Creator limit has been reached", 409)
            participant_id = uuid.uuid4().hex
            timestamp = now.isoformat()
            connection.execute(
                """
                INSERT INTO remote_participants(
                    id, session_id, invitation_id, name, normalized_name,
                    auth_salt, auth_hash, created_at, updated_at, state
                ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, 'pending')
                """,
                (
                    participant_id,
                    invitation["session_id"],
                    invitation_id,
                    name,
                    normalized_name,
                    auth_salt,
                    auth_hash,
                    timestamp,
                    timestamp,
                ),
            )
            connection.execute(
                "UPDATE remote_invitations SET state='claimed', claimed_participant_id=? "
                "WHERE id=?",
                (participant_id, invitation_id),
            )
        return {
            "participant_id": participant_id,
            "participant_token": token,
            "state": "pending",
        }

    def list_participants(self, session_id: str) -> list[RemoteParticipant]:
        with self._lock, self._connect() as connection:
            rows = connection.execute(
                "SELECT id, session_id, name, state, media_port, local_output_port, "
                "assigned_source FROM remote_participants "
                "WHERE session_id=? ORDER BY created_at, id",
                (session_id,),
            ).fetchall()
        return [self._participant(row) for row in rows]

    def approve_participant(self, participant_id: str) -> RemoteParticipant:
        if not self.config.media_public_host:
            raise RemoteSessionError("Set remote_sessions.media_public_host before approving creators")
        passphrase = ""
        credential_written = False
        try:
            with self._lock, self._connect() as connection:
                participant = connection.execute(
                    """
                    SELECT p.session_id, p.state, p.name, s.state AS session_state,
                           s.max_creators
                    FROM remote_participants p
                    JOIN remote_sessions s ON s.id=p.session_id
                    WHERE p.id=?
                    """,
                    (participant_id,),
                ).fetchone()
                if (
                    not participant
                    or participant["state"] != "pending"
                    or participant["session_state"] != "active"
                ):
                    raise RemoteSessionError("Creator request is no longer pending", 409)
                active = connection.execute(
                    "SELECT COUNT(*) AS count FROM remote_participants "
                    "WHERE session_id=? AND state NOT IN ('removed', 'rejected', 'ended')",
                    (participant["session_id"],),
                ).fetchone()["count"]
                if active > participant["max_creators"]:
                    raise RemoteSessionError("Creator limit has been reached", 409)
                occupied_ports = {
                    row["media_port"]
                    for row in connection.execute(
                        "SELECT media_port FROM remote_participants "
                        "WHERE session_id=? AND media_port IS NOT NULL "
                        "AND state NOT IN ('removed', 'rejected', 'ended')",
                        (participant["session_id"],),
                    )
                }
                port = next(
                    (
                        candidate
                        for candidate in range(
                            self.config.media_port_start,
                            self.config.media_port_end + 1,
                        )
                        if candidate not in occupied_ports
                    ),
                    None,
                )
                if port is None:
                    raise RemoteSessionError("No media listener ports are available", 409)
                local_port = (
                    self.config.local_output_port_start
                    + port
                    - self.config.media_port_start
                )
                existing_ids = [
                    row["id"]
                    for row in connection.execute(
                        "SELECT id FROM remote_participants WHERE session_id=? "
                        "AND id<>? AND state NOT IN ('removed', 'rejected', 'ended')",
                        (participant["session_id"], participant_id),
                    )
                ]
                existing_passphrases = {
                    secret
                    for existing_id in existing_ids
                    if (
                        secret := self.get_secret(
                            REMOTE_MEDIA_CREDENTIAL_SERVICE,
                            existing_id,
                        )
                    )
                }
                for _attempt in range(8):
                    passphrase = secrets.token_urlsafe(24)
                    if passphrase not in existing_passphrases:
                        break
                else:
                    raise RemoteSessionError(
                        "Unable to generate a unique media credential", 503
                    )
                self.set_secret(
                    REMOTE_MEDIA_CREDENTIAL_SERVICE,
                    participant_id,
                    passphrase,
                )
                credential_written = True
                connection.execute(
                    "UPDATE remote_participants SET state='approved', media_port=?, "
                    "local_output_port=?, updated_at=? WHERE id=?",
                    (port, local_port, self._now().isoformat(), participant_id),
                )
        except Exception:
            if credential_written:
                self.delete_secret(REMOTE_MEDIA_CREDENTIAL_SERVICE, participant_id)
            raise
        return next(
            item for item in self.list_participants(participant["session_id"])
            if item.participant_id == participant_id
        )

    def reject_participant(self, participant_id: str) -> None:
        self._change_participant_state(participant_id, {"pending"}, "rejected")

    def remove_participant(self, participant_id: str) -> None:
        self._change_participant_state(
            participant_id,
            set(_ACTIVE_PARTICIPANT_STATES) | {"ended"},
            "removed",
        )
        self.delete_secret(REMOTE_MEDIA_CREDENTIAL_SERVICE, participant_id)

    def reconnect_participant(self, participant_id: str) -> RemoteParticipant:
        with self._lock, self._connect() as connection:
            result = connection.execute(
                "UPDATE remote_participants SET state='approved', updated_at=? "
                "WHERE id=? AND state IN ('disconnected', 'reconnecting', 'error') "
                "AND media_port IS NOT NULL",
                (self._now().isoformat(), participant_id),
            )
            if result.rowcount != 1:
                raise RemoteSessionError("Creator feed is not eligible for reconnection", 409)
            row = connection.execute(
                "SELECT id, session_id, name, state, media_port, local_output_port, "
                "assigned_source FROM remote_participants WHERE id=?",
                (participant_id,),
            ).fetchone()
        return self._participant(row)

    def update_media_state(self, participant_id: str, state: str) -> None:
        if state not in {"connecting", "connected", "reconnecting", "disconnected", "error"}:
            raise RemoteSessionError("Invalid media state")
        with self._lock, self._connect() as connection:
            connection.execute(
                "UPDATE remote_participants SET state=?, updated_at=? "
                "WHERE id=? AND state NOT IN ('removed', 'rejected', 'ended')",
                (state, self._now().isoformat(), participant_id),
            )

    def validate_source_assignment(self, participant_id: str, source_name: str) -> None:
        source = source_name.strip()
        if not source or len(source) > 128:
            raise RemoteSessionError("OBS source name must contain 1–128 characters")
        with self._lock, self._connect() as connection:
            participant = connection.execute(
                "SELECT session_id FROM remote_participants "
                "WHERE id=? AND state NOT IN ('removed', 'rejected', 'ended')",
                (participant_id,),
            ).fetchone()
            if not participant:
                raise RemoteSessionError("Creator is not active", 404)
            duplicate = connection.execute(
                "SELECT 1 FROM remote_participants WHERE session_id=? AND id<>? "
                "AND assigned_source=? AND state NOT IN ('removed', 'rejected', 'ended')",
                (participant["session_id"], participant_id, source),
            ).fetchone()
            if duplicate:
                raise RemoteSessionError(
                    "OBS input is already assigned to another active creator", 409
                )

    def assign_source(self, participant_id: str, source_name: str) -> None:
        source = source_name.strip()
        if not source or len(source) > 128:
            raise RemoteSessionError("OBS source name must contain 1–128 characters")
        with self._lock, self._connect() as connection:
            participant = connection.execute(
                "SELECT session_id FROM remote_participants "
                "WHERE id=? AND state NOT IN ('removed', 'rejected', 'ended')",
                (participant_id,),
            ).fetchone()
            if not participant:
                raise RemoteSessionError("Creator is not active", 404)
            duplicate = connection.execute(
                "SELECT 1 FROM remote_participants WHERE session_id=? AND id<>? "
                "AND assigned_source=? AND state NOT IN ('removed', 'rejected', 'ended')",
                (participant["session_id"], participant_id, source),
            ).fetchone()
            if duplicate:
                raise RemoteSessionError(
                    "OBS input is already assigned to another active creator", 409
                )
            connection.execute(
                "UPDATE remote_participants SET assigned_source=?, updated_at=? WHERE id=?",
                (source, self._now().isoformat(), participant_id),
            )

    def _change_participant_state(
        self, participant_id: str, allowed_states: set[str], new_state: str
    ) -> None:
        placeholders = ",".join("?" for _ in allowed_states)
        with self._lock, self._connect() as connection:
            result = connection.execute(
                f"UPDATE remote_participants SET state=?, updated_at=? "
                f"WHERE id=? AND state IN ({placeholders})",
                (new_state, self._now().isoformat(), participant_id, *allowed_states),
            )
            if result.rowcount != 1:
                raise RemoteSessionError("Creator is no longer active", 404)

    def participant_status(self, participant_id: str, token: str) -> dict[str, object]:
        with self._lock, self._connect() as connection:
            row = connection.execute(
                """
                SELECT p.id, p.session_id, p.name, p.state, p.auth_salt, p.auth_hash,
                       p.media_port, s.state AS session_state
                FROM remote_participants p
                JOIN remote_sessions s ON s.id=p.session_id
                WHERE p.id=?
                """,
                (participant_id,),
            ).fetchone()
        if not row:
            raise RemoteSessionError("Participant authentication failed", 403)
        _, digest = self._token_hash(token, row["auth_salt"])
        if not hmac.compare_digest(digest, row["auth_hash"]):
            raise RemoteSessionError("Participant authentication failed", 403)
        result: dict[str, object] = {
            "participant_id": row["id"],
            "session_state": row["session_state"],
            "name": row["name"],
            "state": row["state"],
        }
        if row["state"] == "approved" or row["state"] in {
            "connecting",
            "connected",
            "reconnecting",
            "disconnected",
            "error",
        }:
            passphrase = self.get_secret(REMOTE_MEDIA_CREDENTIAL_SERVICE, participant_id)
            if not passphrase:
                raise RemoteSessionError("Creator media credentials are unavailable", 503)
            host = self.config.format_host(self.config.media_public_host)
            query = urlencode({
                "mode": "caller",
                "transtype": "live",
                "latency": "120000",
                "pbkeylen": "32",
                "enforced_encryption": "1",
            })
            result["srt_url"] = f"srt://{host}:{row['media_port']}?{query}"
            result["srt_passphrase"] = passphrase
            result["srt_encryption"] = "AES-256; encryption is required by both SRT peers"
        return result
