import os

os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

from pathlib import Path
from unittest.mock import Mock, call

import pytest
from PySide6.QtWidgets import QApplication

from autodirector.config import AppConfig, AppSettings
from autodirector.main_window import MainWindow
from autodirector.remote_sessions import RemoteParticipant


def test_main_window_has_real_navigation_and_manual_controls(tmp_path):
    app = QApplication.instance() or QApplication([])
    settings = AppSettings.model_validate({
        "workspace": "Test",
        "obs": {"host": "127.0.0.1", "port": 4455},
        "database_path": str(tmp_path / "events.sqlite3"),
        "director_rules": {"Creator 01": "Solo 01"},
        "creators": [
            {
                "name": f"Creator {index:02d}",
                "audio_source": f"Creator {index:02d} Mic",
                "source_name": f"Creator {index:02d}",
                "srt_url": "",
            }
            for index in range(1, 4)
        ],
    })
    window = MainWindow(AppConfig(Path("unused.json"), settings))
    window.show()
    app.processEvents()

    assert window.pages.count() == 11
    assert "Remote Sessions" in window.nav_buttons
    assert "Go Live" in window.nav_buttons
    assert window.remote_relay_status.text() == "Relay disconnected"
    assert window.remote_relay_button.text() == "Connect to Relay"
    assert len(window.creator_cards) == 3
    assert window.start_publish_button.text() == "Go live"
    window.hero_go_live_button.click()
    app.processEvents()
    assert window.PAGE_NAMES[window.pages.currentIndex()] == "Go Live"
    assert window.publish_host.text() == "srt.vortexdq.com"
    window.navigate("Overview")
    assert window.manual_mode.text() == "MANUAL CONTROL ACTIVE"
    window._sync_layouts(["Solo 01"])
    assert window.auto_button.isEnabled()
    window.manual_override_button.setChecked(False)
    window.auto_button.setChecked(True)
    assert window.auto_button.isChecked()
    window.scene_status.setText("Active scene: Current")
    window.obs.connected = lambda: True
    window.obs.set_scene = Mock()
    window.refresh_status = lambda: None
    window._decision_engine.available.add("Creator 01")
    window._evaluate_director()
    assert window._task_pool.waitForDone(3000)
    app.processEvents()
    window.obs.set_scene.assert_called_once_with("Solo 01")
    window.manual_override_button.setChecked(True)
    assert not window.auto_button.isChecked()
    window._sensitive_values.add("test-passphrase")
    window.record_event("SRT error test-passphrase")
    assert window.event_store.recent(1)[0][2] == "SRT error [REDACTED]"

    window.close()
    app.processEvents()


def test_remote_sessions_page_does_not_start_a_host_gateway(tmp_path, monkeypatch):
    app = QApplication.instance() or QApplication([])
    settings = AppSettings.model_validate({
        "workspace": "Relay-only test",
        "database_path": str(tmp_path / "events.sqlite3"),
        "creators": [
            {
                "name": f"Creator {index:02d}",
                "audio_source": f"Creator {index:02d} Mic",
                "source_name": f"Creator {index:02d}",
            }
            for index in range(1, 4)
        ],
    })
    def forbidden_gateway(*_args, **_kwargs):
        raise AssertionError("The desktop must not start a directly reachable gateway")

    monkeypatch.setattr("autodirector.remote_gateway.RemoteGateway.start", forbidden_gateway)
    window = MainWindow(AppConfig(Path("unused.json"), settings))

    assert window.remote_gateway is None
    assert window.remote_workers == {}
    assert "status.vortexdq.com" in window.remote_relay_identity.text()
    participant = RemoteParticipant(
        participant_id="a" * 32,
        session_id="b" * 32,
        name="Remote Creator",
        state="approved",
        media_port=12000,
        local_output_port=30000,
        assigned_source=None,
    )
    with pytest.raises(RuntimeError, match="Direct host SRT listeners are retired"):
        window._start_remote_worker(participant, "must-not-be-used")
    window.close()
    app.processEvents()


def test_shared_media_read_token_feeds_are_assigned_to_local_obs_inputs(tmp_path, monkeypatch):
    app = QApplication.instance() or QApplication([])
    settings = AppSettings.model_validate({
        "workspace": "Media test",
        "database_path": str(tmp_path / "events.sqlite3"),
        "creators": [
            {
                "name": f"Creator {index:02d}",
                "audio_source": f"Creator {index:02d} Mic",
                "source_name": f"Creator {index:02d}",
                "srt_url": (
                    "srt://media.example.test:8890?mode=caller&"
                    f"streamid=read%3Ashow42-creator-{index}%3Aany"
                    if index < 3
                    else ""
                ),
            }
            for index in range(1, 4)
        ],
    })
    monkeypatch.setattr(
        "autodirector.main_window.get_credential",
        lambda _service, _account: "shared-read-token-for-show42",
    )
    monkeypatch.setattr(
        "autodirector.feed_worker.SrtFeedWorker.start",
        lambda _worker: None,
    )
    window = MainWindow(AppConfig(Path("unused.json"), settings))
    window.obs.set_media_source_url = Mock()
    window.obs.disconnect = Mock()
    window.load_scenes = lambda: None
    window.refresh_status = lambda: None

    def run_task(_name, operation, callback=None):
        result = operation()
        if callback:
            callback(result)

    window._submit = run_task
    window._obs_connected()

    assert window._feed_startup_errors == {}
    assert window.feed_workers[0].access_token == "shared-read-token-for-show42"
    assert window.feed_workers[1].access_token == "shared-read-token-for-show42"
    assert window.obs.set_media_source_url.call_args_list == [
        call(
            "Creator 01",
            "udp://127.0.0.1:31000?fifo_size=1000000&overrun_nonfatal=1",
        ),
        call(
            "Creator 02",
            "udp://127.0.0.1:31001?fifo_size=1000000&overrun_nonfatal=1",
        ),
    ]

    window.close()
    app.processEvents()
