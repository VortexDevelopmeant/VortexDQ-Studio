from __future__ import annotations

import sqlite3
import threading
from datetime import UTC, datetime
from pathlib import Path


class EventStore:
    def __init__(self, path: Path):
        self.path = path
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self._lock = threading.Lock()
        with self._connect() as connection:
            connection.execute(
                """
                CREATE TABLE IF NOT EXISTS events (
                    id INTEGER PRIMARY KEY,
                    occurred_at TEXT NOT NULL,
                    category TEXT NOT NULL,
                    message TEXT NOT NULL
                )
                """
            )

    def _connect(self) -> sqlite3.Connection:
        connection = sqlite3.connect(self.path, timeout=3)
        connection.execute("PRAGMA journal_mode=WAL")
        return connection

    def record(self, category: str, message: str) -> None:
        occurred_at = datetime.now(UTC).isoformat()
        with self._lock, self._connect() as connection:
            connection.execute(
                "INSERT INTO events (occurred_at, category, message) VALUES (?, ?, ?)",
                (occurred_at, category, message),
            )

    def recent(self, limit: int = 100) -> list[tuple[str, str, str]]:
        if limit < 1:
            raise ValueError("limit must be positive")
        with self._lock, self._connect() as connection:
            return connection.execute(
                "SELECT occurred_at, category, message FROM events "
                "ORDER BY id DESC LIMIT ?",
                (limit,),
            ).fetchall()
