import pytest

from autodirector.event_store import EventStore


def test_event_store_persists_and_returns_latest(tmp_path):
    store = EventStore(tmp_path / "events.sqlite3")
    store.record("scene", "Changed to Program")
    store.record("stream", "Started")

    assert [row[2] for row in store.recent()] == ["Started", "Changed to Program"]


def test_event_store_rejects_nonpositive_limit(tmp_path):
    store = EventStore(tmp_path / "events.sqlite3")

    with pytest.raises(ValueError, match="positive"):
        store.recent(0)
